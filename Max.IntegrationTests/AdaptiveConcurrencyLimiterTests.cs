using MaxBackup.ServiceApp;

namespace Max.IntegrationTests;

public sealed class AdaptiveConcurrencyLimiterTests
{
    [Fact]
    public void RampsUpOnImprovingThroughputAndRespectsMaxBound()
    {
        var now = TimeSpan.Zero;
        var changes = new List<(int Old, int New, string Reason)>();
        var limiter = new AdaptiveConcurrencyLimiter(
            min: 1,
            max: 10,
            initial: 4,
            windowDuration: TimeSpan.FromSeconds(5),
            minSamplesPerWindow: 32,
            clock: () => now,
            onLimitChanged: (o, n, r) => changes.Add((o, n, r)));

        // Window 1: 10 files/sec (baseline -> probe +2 to 6)
        CompleteWindow(limiter, ref now, count: 10, step: TimeSpan.FromMilliseconds(500));
        Assert.Equal(6, limiter.CurrentLimit);

        // Window 2: 20 files/sec (+100% -> probe +2 to 8)
        CompleteWindow(limiter, ref now, count: 20, step: TimeSpan.FromMilliseconds(250));
        Assert.Equal(8, limiter.CurrentLimit);

        // Window 3: 30 files/sec (+50% -> probe +2 to 10)
        CompleteWindow(limiter, ref now, count: 30, step: TimeSpan.FromMilliseconds(167));
        Assert.Equal(10, limiter.CurrentLimit);

        // Window 4: 40 files/sec (+33% -> clamped at max 10, no extra change callback)
        var changeCountAtMax = changes.Count;
        CompleteWindow(limiter, ref now, count: 40, step: TimeSpan.FromMilliseconds(125));
        Assert.Equal(10, limiter.CurrentLimit);
        Assert.Equal(changeCountAtMax, changes.Count);
    }

    [Fact]
    public void StepsBackOnThroughputRegressionAndLatencySpike()
    {
        var now = TimeSpan.Zero;
        var limiter = new AdaptiveConcurrencyLimiter(
            min: 1,
            max: 12,
            initial: 4,
            windowDuration: TimeSpan.FromSeconds(5),
            minSamplesPerWindow: 100,
            clock: () => now);

        // Baseline at 4: 20 files/sec -> probe to 6
        CompleteWindow(limiter, ref now, count: 20, step: TimeSpan.FromMilliseconds(250), latency: TimeSpan.FromMilliseconds(100));
        Assert.Equal(6, limiter.CurrentLimit);

        // At 6: 30 files/sec -> new best at 6, probe to 8
        CompleteWindow(limiter, ref now, count: 30, step: TimeSpan.FromMilliseconds(167), latency: TimeSpan.FromMilliseconds(100));
        Assert.Equal(8, limiter.CurrentLimit);

        // At 8: regresses to 15 files/sec -> step back toward bestLimit (6)
        CompleteWindow(limiter, ref now, count: 15, step: TimeSpan.FromMilliseconds(334), latency: TimeSpan.FromMilliseconds(100));
        Assert.Equal(7, limiter.CurrentLimit);

        // Latency spike (300ms vs 100ms) with flat throughput -> step back to 6
        CompleteWindow(limiter, ref now, count: 15, step: TimeSpan.FromMilliseconds(334), latency: TimeSpan.FromMilliseconds(300));
        Assert.Equal(6, limiter.CurrentLimit);
    }

    [Fact]
    public void BacksOffImmediatelyOnTransientErrorAndObservesCooldown()
    {
        var now = TimeSpan.Zero;
        var changes = new List<(int Old, int New, string Reason)>();
        var limiter = new AdaptiveConcurrencyLimiter(
            min: 1,
            max: 12,
            initial: 8,
            windowDuration: TimeSpan.FromSeconds(5),
            minSamplesPerWindow: 100,
            errorCooldownWindows: 2,
            clock: () => now,
            onLimitChanged: (o, n, r) => changes.Add((o, n, r)));

        limiter.RecordTransientError();
        Assert.Equal(4, limiter.CurrentLimit);
        Assert.Contains(changes, c => c.Old == 8 && c.New == 4);

        // Cooldown window 1: stays at 4 despite high throughput
        CompleteWindow(limiter, ref now, count: 50, step: TimeSpan.FromMilliseconds(100));
        Assert.Equal(4, limiter.CurrentLimit);

        // Cooldown window 2: still stays at 4
        CompleteWindow(limiter, ref now, count: 60, step: TimeSpan.FromMilliseconds(84));
        Assert.Equal(4, limiter.CurrentLimit);

        // After cooldown expires: resumes probing upward
        CompleteWindow(limiter, ref now, count: 80, step: TimeSpan.FromMilliseconds(63));
        Assert.Equal(6, limiter.CurrentLimit);

        // Repeated transient errors floor at min (1)
        limiter.RecordTransientError();
        Assert.Equal(3, limiter.CurrentLimit);
        limiter.RecordTransientError();
        Assert.Equal(1, limiter.CurrentLimit);
        limiter.RecordTransientError();
        Assert.Equal(1, limiter.CurrentLimit);
    }

    [Fact]
    public void DefaultBoundsMatchHardwareContract()
    {
        var expectedMax = Math.Clamp(Environment.ProcessorCount * 2, 8, 16);
        var limiter = new AdaptiveConcurrencyLimiter();
        Assert.Equal(1, limiter.MinLimit);
        Assert.Equal(expectedMax, limiter.MaxLimit);
        Assert.Equal(Math.Min(4, expectedMax), limiter.CurrentLimit);
    }

    [Fact]
    public void AcquireHonorsCancellationWhileWaiting()
    {
        var limiter = new AdaptiveConcurrencyLimiter(min: 1, max: 1, initial: 1);
        using var held = limiter.Acquire(CancellationToken.None);
        using var cts = new CancellationTokenSource(50);

        Assert.Throws<OperationCanceledException>(() => limiter.Acquire(cts.Token));
    }

    private static void CompleteWindow(
        AdaptiveConcurrencyLimiter limiter,
        ref TimeSpan now,
        int count,
        TimeSpan step,
        TimeSpan? latency = null)
    {
        var itemLatency = latency ?? step;
        for (var i = 0; i < count; i++)
        {
            now += step;
            limiter.RecordCompletion(itemLatency);
        }
    }
}
