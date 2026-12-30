using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using MaxBackup.ServiceApp.Providers;
using MaxBackup.Shared;
using Microsoft.Extensions.FileSystemGlobbing;

namespace MaxBackup.ServiceApp;

public static class BackupExecutor
{
    /// <summary>
    /// Runs a backup job, routing to cloud or local storage based on Provider configuration.
    /// </summary>
    public static Task RunBackupJobAsync(
        BackupJobConfig config,
        string userProfilePath,
        StorageProviderFactory? providerFactory,
        ILogger? logger,
        CancellationToken stoppingToken) =>
        RunBackupJobAsync(config, userProfilePath, providerFactory, logger, stoppingToken, null);

    internal static async Task RunBackupJobAsync(
        BackupJobConfig config,
        string userProfilePath,
        StorageProviderFactory? providerFactory,
        ILogger? logger,
        CancellationToken stoppingToken,
        SmbCredentialService? smbCredentials)
    {
        if (config.SmbCredentialId != null)
        {
            await RunAuthenticatedBackupAsync(config, userProfilePath, logger, stoppingToken, smbCredentials);
            return;
        }

        // If provider is specified, use cloud backup
        if (!string.IsNullOrEmpty(config.Provider))
        {
            if (providerFactory == null)
            {
                logger?.LogError("Job {name} specifies provider {provider} but no providers are configured", 
                    config.Name, config.Provider);
                return;
            }

            await using var provider = providerFactory.CreateProvider(config.Provider);
            if (provider == null)
            {
                logger?.LogError("Job {name} specifies unknown provider {provider}", config.Name, config.Provider);
                return;
            }

            await RunCloudBackupJobAsync(config, userProfilePath, provider, logger, stoppingToken);
        }
        else
        {
            // Use local backup (existing behavior)
            await RunLocalBackupJobAsync(config, userProfilePath, logger, stoppingToken);
        }
    }

    private static IEnumerable<string> ScanSource(string source, Matcher matcher, BackupJobConfig config, ILogger? logger) =>
        BackupFileScanner.Scan(source, matcher, path => logger?.LogWarning(
            "Backup scan for job {Job} is incomplete. Skipped unreadable subtree {Path} (access denied).",
            config.Name, path));

    /// <summary>
    /// Runs a backup job using local filesystem (original method signature for compatibility).
    /// </summary>
    public static Task RunBackupJobAsync(
        BackupJobConfig config,
        string userProfilePath,
        ILogger? logger,
        CancellationToken stoppingToken)
    {
        return config.SmbCredentialId == null
            ? RunLocalBackupJobAsync(config, userProfilePath, logger, stoppingToken)
            : RunAuthenticatedBackupAsync(config, userProfilePath, logger, stoppingToken, null);
    }

    /// <summary>
    /// Runs a backup job to a cloud storage provider.
    /// </summary>
    private static async Task RunCloudBackupJobAsync(
        BackupJobConfig config,
        string userProfilePath,
        IStorageProvider provider,
        ILogger? logger,
        CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();

        using (logger?.BeginScope(config.GetScope()))
        {
            logger?.LogInformation("Running cloud backup job {name} to provider {provider}", 
                config.Name, config.Provider);

            var source = UserPathResolver.ExpandUserPath(config.Source, userProfilePath);
            var destinationPrefix = config.Destination.TrimStart('/').TrimStart('\\');

            if (!Directory.Exists(source))
            {
                logger?.LogWarning("Can't run job {name} because source {source} doesn't exist", 
                    config.Name, source);
                return;
            }

            // Test provider connectivity
            var testResult = await provider.TestConnectionAsync(stoppingToken);
            if (!testResult.Success)
            {
                logger?.LogError("Provider connectivity test failed for job {name}: {error}", 
                    config.Name, testResult.ErrorMessage);
                return;
            }

            var matcher = BackupFileScanner.CreateMatcher(source, config.Include, config.Exclude);
            logger?.LogInformation("Scanning for files in {path}", source);

            List<string> sourceFiles;
            try
            {
                sourceFiles = (await Task.Run(() =>
                    ScanSource(source, matcher, config, logger), stoppingToken)).ToList();
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Error scanning files for job {name}", config.Name);
                return;
            }

            logger?.LogInformation("Found {count} files to back up", sourceFiles.Count);

            if (sourceFiles.Count == 0) return;

            // Build remote index for efficient change detection
            logger?.LogInformation("Building remote file index for change detection...");
            var remoteIndex = new Dictionary<string, RemoteFileInfo>(StringComparer.OrdinalIgnoreCase);
            
            await foreach (var remoteFile in provider.ListFilesAsync(destinationPrefix, stoppingToken))
            {
                remoteIndex[remoteFile.RelativePath] = remoteFile;
            }

            logger?.LogInformation("Remote index contains {count} files", remoteIndex.Count);

            // Process files
            await BackupFilesToCloudAsync(
                sourceFiles, 
                source, 
                destinationPrefix, 
                provider, 
                remoteIndex,
                logger, 
                stoppingToken);
        }
    }

    private static async Task BackupFilesToCloudAsync(
        List<string> sourceFiles,
        string sourceRoot,
        string destinationPrefix,
        IStorageProvider provider,
        Dictionary<string, RemoteFileInfo> remoteIndex,
        ILogger? logger,
        CancellationToken stoppingToken)
    {
        logger?.LogInformation("Starting cloud backup of {count} files", sourceFiles.Count);

        var backupCount = 0;
        var upToDateCount = 0;
        var errorCount = 0;
        var missingCount = 0;
        var backupByteCount = 0L;
        var stopWatch = Stopwatch.StartNew();
        var nextReportTime = DateTime.Now.AddSeconds(30);

        foreach (var sourceFile in sourceFiles)
        {
            stoppingToken.ThrowIfCancellationRequested();

            // Progress reporting
            if (DateTime.Now >= nextReportTime)
            {
                var processed = backupCount + upToDateCount + errorCount + missingCount;
                var percent = (processed / (double)sourceFiles.Count) * 100;
                logger?.LogInformation("Cloud backup progress: {percent:0.0}% ({processed}/{total})", 
                    percent, processed, sourceFiles.Count);
                nextReportTime = DateTime.Now.AddSeconds(30);
            }

            var relativePath = Path.GetRelativePath(sourceRoot, sourceFile);
            // Normalize to forward slashes for cloud storage
            var cloudPath = string.IsNullOrEmpty(destinationPrefix) 
                ? relativePath.Replace('\\', '/')
                : $"{destinationPrefix}/{relativePath.Replace('\\', '/')}";

            FileInfo localFileInfo;
            try
            {
                localFileInfo = new FileInfo(sourceFile);
                if (!localFileInfo.Exists)
                {
                    logger?.LogDebug("File disappeared: {file}", sourceFile);
                    missingCount++;
                    continue;
                }
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Cannot access file {file}", sourceFile);
                errorCount++;
                continue;
            }

            // Check if file needs upload using remote index
            var lookupPath = relativePath.Replace('\\', '/');
            if (remoteIndex.TryGetValue(lookupPath, out var remoteFile))
            {
                // Compare size and modification time
                // Note: We use exact timestamp comparison (no tolerance) because we store the exact
                // mtime in blob metadata ourselves. Any tolerance could skip legitimately changed files.
                var localMtime = localFileInfo.LastWriteTimeUtc;
                var sizesMatch = remoteFile.OriginalSize == localFileInfo.Length;
                var timesMatch = localMtime == remoteFile.OriginalMtimeUtc;

                if (sizesMatch && timesMatch)
                {
                    logger?.LogDebug("File unchanged, skipping: {file}", relativePath);
                    upToDateCount++;
                    continue;
                }
            }

            // Upload the file
            try
            {
                logger?.LogDebug("Uploading {file} ({size} bytes)", relativePath, localFileInfo.Length);
                
                var uploadProgress = new Progress<long>(bytes =>
                {
                    if (localFileInfo.Length > 10 * 1024 * 1024) // Only log for files > 10MB
                    {
                        var percent = (bytes / (double)localFileInfo.Length) * 100;
                        logger?.LogDebug("Upload progress for {file}: {percent:0.0}%", relativePath, percent);
                    }
                });

                await provider.UploadFileAsync(sourceFile, cloudPath, localFileInfo, uploadProgress, stoppingToken);
                
                backupCount++;
                backupByteCount += localFileInfo.Length;
            }
            catch (FileNotFoundException)
            {
                logger?.LogDebug("File disappeared during upload: {file}", sourceFile);
                missingCount++;
            }
            catch (IOException ex) when (ex.HResult == -2147024864)
            {
                logger?.LogWarning("File in use, skipping: {file}", sourceFile);
                errorCount++;
            }
            catch (UnauthorizedAccessException ex)
            {
                logger?.LogWarning("Access denied: {file} - {message}", sourceFile, ex.Message);
                errorCount++;
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Failed to upload {file}", sourceFile);
                errorCount++;
            }
        }

        stopWatch.Stop();
        var elapsed = stopWatch.Elapsed.ToString("g");
        var backupSize = FormatBytes(backupByteCount);

        if (sourceFiles.Count == upToDateCount)
        {
            logger?.LogInformation("All {count} files already up to date in cloud. {elapsed}", 
                upToDateCount, elapsed);
        }
        else
        {
            logger?.LogInformation("Uploaded {backupCount}/{totalCount} files ({backupSize}) to cloud in {elapsed}", 
                backupCount, sourceFiles.Count, backupSize, elapsed);

            if (upToDateCount > 0)
            {
                logger?.LogInformation("Skipped {count} files already up to date", upToDateCount);
            }
        }

        if (errorCount > 0)
        {
            logger?.LogWarning("Skipped {count} files due to errors", errorCount);
        }
        if (missingCount > 0)
        {
            logger?.LogWarning("Skipped {count} files that disappeared during backup", missingCount);
        }
    }

    internal static string FormatBytes(long bytes)
    {
        return bytes switch
        {
            < 1024 => $"{bytes} bytes",
            < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
            < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
            _ => $"{bytes / (1024.0 * 1024 * 1024):0.#} GB"
        };
    }

    private static async Task RunAuthenticatedBackupAsync(
        BackupJobConfig config,
        string userProfilePath,
        ILogger? logger,
        CancellationToken stoppingToken,
        SmbCredentialService? smbCredentials)
    {
        try
        {
            stoppingToken.ThrowIfCancellationRequested();
            var destination = UserPathResolver.ExpandUserPath(config.Destination, userProfilePath);
            if (!string.IsNullOrEmpty(config.Provider) || !SmbPath.TryGetShareRoot(destination, out _))
                throw new SmbCredentialException("An SMB credential requires a UNC destination and cannot be used with a cloud provider.");

            if (smbCredentials == null)
                throw new SmbCredentialException("The service credential store is unavailable.");

            using var session = await Task.Run(
                () => smbCredentials.Connect(config.SmbCredentialId, destination), stoppingToken);
            using var lease = new SmbSessionLease(
                session,
                () => smbCredentials.Connect(config.SmbCredentialId, destination));
            await RunLocalBackupJobAsync(config, userProfilePath, logger, stoppingToken, lease, destination);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SmbCredentialException ex)
        {
            logger?.LogError("SMB backup job {Job} failed: {Reason}", config.Name, ex.Message);
        }
        catch (Exception ex)
        {
            logger?.LogError("SMB backup job {Job} failed (error 0x{Error:X8}). Check the destination and NAS account permissions.",
                config.Name, ex.HResult);
        }
    }

    private static T ReadDestination<T>(ISmbSession? session, Func<T> operation) =>
        session == null ? operation() : session.Run(operation);

    private static void WriteDestination(ISmbSession? session, Action operation)
    {
        if (session == null)
            operation();
        else
            session.Run(operation);
    }

    internal static bool IsTransientSmbWin32Error(int errorCode) =>
        errorCode is 53 or 58 or 59 or 64 or 67 or 121 or 1222 or 1231 or 1236;

    internal static bool IsSmbConnectionError(IOException ex) =>
        (ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) &&
        IsTransientSmbWin32Error(ex.HResult & 0xFFFF);

    internal static bool IsTransientReconnectError(Exception ex) =>
        (ex is IOException ioEx && IsSmbConnectionError(ioEx)) ||
        (ex is SmbCredentialException smbEx && smbEx.WindowsErrorCode is { } code && IsTransientSmbWin32Error(code));

    internal const int DefaultMaxDegreeOfParallelism = 8;
    internal const long DefaultSessionRecycleFileCount = 100_000;
    internal static readonly TimeSpan DefaultSessionRecycleInterval = TimeSpan.FromMinutes(60);
    internal static readonly TimeSpan DefaultRecycleRetryCooldown = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan DefaultConcurrencyInfoLogInterval = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan[] DefaultReconnectRetryDelays =
    [
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(2)
    ];

    internal sealed class SmbSessionLease : IDisposable
    {
        private readonly object _lock = new();
        private readonly Func<ISmbSession>? _reconnect;
        private readonly long _recycleAfterFiles;
        private readonly TimeSpan _recycleAfterInterval;
        private readonly TimeSpan _recycleRetryCooldown;
        private readonly IReadOnlyList<TimeSpan> _reconnectRetryDelays;
        private readonly Func<TimeSpan> _elapsed;
        private readonly Action<TimeSpan, CancellationToken> _delay;

        private Generation _current;
        private long _generationStartedAtTicks;
        private long _generationProcessedFiles;
        private long _nextRecycleRetryAtTicks;
        private int _recycling;
        private bool _disposed;

        public SmbSessionLease(
            ISmbSession initial,
            Func<ISmbSession>? reconnect,
            long? recycleAfterFiles = null,
            TimeSpan? recycleAfterInterval = null,
            IReadOnlyList<TimeSpan>? reconnectRetryDelays = null,
            TimeSpan? recycleRetryCooldown = null,
            Func<TimeSpan>? clock = null,
            Action<TimeSpan, CancellationToken>? delay = null)
        {
            _reconnect = reconnect;
            _recycleAfterFiles = Math.Max(1, recycleAfterFiles ?? DefaultSessionRecycleFileCount);
            _recycleAfterInterval = recycleAfterInterval ?? DefaultSessionRecycleInterval;
            _recycleRetryCooldown = recycleRetryCooldown ?? DefaultRecycleRetryCooldown;
            _reconnectRetryDelays = reconnectRetryDelays ?? DefaultReconnectRetryDelays;

            if (clock != null)
            {
                _elapsed = clock;
            }
            else
            {
                var stopwatch = Stopwatch.StartNew();
                _elapsed = () => stopwatch.Elapsed;
            }

            _delay = delay ?? DefaultDelay;
            _current = new Generation(initial, 0);
            _generationStartedAtTicks = _elapsed().Ticks;
            _nextRecycleRetryAtTicks = long.MinValue;
        }

        public bool CanReconnect => _reconnect != null;

        public long CurrentGenerationId
        {
            get
            {
                lock (_lock)
                    return _current.Id;
            }
        }

        public LeaseHandle Acquire()
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _current.AddRef();
                return new LeaseHandle(_current);
            }
        }

        public LeaseHandle Reconnect(long failedGeneration, Action? onReconnected = null, CancellationToken cancellationToken = default)
        {
            if (_reconnect == null)
                throw new InvalidOperationException("Reconnect is not configured for this session.");

            Generation oldToRelease;
            LeaseHandle result;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_current.Id != failedGeneration)
                {
                    _current.AddRef();
                    return new LeaseHandle(_current);
                }

                var nextSession = ConnectWithRetry(cancellationToken);
                var next = new Generation(nextSession, failedGeneration + 1);
                oldToRelease = _current;
                _current = next;
                Interlocked.Exchange(ref _generationProcessedFiles, 0);
                Volatile.Write(ref _generationStartedAtTicks, _elapsed().Ticks);
                Volatile.Write(ref _nextRecycleRetryAtTicks, long.MinValue);
                onReconnected?.Invoke();
                next.AddRef();
                result = new LeaseHandle(next);
            }

            oldToRelease.Release();
            return result;
        }

        public bool RecordFileProcessed(
            Action<long, long, long, TimeSpan>? onRecycled = null,
            Action<Exception>? onRecycleFailed = null)
        {
            if (_reconnect == null)
                return false;

            var processed = Interlocked.Increment(ref _generationProcessedFiles);
            if (Volatile.Read(ref _recycling) != 0)
                return false;

            var nowTicks = _elapsed().Ticks;
            if (nowTicks < Volatile.Read(ref _nextRecycleRetryAtTicks))
                return false;

            var age = TimeSpan.FromTicks(Math.Max(0, nowTicks - Volatile.Read(ref _generationStartedAtTicks)));
            if (processed < _recycleAfterFiles && age < _recycleAfterInterval)
                return false;

            long candidateGenId;
            long processedSnapshot;
            TimeSpan ageSnapshot;
            lock (_lock)
            {
                if (_disposed || _recycling != 0)
                    return false;

                nowTicks = _elapsed().Ticks;
                if (nowTicks < _nextRecycleRetryAtTicks)
                    return false;

                processedSnapshot = Interlocked.Read(ref _generationProcessedFiles);
                ageSnapshot = TimeSpan.FromTicks(Math.Max(0, nowTicks - _generationStartedAtTicks));
                if (processedSnapshot < _recycleAfterFiles && ageSnapshot < _recycleAfterInterval)
                    return false;

                candidateGenId = _current.Id;
                _recycling = 1;
            }

            ISmbSession nextSession;
            try
            {
                nextSession = _reconnect();
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    Volatile.Write(ref _nextRecycleRetryAtTicks, _elapsed().Ticks + _recycleRetryCooldown.Ticks);
                    Volatile.Write(ref _recycling, 0);
                }

                onRecycleFailed?.Invoke(ex);
                return false;
            }

            Generation? oldToRelease = null;
            long newGenId = 0;
            var installed = false;
            lock (_lock)
            {
                if (!_disposed && _current.Id == candidateGenId)
                {
                    newGenId = candidateGenId + 1;
                    oldToRelease = _current;
                    _current = new Generation(nextSession, newGenId);
                    Interlocked.Exchange(ref _generationProcessedFiles, 0);
                    Volatile.Write(ref _generationStartedAtTicks, _elapsed().Ticks);
                    Volatile.Write(ref _nextRecycleRetryAtTicks, long.MinValue);
                    installed = true;
                }

                Volatile.Write(ref _recycling, 0);
            }

            if (installed)
            {
                oldToRelease!.Release();
                onRecycled?.Invoke(candidateGenId, newGenId, processedSnapshot, ageSnapshot);
                return true;
            }

            try
            {
                nextSession.Dispose();
            }
            catch
            {
                // Best-effort cleanup of a redundant session created during a concurrent reconnect or dispose.
            }

            return false;
        }

        private ISmbSession ConnectWithRetry(CancellationToken cancellationToken)
        {
            for (var attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    return _reconnect!();
                }
                catch (Exception ex) when (attempt < _reconnectRetryDelays.Count && IsTransientReconnectError(ex))
                {
                    _delay(_reconnectRetryDelays[attempt], cancellationToken);
                }
            }
        }

        private static void DefaultDelay(TimeSpan duration, CancellationToken cancellationToken)
        {
            if (duration <= TimeSpan.Zero)
                return;

            if (cancellationToken.CanBeCanceled)
            {
                if (cancellationToken.WaitHandle.WaitOne(duration))
                    cancellationToken.ThrowIfCancellationRequested();
            }
            else
            {
                Thread.Sleep(duration);
            }
        }

        public void Dispose()
        {
            Generation toRelease;
            lock (_lock)
            {
                if (_disposed)
                    return;

                _disposed = true;
                toRelease = _current;
            }

            toRelease.Release();
        }

        internal readonly struct LeaseHandle(Generation generation) : IDisposable
        {
            public ISmbSession Session => generation.Session;
            public long GenerationId => generation.Id;
            public void Dispose() => generation.Release();
        }

        internal sealed class Generation(ISmbSession session, long id)
        {
            private int _refCount = 1; // owned by SmbSessionLease until replaced or disposed

            public ISmbSession Session { get; } = session;
            public long Id { get; } = id;

            public void AddRef() => Interlocked.Increment(ref _refCount);

            public void Release()
            {
                if (Interlocked.Decrement(ref _refCount) == 0)
                {
                    try
                    {
                        Session.Dispose();
                    }
                    catch
                    {
                        // Best-effort cleanup of a broken or completed session.
                    }
                }
            }
        }
    }

    private static async Task RunLocalBackupJobAsync(
        BackupJobConfig config,
        string userProfilePath,
        ILogger? logger,
        CancellationToken stoppingToken,
        SmbSessionLease? sessionLease = null,
        string? authenticatedDestination = null)
    {
        stoppingToken.ThrowIfCancellationRequested();

        using (logger?.BeginScope(config.GetScope()))
        {
            logger?.LogInformation("Running job {name}", config.Name);

            // Expand paths using user profile
            var source = UserPathResolver.ExpandUserPath(config.Source, userProfilePath);
            var destination = authenticatedDestination ?? UserPathResolver.ExpandUserPath(config.Destination, userProfilePath);

            if (!Directory.Exists(source))
            {
                logger?.LogWarning("Can't run job {name} because the source {source} doesn't exist.", config.Name, source);
                return;
            }

            using (var initialHandle = sessionLease?.Acquire())
            {
                var session = initialHandle?.Session;
                if (!ReadDestination(session, () => Directory.Exists(destination)))
                {
                    logger?.LogInformation("Creating destination path {destination} for config {config}", destination, config.Name);

                    try
                    {
                        WriteDestination(session, () => Directory.CreateDirectory(destination));
                    }
                    catch (Exception ex) when (session == null)
                    {
                        logger?.LogError(ex, "Could not create destination path {destination} for config {config}", destination, config.Name);
                        return;
                    }
                }
            }

            var matcher = BackupFileScanner.CreateMatcher(source, config.Include, config.Exclude);
            logger?.LogInformation("Scanning for files {path}", source);

            HashSet<string> sources = new HashSet<string>();
            var tcs = new TaskCompletionSource();

            using (stoppingToken.Register(() => tcs.TrySetCanceled(stoppingToken)))
            {
                var matchTask = Task.Run(() => ScanSource(source, matcher, config, logger), stoppingToken);

                var completedTask = await Task.WhenAny(tcs.Task, matchTask);

                if (completedTask == tcs.Task)
                {
                    throw new OperationCanceledException(stoppingToken);
                }

                IEnumerable<string> results;

                try
                {
                    results = await matchTask;
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "Error scanning files for job {name}. Skipping job.", config.Name);
                    return;
                }

                if (results == null)
                {
                    logger?.LogWarning("Null results from matcher");
                    return;
                }

                // Do some post filtering of paths
                foreach (var sourceFile in results)
                {
                    stoppingToken.ThrowIfCancellationRequested();

                    // Check if the path is a system file like ".849C9593-D756-4E56-8D6E-42412F2A707B"
                    var filename = Path.GetFileName(sourceFile);

                    if (string.IsNullOrWhiteSpace(filename))
                    {
                        sources.Add(sourceFile);
                        continue;
                    }

                    if (filename[0] == '.' && (filename.Length == 37 || filename.Length == 33))
                    {
                        // check if the filename is a guid
                        var guidString = filename.Substring(1);
                        if (Guid.TryParse(guidString, out var guid))
                        {
                            // Check if the file has the System attribute set
                            try
                            {
                                var attributes = File.GetAttributes(sourceFile);
                                if ((attributes & FileAttributes.System) == FileAttributes.System)
                                {
                                    logger?.LogDebug("Skipping system file {file}", sourceFile);
                                    continue;
                                }
                            }
                            catch
                            {
                                // If we can't read attributes, include the file
                            }
                        }
                    }

                    sources.Add(sourceFile);
                }
            }

            logger?.LogInformation("Backing up files to {path}", destination);

            var sourcesArray = sources.ToArray();

            await Task.Run(() => BackupFiles(sourcesArray, source, destination, logger, stoppingToken, sessionLease, config.MaxConcurrency), stoppingToken);
        }
    }

    internal static void BackupFiles(
        string[] sources,
        string sourceRoot,
        string destinationRoot,
        ILogger? logger,
        CancellationToken stoppingToken,
        ISmbSession? session,
        Func<ISmbSession>? reconnect = null,
        int? maxDegreeOfParallelism = null)
    {
        if (session == null)
        {
            BackupFiles(sources, sourceRoot, destinationRoot, logger, stoppingToken, (SmbSessionLease?)null, maxDegreeOfParallelism);
            return;
        }

        using var lease = new SmbSessionLease(session, reconnect);
        BackupFiles(sources, sourceRoot, destinationRoot, logger, stoppingToken, lease, maxDegreeOfParallelism);
    }

    internal static void BackupFiles(
        string[] sources,
        string sourceRoot,
        string destinationRoot,
        ILogger? logger,
        CancellationToken stoppingToken,
        SmbSessionLease? sessionLease,
        int? maxDegreeOfParallelism = null)
    {
        logger?.LogInformation("Backing up {fileCount} files in {sourceRoot} to {destinationRoot}", sources.Length, sourceRoot, destinationRoot);

        if (sources.Length == 0) return;

        AdaptiveConcurrencyLimiter? adaptiveLimiter = null;
        int parallelDegree;
        if (maxDegreeOfParallelism is > 0)
        {
            parallelDegree = maxDegreeOfParallelism.Value;
            logger?.LogInformation("Using configured fixed backup concurrency: {Concurrency}", parallelDegree);
        }
        else
        {
            var lastInfoLogTicks = DateTime.UtcNow.Ticks;
            adaptiveLimiter = new AdaptiveConcurrencyLimiter(
                onLimitChanged: (oldLimit, newLimit, reason) =>
                {
                    var isSignificant = Math.Abs(newLimit - oldLimit) >= 2 ||
                        reason.Contains("transient error", StringComparison.OrdinalIgnoreCase);
                    var nowTicks = DateTime.UtcNow.Ticks;
                    var previousLogTicks = Volatile.Read(ref lastInfoLogTicks);
                    var infoIntervalElapsed = nowTicks - previousLogTicks >= DefaultConcurrencyInfoLogInterval.Ticks;

                    if (isSignificant || infoIntervalElapsed)
                    {
                        Volatile.Write(ref lastInfoLogTicks, nowTicks);
                        logger?.LogInformation(
                            "Adjusted backup concurrency from {OldLimit} to {NewLimit} ({Reason})",
                            oldLimit, newLimit, reason);
                    }
                    else
                    {
                        logger?.LogDebug(
                            "Adjusted backup concurrency from {OldLimit} to {NewLimit} ({Reason})",
                            oldLimit, newLimit, reason);
                    }
                });
            parallelDegree = adaptiveLimiter.MaxLimit;
            logger?.LogInformation(
                "Using adaptive backup concurrency (initial {Initial}, range {Min}-{Max})",
                adaptiveLimiter.CurrentLimit, adaptiveLimiter.MinLimit, adaptiveLimiter.MaxLimit);
        }

        var backupCount = 0;
        var upToDateCount = 0;
        var errorCount = 0;
        var missingCount = 0;
        var backupByteCount = 0L;
        var stopWatch = Stopwatch.StartNew();
        var nextReportTicks = DateTime.UtcNow.AddSeconds(30).Ticks;
        var verifiedDirectories = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = parallelDegree,
            CancellationToken = stoppingToken
        };

        try
        {
            Parallel.ForEach(sources, parallelOptions, source =>
            {
                stoppingToken.ThrowIfCancellationRequested();

                using var concurrencySlot = adaptiveLimiter?.Acquire(stoppingToken);
                var countAsCompleted = true;

                try
                {
                    var nowTicks = DateTime.UtcNow.Ticks;
                    var scheduledTicks = Volatile.Read(ref nextReportTicks);
                    if (nowTicks >= scheduledTicks &&
                        Interlocked.CompareExchange(ref nextReportTicks, nowTicks + TimeSpan.FromSeconds(30).Ticks, scheduledTicks) == scheduledTicks)
                    {
                        var processed = Volatile.Read(ref backupCount) + Volatile.Read(ref upToDateCount) +
                            Volatile.Read(ref errorCount) + Volatile.Read(ref missingCount);
                        var percent = (processed / (double)sources.Length) * 100;
                        logger?.LogInformation("Backing up...{percent:0.00}% {processed}/{total}", percent, processed, sources.Length);
                    }

                    var relativePath = Path.GetRelativePath(sourceRoot, source);
                    var destination = Path.Combine(destinationRoot, relativePath);

                    logger?.LogDebug("Backing up file {file} to {destination}", source, destination);

                    var dir = Path.GetDirectoryName(destination);
                    var normalizedDir = dir == null ? null : Path.TrimEndingDirectorySeparator(dir);
                    var reconnectedForFile = false;

                    while (true)
                    {
                        using var handle = sessionLease?.Acquire();
                        var session = handle?.Session;
                        var generationId = handle?.GenerationId ?? 0;
                        var needsTimestampUpdate = false;

                        DestinationFileMetadata? destMetadata;
                        try
                        {
                            if (normalizedDir == null) throw new InvalidOperationException("Parent directory returned null");

                            var needsDirCheck = !verifiedDirectories.ContainsKey(normalizedDir);
                            destMetadata = ReadDestination(session, () =>
                            {
                                if (needsDirCheck)
                                {
                                    if (!Directory.Exists(normalizedDir))
                                        Directory.CreateDirectory(normalizedDir);
                                }

                                return GetDestinationMetadata(destination);
                            });
                            if (needsDirCheck)
                                verifiedDirectories.TryAdd(normalizedDir, 0);
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            countAsCompleted = false;
                            throw;
                        }
                        catch (IOException ex) when (sessionLease is { CanReconnect: true } && !reconnectedForFile && IsSmbConnectionError(ex))
                        {
                            reconnectedForFile = true;
                            adaptiveLimiter?.RecordTransientError();
                            logger?.LogWarning(ex, "SMB connection error checking destination {destination}; reconnecting and retrying once.", destination);
                            using var reconnected = sessionLease.Reconnect(generationId, () => verifiedDirectories.Clear(), stoppingToken);
                            continue;
                        }
                        catch (Exception ex)
                        {
                            countAsCompleted = false;
                            if (ex is IOException ioEx && IsSmbConnectionError(ioEx))
                                adaptiveLimiter?.RecordTransientError();
                            logger?.LogError(ex, "Could not prepare destination {destination} in directory {dir}", destination, normalizedDir);
                            Interlocked.Increment(ref errorCount);
                            break;
                        }

                        try
                        {
                            if (destMetadata.HasValue && File.GetLastWriteTimeUtc(source) == destMetadata.Value.LastWriteTimeUtc)
                            {
                                logger?.LogDebug("Destination file already up to date. Skipping. {file}", destination);
                                Interlocked.Increment(ref upToDateCount);
                                break;
                            }

                            if (destMetadata.HasValue)
                            {
                                var existingAttributes = destMetadata.Value.Attributes;
                                var clearedAttributes = existingAttributes & ~(FileAttributes.Hidden | FileAttributes.ReadOnly);
                                if (clearedAttributes != existingAttributes)
                                {
                                    WriteDestination(session, () => File.SetAttributes(
                                        destination,
                                        clearedAttributes == 0 ? FileAttributes.Normal : clearedAttributes));
                                }
                            }

                            if (session != null)
                            {
                                var copiedBytes = SmbFileCopy.Copy(source, destination, session, stoppingToken);
                                Interlocked.Add(ref backupByteCount, copiedBytes);
                                Interlocked.Increment(ref backupCount);
                                break;
                            }

                            File.Copy(source, destination, true);
                            Interlocked.Increment(ref backupCount);
                            Interlocked.Add(ref backupByteCount, new FileInfo(destination).Length);
                            needsTimestampUpdate = true;
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            countAsCompleted = false;
                            throw;
                        }
                        catch (DirectoryNotFoundException ex) when (session == null)
                        {
                            countAsCompleted = false;
                            if (normalizedDir != null)
                                verifiedDirectories.TryRemove(normalizedDir, out _);
                            logger?.LogDebug(ex, ex.Message);
                            Interlocked.Increment(ref missingCount);
                            break;
                        }
                        catch (DirectoryNotFoundException ex) when (session != null)
                        {
                            countAsCompleted = false;
                            if (normalizedDir != null)
                                verifiedDirectories.TryRemove(normalizedDir, out _);
                            logger?.LogError(ex, "Could not back up {file} to {destination}", source, destination);
                            Interlocked.Increment(ref errorCount);
                            break;
                        }
                        catch (FileNotFoundException ex) when (session == null)
                        {
                            countAsCompleted = false;
                            logger?.LogDebug(ex, "File not found {file}", source);
                            Interlocked.Increment(ref missingCount);
                            break;
                        }
                        catch (IOException ex) when (sessionLease is { CanReconnect: true } && !reconnectedForFile && IsSmbConnectionError(ex))
                        {
                            reconnectedForFile = true;
                            adaptiveLimiter?.RecordTransientError();
                            logger?.LogWarning(ex, "SMB connection error backing up {file}; reconnecting and retrying once.", source);
                            using var reconnected = sessionLease.Reconnect(generationId, () => verifiedDirectories.Clear(), stoppingToken);
                            continue;
                        }
                        catch (IOException ex) when (ex.HResult == -2147024864)
                        {
                            // file in use by another process
                            countAsCompleted = false;
                            logger?.LogWarning(ex.Message);
                            Interlocked.Increment(ref errorCount);
                            break;
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            countAsCompleted = false;
                            logger?.LogWarning(ex.Message);
                            Interlocked.Increment(ref errorCount);
                            break;
                        }
                        catch (Exception ex)
                        {
                            countAsCompleted = false;
                            if (ex is IOException ioEx && IsSmbConnectionError(ioEx))
                                adaptiveLimiter?.RecordTransientError();
                            logger?.LogError(ex, "Could not back up {file} to {destination}", source, destination);
                            Interlocked.Increment(ref errorCount);
                            break;
                        }

                        if (needsTimestampUpdate)
                        {
                            try
                            {
                                var createTime = File.GetCreationTime(source);
                                File.SetCreationTime(destination, createTime);
                            }
                            catch (Exception ex)
                            {
                                logger?.LogError(ex, "Could not update creation time for {file}", destination);
                            }

                            try
                            {
                                var writeTime = File.GetLastWriteTime(source);
                                File.SetLastWriteTime(destination, writeTime);
                            }
                            catch (Exception ex)
                            {
                                logger?.LogError(ex, "Could not update write time for {file}", destination);
                            }
                        }

                        break;
                    }
                }
                catch
                {
                    countAsCompleted = false;
                    throw;
                }
                finally
                {
                    if (!countAsCompleted)
                        concurrencySlot?.SuppressCompletion();

                    sessionLease?.RecordFileProcessed(
                        onRecycled: (oldGen, newGen, processedFiles, age) =>
                            logger?.LogInformation(
                                "Recycled SMB session from generation {OldGen} to {NewGen} after {ProcessedFiles} files and {Age:g}.",
                                oldGen, newGen, processedFiles, age),
                        onRecycleFailed: ex =>
                            logger?.LogWarning(
                                ex,
                                "Proactive SMB session recycle failed; continuing on existing session and backing off."));
                }
            });
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Count == 1)
        {
            ExceptionDispatchInfo.Capture(ex.InnerExceptions[0]).Throw();
        }

        stopWatch.Stop();

        var elapsedLogText = stopWatch.Elapsed.ToString("g");

        string backupSize;
        if (backupByteCount < 1024)
        {
            backupSize = $"{backupByteCount} bytes";
        }
        else if (backupByteCount < 1024 * 1024)
        {
            backupSize = $"{backupByteCount / 1024} KB";
        }
        else if (backupByteCount < 1024 * 1024 * 1024)
        {
            backupSize = $"{backupByteCount / (1024 * 1024)} MB";
        }
        else
        {
            backupSize = $"{backupByteCount / (1024 * 1024 * 1024)} GB";
        }

        if (sources.Length == upToDateCount)
        {
            logger?.LogInformation("All files already up to date. {fileCount} up to date files skipped. {elapsed}", upToDateCount, elapsedLogText);
        }
        else
        {
            logger?.LogInformation("Backed up {backupCount}/{totalCount} ({backupSize}) files in {elapsed}", backupCount, sources.Length, backupSize, elapsedLogText);

            if (upToDateCount > 0)
            {
                logger?.LogInformation("Skipped {upToDateCount}/{totalCount} files that were already up to date", upToDateCount, sources.Length);
            }
        }

        if (errorCount > 0)
        {
            if (sessionLease != null)
                logger?.LogError("SMB backup had errors on {errorCount}/{totalCount} files", errorCount, sources.Length);
            else
                logger?.LogWarning("Skipped {errorCount}/{totalCount} due to errors", errorCount, sources.Length);
        }
        if (missingCount > 0)
        {
            logger?.LogWarning("Skipped {missingCount}/{totalCount} that disappeared during the backup", missingCount, sources.Length);
        }
    }

    private readonly record struct DestinationFileMetadata(DateTime LastWriteTimeUtc, FileAttributes Attributes);

    private static DestinationFileMetadata? GetDestinationMetadata(string destination)
    {
        var file = new FileInfo(destination);
        if (!file.Exists)
            return null;

        return new DestinationFileMetadata(file.LastWriteTimeUtc, file.Attributes);
    }
}
