using System.Diagnostics;

namespace MaxBackup.ServiceApp;

/// <summary>
/// Thread-safe, dynamically adjustable concurrency gate that hill-climbs based on
/// completed item throughput and backs off immediately on transient I/O or network errors.
/// </summary>
internal sealed class AdaptiveConcurrencyLimiter
{
    public static int DefaultMax => Math.Clamp(Environment.ProcessorCount * 2, 8, 16);
    public static int DefaultInitial => Math.Min(4, DefaultMax);
    public static readonly TimeSpan DefaultWindowDuration = TimeSpan.FromSeconds(15);
    public const int DefaultMinSamplesPerWindow = 32;
    public const int DefaultErrorCooldownWindows = 2;
    public const int DefaultSettleWindows = 2;
    public const int DefaultSettledHoldWindows = 8;

    private readonly object _gate = new();
    private readonly int _min;
    private readonly int _max;
    private readonly TimeSpan _windowDuration;
    private readonly int _minSamplesPerWindow;
    private readonly int _errorCooldownWindows;
    private readonly int _settleWindows;
    private readonly int _settledHoldWindows;
    private readonly Func<TimeSpan> _elapsed;
    private readonly Action<int, int, string>? _onLimitChanged;

    private int _currentLimit;
    private int _inFlight;
    private TimeSpan _windowStart;
    private int _windowCompleted;
    private double _windowLatencyMs;
    private double _previousThroughput;
    private double _previousLatencyMs;
    private double _bestThroughput;
    private int _bestLimit;
    private int _cooldownWindowsRemaining;
    private int _consecutiveFlatWindows;
    private bool _settled;
    private bool _hasSettledBefore;
    private int _settledHoldRemaining;

    public AdaptiveConcurrencyLimiter(
        int? min = null,
        int? max = null,
        int? initial = null,
        TimeSpan? windowDuration = null,
        int? minSamplesPerWindow = null,
        int? errorCooldownWindows = null,
        Func<TimeSpan>? clock = null,
        Action<int, int, string>? onLimitChanged = null,
        int? settleWindows = null,
        int? settledHoldWindows = null)
    {
        _min = Math.Max(1, min ?? 1);
        _max = Math.Max(_min, max ?? DefaultMax);
        _currentLimit = Math.Clamp(initial ?? DefaultInitial, _min, _max);
        _bestLimit = _currentLimit;
        _windowDuration = windowDuration ?? DefaultWindowDuration;
        _minSamplesPerWindow = Math.Max(1, minSamplesPerWindow ?? DefaultMinSamplesPerWindow);
        _errorCooldownWindows = Math.Max(0, errorCooldownWindows ?? DefaultErrorCooldownWindows);
        _settleWindows = Math.Max(1, settleWindows ?? DefaultSettleWindows);
        _settledHoldWindows = Math.Max(1, settledHoldWindows ?? DefaultSettledHoldWindows);

        if (clock != null)
        {
            _elapsed = clock;
        }
        else
        {
            var stopwatch = Stopwatch.StartNew();
            _elapsed = () => stopwatch.Elapsed;
        }

        _windowStart = _elapsed();
        _onLimitChanged = onLimitChanged;
    }

    public int MinLimit => _min;
    public int MaxLimit => _max;

    public bool IsSettled
    {
        get
        {
            lock (_gate)
                return _settled;
        }
    }

    public int CurrentLimit
    {
        get
        {
            lock (_gate)
                return _currentLimit;
        }
    }

    public int InFlight
    {
        get
        {
            lock (_gate)
                return _inFlight;
        }
    }

    public Slot Acquire(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var registration = cancellationToken.Register(() =>
        {
            lock (_gate)
                Monitor.PulseAll(_gate);
        });

        lock (_gate)
        {
            while (_inFlight >= _currentLimit)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Monitor.Wait(_gate);
            }

            cancellationToken.ThrowIfCancellationRequested();
            _inFlight++;
        }

        return new Slot(this, _elapsed());
    }

    public void RecordTransientError()
    {
        int oldLimit;
        int newLimit;

        lock (_gate)
        {
            oldLimit = _currentLimit;
            newLimit = Math.Max(_min, _currentLimit / 2);
            _currentLimit = newLimit;
            _cooldownWindowsRemaining = _errorCooldownWindows;
            _previousThroughput = 0;
            _previousLatencyMs = 0;
            _bestThroughput = 0;
            _bestLimit = newLimit;
            _consecutiveFlatWindows = 0;
            _settled = false;
            _hasSettledBefore = false;
            _settledHoldRemaining = 0;
            _windowCompleted = 0;
            _windowLatencyMs = 0;
            _windowStart = _elapsed();
            Monitor.PulseAll(_gate);
        }

        if (newLimit != oldLimit)
            _onLimitChanged?.Invoke(oldLimit, newLimit, "transient error backoff");
    }

    /// <summary>
    /// Records one completed item for the current measurement window (also usable directly by tests).
    /// </summary>
    public void RecordCompletion(TimeSpan latency)
    {
        int oldLimit = 0;
        int newLimit = 0;
        string? reason = null;

        lock (_gate)
        {
            _windowCompleted++;
            _windowLatencyMs += Math.Max(0, latency.TotalMilliseconds);

            var now = _elapsed();
            var windowElapsed = now - _windowStart;
            if (windowElapsed < _windowDuration)
                return;

            var seconds = Math.Max(windowElapsed.TotalSeconds, 0.001);
            var throughput = _windowCompleted / seconds;
            var meanLatencyMs = _windowLatencyMs / _windowCompleted;

            _windowCompleted = 0;
            _windowLatencyMs = 0;
            _windowStart = now;

            oldLimit = _currentLimit;
            newLimit = oldLimit;

            if (_cooldownWindowsRemaining > 0)
            {
                _cooldownWindowsRemaining--;
                _previousThroughput = throughput;
                _previousLatencyMs = meanLatencyMs;
                return;
            }

            if (_previousThroughput <= 0)
            {
                _previousThroughput = throughput;
                _previousLatencyMs = meanLatencyMs;
                _bestThroughput = throughput;
                _bestLimit = oldLimit;

                if (oldLimit < _max)
                {
                    newLimit = Math.Min(_max, oldLimit + 2);
                    reason = $"initial probe ({throughput:0.0} files/sec)";
                }
            }
            else if (_settled)
            {
                var significantRegression = throughput < _bestThroughput * 0.80;
                var latencySpike = _previousLatencyMs > 0 &&
                    meanLatencyMs > _previousLatencyMs * 2.0 &&
                    throughput < _previousThroughput * 1.05;
                var significantImprovement = throughput >= _bestThroughput * 1.15;

                if (significantRegression || latencySpike)
                {
                    _settled = false;
                    _settledHoldRemaining = 0;
                    _consecutiveFlatWindows = 0;
                    newLimit = oldLimit > _bestLimit
                        ? Math.Max(_min, Math.Max(_bestLimit, oldLimit - 1))
                        : Math.Max(_min, oldLimit - 1);
                    reason = latencySpike
                        ? $"latency spike ({_previousLatencyMs:0.0} -> {meanLatencyMs:0.0} ms, {throughput:0.0} files/sec)"
                        : $"throughput regressed ({_bestThroughput:0.0} -> {throughput:0.0} files/sec)";
                }
                else if (significantImprovement)
                {
                    _settled = false;
                    _settledHoldRemaining = 0;
                    _consecutiveFlatWindows = 0;
                    _bestThroughput = throughput;
                    _bestLimit = oldLimit;
                    if (oldLimit < _max)
                    {
                        newLimit = Math.Min(_max, oldLimit + 1);
                        reason = $"throughput improved ({_previousThroughput:0.0} -> {throughput:0.0} files/sec)";
                    }
                }
                else if (_settledHoldRemaining > 0)
                {
                    _settledHoldRemaining--;
                }
                else if (oldLimit < _max)
                {
                    _settled = false;
                    _consecutiveFlatWindows = 0;
                    newLimit = Math.Min(_max, oldLimit + 1);
                    reason = $"steady-state probe ({throughput:0.0} files/sec)";
                }
                else
                {
                    _settledHoldRemaining = _settledHoldWindows;
                }

                _previousThroughput = throughput;
                _previousLatencyMs = meanLatencyMs;
            }
            else
            {
                var improved = throughput >= _previousThroughput * 1.12 || throughput >= _bestThroughput * 1.08;
                var regressed = throughput < _previousThroughput * 0.85;
                var latencySpike = _previousLatencyMs > 0 &&
                    meanLatencyMs > _previousLatencyMs * 2.0 &&
                    throughput < _previousThroughput * 1.05;

                if (improved)
                {
                    _consecutiveFlatWindows = 0;
                    if (throughput >= _bestThroughput)
                    {
                        _bestThroughput = throughput;
                        _bestLimit = oldLimit;
                    }

                    if (oldLimit < _max)
                    {
                        var step = _hasSettledBefore ? 1 : 2;
                        newLimit = Math.Min(_max, oldLimit + step);
                        reason = $"throughput improved ({_previousThroughput:0.0} -> {throughput:0.0} files/sec)";
                    }
                }
                else if (regressed || latencySpike)
                {
                    _consecutiveFlatWindows = 0;
                    newLimit = oldLimit > _bestLimit
                        ? Math.Max(_min, Math.Max(_bestLimit, oldLimit - 1))
                        : Math.Max(_min, oldLimit - 1);
                    reason = latencySpike
                        ? $"latency spike ({_previousLatencyMs:0.0} -> {meanLatencyMs:0.0} ms, {throughput:0.0} files/sec)"
                        : $"throughput regressed ({_previousThroughput:0.0} -> {throughput:0.0} files/sec)";
                }
                else
                {
                    _consecutiveFlatWindows++;
                    if (oldLimit > _bestLimit)
                    {
                        if (_consecutiveFlatWindows >= _settleWindows)
                        {
                            _consecutiveFlatWindows = 0;
                            newLimit = Math.Max(_min, oldLimit - 1);
                            reason = $"settling to best limit ({throughput:0.0} files/sec)";
                        }
                    }
                    else if (_consecutiveFlatWindows >= _settleWindows)
                    {
                        _settled = true;
                        _hasSettledBefore = true;
                        _settledHoldRemaining = _settledHoldWindows;
                        _consecutiveFlatWindows = 0;
                    }
                }

                _previousThroughput = throughput;
                _previousLatencyMs = meanLatencyMs;
            }

            if (newLimit != oldLimit)
            {
                _currentLimit = newLimit;
                Monitor.PulseAll(_gate);
            }
        }

        if (newLimit != oldLimit && reason != null)
            _onLimitChanged?.Invoke(oldLimit, newLimit, reason);
    }

    private void Release(TimeSpan start, bool countCompletion)
    {
        var latency = _elapsed() - start;

        lock (_gate)
        {
            _inFlight--;
            Monitor.PulseAll(_gate);
        }

        if (countCompletion)
            RecordCompletion(latency);
    }

    internal struct Slot(AdaptiveConcurrencyLimiter limiter, TimeSpan start) : IDisposable
    {
        private bool _released;
        private bool _countCompletion = true;

        public void SuppressCompletion() => _countCompletion = false;

        public void Dispose()
        {
            if (_released)
                return;

            _released = true;
            limiter.Release(start, _countCompletion);
        }
    }
}
