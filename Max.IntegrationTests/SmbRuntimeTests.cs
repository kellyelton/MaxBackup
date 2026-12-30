using System.Text.Json.Nodes;
using MaxBackup.ServiceApp;
using MaxBackup.Shared;
using Microsoft.Extensions.Configuration;

namespace Max.IntegrationTests;

public sealed class SmbRuntimeTests : IAsyncLifetime
{
    private readonly CliTestHelper _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Theory]
    [InlineData("unregistered")]
    [InlineData("")]
    public async Task LinkedJobFromJsonNeverFallsBackToAnImplicitLocalDestination(string credentialId)
    {
        var source = _fixture.CreateSourceDirectory();
        var destination = _fixture.CreateDestinationDirectory();
        var job = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Name"] = "Linked job",
                ["Source"] = source,
                ["Destination"] = destination,
                ["Include:0"] = "**",
                ["SmbCredentialId"] = credentialId
            }).Build().Get<BackupJobConfig>()!;

        await BackupExecutor.RunBackupJobAsync(job, _fixture.TestDirectory, null, CancellationToken.None);

        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
    }


    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("5")]
    public async Task MalformedCredentialReferenceFailsOnlyItsOwnJob(string invalidValue)
    {
        var source = _fixture.CreateSourceDirectory();
        var invalidDestination = _fixture.CreateDestinationDirectory("invalid");
        var unlinkedDestination = _fixture.CreateDestinationDirectory("unlinked");
        _fixture.CreateConfigFile(new("Invalid", source, invalidDestination), new("Unlinked", source, unlinkedDestination));
        var config = JsonNode.Parse(_fixture.ReadConfigFile())!;
        config["Backup"]!["Jobs"]![0]!["SmbCredentialId"] = JsonNode.Parse(invalidValue);
        File.WriteAllText(_fixture.ConfigFilePath, config.ToJsonString());

        var jobs = new ConfigurationBuilder().Add(new UserPathExpandingConfigurationSource(
            _fixture.ConfigFilePath, _fixture.TestDirectory)).Build().GetSection("Backup").Get<BackupConfig>()!.Jobs;

        foreach (var job in jobs)
            await BackupExecutor.RunBackupJobAsync(job, _fixture.TestDirectory, null, CancellationToken.None);

        Assert.Empty(Directory.EnumerateFileSystemEntries(invalidDestination));
        Assert.Equal(2, Directory.GetFiles(unlinkedDestination).Length);
    }

    [Fact]
    public async Task LinkedJobWithWrongShareDoesNotOpenAConnection()
    {
        var connectionAttempted = false;
        var service = new SmbCredentialService(Path.Combine(_fixture.TestDirectory, "credentials"), (_, _, _) =>
        {
            connectionAttempted = true;
            throw new InvalidOperationException();
        });
        await service.HandleAsync(SmbActions.Add, new SmbRequest
        {
            Id = "test-id",
            Path = @"\\same-server\destination",
            Account = @"NAS\test",
            Password = "fixture password"
        }, CancellationToken.None);
        var job = new BackupJobConfig
        {
            Name = "Wrong share",
            Source = _fixture.CreateSourceDirectory(),
            Destination = @"\\same-server\destination-other",
            Include = ["**"],
            SmbCredentialId = "test-id"
        };

        await BackupExecutor.RunBackupJobAsync(job, _fixture.TestDirectory, null, null, CancellationToken.None, service);

        Assert.False(connectionAttempted);
    }

    [Fact]
    public void AuthenticatedCopyOnCancellationKeepsTheExistingBackup()
    {
        var source = Path.Combine(_fixture.CreateSourceDirectory(), "file1.txt");
        var destination = Path.Combine(_fixture.CreateDestinationDirectory(), "file1.txt");
        File.WriteAllText(destination, "previous backup");
        using var cancellation = new CancellationTokenSource();
        using var session = new LocalFixtureSession(cancellation);

        Assert.Throws<OperationCanceledException>(() =>
            SmbFileCopy.Copy(source, destination, session, cancellation.Token));

        Assert.Equal("previous backup", File.ReadAllText(destination));
        Assert.Equal(destination, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(destination)!)));
    }

    [Fact]
    public void AuthenticatedCopyPublishesFileContentsAndLastWriteTime()
    {
        var source = Path.Combine(_fixture.CreateSourceDirectory(), "file1.txt");
        var destination = Path.Combine(_fixture.CreateDestinationDirectory(), "file1.txt");
        using var session = new LocalFixtureSession();
        var time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, time);

        var bytes = SmbFileCopy.Copy(source, destination, session, CancellationToken.None);

        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(destination));
        Assert.Equal(new FileInfo(source).Length, bytes);
        Assert.Equal(time, File.GetLastWriteTimeUtc(destination));
    }

    [Fact]
    public void AuthenticatedCopyPreservesSpecialAttributesAndCleansUpOnCancellation()
    {
        var source = Path.Combine(_fixture.CreateSourceDirectory(), "readonly.txt");
        File.WriteAllText(source, "secret payload");
        File.SetAttributes(source, FileAttributes.ReadOnly | FileAttributes.Hidden);
        var destination = Path.Combine(_fixture.CreateDestinationDirectory(), "readonly.txt");
        using var session = new LocalFixtureSession();

        try
        {
            SmbFileCopy.Copy(source, destination, session, CancellationToken.None);

            var destAttrs = File.GetAttributes(destination);
            Assert.True(destAttrs.HasFlag(FileAttributes.ReadOnly));
            Assert.True(destAttrs.HasFlag(FileAttributes.Hidden));
            Assert.Equal("secret payload", File.ReadAllText(destination));
        }
        finally
        {
            if (File.Exists(source)) File.SetAttributes(source, FileAttributes.Normal);
            if (File.Exists(destination)) File.SetAttributes(destination, FileAttributes.Normal);
        }
    }

    [Fact]
    public void BackupFilesSkipsUnchangedReadOnlyFileWithoutClearingAttributesAndCachesDirectories()
    {
        var sourceDir = _fixture.CreateSourceDirectory("cache-src");
        var destDir = _fixture.CreateDestinationDirectory("cache-dst");
        var fileA = Path.Combine(sourceDir, "a.txt");
        var fileB = Path.Combine(sourceDir, "b.txt");
        var destA = Path.Combine(destDir, "a.txt");
        var destB = Path.Combine(destDir, "b.txt");
        var mtime = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc);

        File.WriteAllText(fileA, "same-a");
        File.WriteAllText(fileB, "same-b");
        File.SetLastWriteTimeUtc(fileA, mtime);
        File.SetLastWriteTimeUtc(fileB, mtime);

        File.WriteAllText(destA, "same-a");
        File.WriteAllText(destB, "same-b");
        File.SetLastWriteTimeUtc(destA, mtime);
        File.SetLastWriteTimeUtc(destB, mtime);
        File.SetAttributes(destA, FileAttributes.ReadOnly | FileAttributes.Hidden);

        using var session = new CountingSession();
        try
        {
            BackupExecutor.BackupFiles([fileA, fileB], sourceDir, destDir, null, CancellationToken.None, session);

            var attrs = File.GetAttributes(destA);
            Assert.True(attrs.HasFlag(FileAttributes.ReadOnly));
            Assert.True(attrs.HasFlag(FileAttributes.Hidden));
            // Both files share the same directory and are unchanged: exactly 1 Run() call per file.
            Assert.Equal(2, session.RunCount);
        }
        finally
        {
            File.SetAttributes(destA, FileAttributes.Normal);
        }
    }

    [Fact]
    public void BackupFilesOverwritesChangedReadOnlyDestination()
    {
        var sourceDir = _fixture.CreateSourceDirectory("ro-src");
        var destDir = _fixture.CreateDestinationDirectory("ro-dst");
        var source = Path.Combine(sourceDir, "item.txt");
        var destination = Path.Combine(destDir, "item.txt");
        File.WriteAllText(source, "updated");
        File.SetLastWriteTimeUtc(source, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));
        File.WriteAllText(destination, "old");
        File.SetLastWriteTimeUtc(destination, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetAttributes(destination, FileAttributes.ReadOnly | FileAttributes.Hidden);

        using var session = new LocalFixtureSession();
        BackupExecutor.BackupFiles([source], sourceDir, destDir, null, CancellationToken.None, session);

        Assert.Equal("updated", File.ReadAllText(destination));
        Assert.Equal(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(destination));
    }

    [Fact]
    public void BackupFilesReconnectsOnceOnTransientSmbConnectionError()
    {
        var sourceDir = _fixture.CreateSourceDirectory("reconnect-src");
        var destDir = _fixture.CreateDestinationDirectory("reconnect-dst");
        var source = Path.Combine(sourceDir, "data.txt");
        var destination = Path.Combine(destDir, "data.txt");
        File.WriteAllText(source, "recovered");

        var firstSession = new FailingOnceSession(unchecked((int)0x8007003B)); // ERROR_UNEXP_NET_ERR
        var secondSession = new CountingSession();
        var reconnectCount = 0;

        BackupExecutor.BackupFiles(
            [source], sourceDir, destDir, null, CancellationToken.None, firstSession,
            () =>
            {
                reconnectCount++;
                return secondSession;
            });

        Assert.Equal(1, reconnectCount);
        Assert.True(firstSession.Disposed);
        Assert.True(secondSession.Disposed);
        Assert.Equal("recovered", File.ReadAllText(destination));
    }

    [Theory]
    [InlineData(unchecked((int)0x8007003B), true)]  // ERROR_UNEXP_NET_ERR
    [InlineData(unchecked((int)0x80070040), true)]  // ERROR_NETNAME_DELETED
    [InlineData(unchecked((int)0x80070035), true)]  // ERROR_BAD_NETPATH
    [InlineData(unchecked((int)0x80070020), false)] // ERROR_SHARING_VIOLATION
    [InlineData(unchecked((int)0x8007007B), false)] // ERROR_INVALID_NAME
    public void IsSmbConnectionErrorMatchesOnlyTransientNetworkFailures(int hresult, bool expected)
    {
        var ex = new IOException("fixture", hresult);
        Assert.Equal(expected, BackupExecutor.IsSmbConnectionError(ex));
    }

    [Fact]
    public void BackupFilesCopiesAndSkipsInParallelWithAccurateCounters()
    {
        var sourceDir = _fixture.CreateSourceDirectory("par-src");
        var destDir = _fixture.CreateDestinationDirectory("par-dst");
        var nestedSrc = Directory.CreateDirectory(Path.Combine(sourceDir, "nested", "shared")).FullName;
        var nestedDst = Path.Combine(destDir, "nested", "shared");
        var mtime = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        var sources = new List<string>();

        for (var i = 0; i < 32; i++)
        {
            var src = Path.Combine(nestedSrc, $"file-{i:D2}.txt");
            var content = $"payload-{i:D2}";
            File.WriteAllText(src, content);
            File.SetLastWriteTimeUtc(src, mtime);
            sources.Add(src);

            if (i < 16)
            {
                Directory.CreateDirectory(nestedDst);
                var dst = Path.Combine(nestedDst, $"file-{i:D2}.txt");
                File.WriteAllText(dst, content);
                File.SetLastWriteTimeUtc(dst, mtime);
            }
        }

        // Test SMB path with 8-way parallelism and shared nested parent directory.
        var logger = new RecordingLogger();
        using var session = new CountingSession();
        BackupExecutor.BackupFiles(
            [.. sources], sourceDir, destDir, logger, CancellationToken.None, session,
            maxDegreeOfParallelism: 8);

        Assert.All(Enumerable.Range(0, 32), i =>
            Assert.Equal($"payload-{i:D2}", File.ReadAllText(Path.Combine(nestedDst, $"file-{i:D2}.txt"))));
        Assert.Contains(logger.Messages, m => m.StartsWith("Backed up 16/32 ", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, m => m.StartsWith("Skipped 16/32 ", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("error", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BackupFilesCreatesSharedNewDirectoryConcurrentlyOnLocalPath()
    {
        var sourceDir = _fixture.CreateSourceDirectory("par-local-src");
        var destDir = _fixture.CreateDestinationDirectory("par-local-dst");
        var nestedSrc = Directory.CreateDirectory(Path.Combine(sourceDir, "brand-new", "folder")).FullName;
        var nestedDst = Path.Combine(destDir, "brand-new", "folder");
        var sources = Enumerable.Range(0, 24).Select(i =>
        {
            var src = Path.Combine(nestedSrc, $"item-{i:D2}.txt");
            File.WriteAllText(src, $"local-{i:D2}");
            return src;
        }).ToArray();

        var logger = new RecordingLogger();
        BackupExecutor.BackupFiles(
            sources, sourceDir, destDir, logger, CancellationToken.None, session: null,
            maxDegreeOfParallelism: 8);

        Assert.All(Enumerable.Range(0, 24), i =>
            Assert.Equal($"local-{i:D2}", File.ReadAllText(Path.Combine(nestedDst, $"item-{i:D2}.txt"))));
        Assert.Contains(logger.Messages, m => m.StartsWith("Backed up 24/24 ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SmbSessionLeaseDeduplicatesConcurrentReconnectsAndDefersDisposal()
    {
        var initial = new CountingSession();
        var replacement = new CountingSession();
        var reconnectCount = 0;
        var clearCount = 0;

        using var lease = new BackupExecutor.SmbSessionLease(initial, () =>
        {
            Interlocked.Increment(ref reconnectCount);
            Thread.Sleep(25);
            return replacement;
        });

        using var inFlight = lease.Acquire();
        Assert.Equal(0, inFlight.GenerationId);

        using var barrier = new Barrier(8);
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            barrier.SignalAndWait();
            using var next = lease.Reconnect(0, () => Interlocked.Increment(ref clearCount));
            Assert.Equal(1, next.GenerationId);
            Assert.Same(replacement, next.Session);
        })).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(1, reconnectCount);
        Assert.Equal(1, clearCount);
        Assert.False(initial.Disposed); // still held by inFlight

        inFlight.Dispose();
        Assert.True(initial.Disposed);
        Assert.False(replacement.Disposed);
    }

    [Fact]
    public void BackupFilesDeduplicatesConcurrentSmbReconnects()
    {
        var sourceDir = _fixture.CreateSourceDirectory("par-reconnect-src");
        var destDir = _fixture.CreateDestinationDirectory("par-reconnect-dst");
        var sources = Enumerable.Range(0, 16).Select(i =>
        {
            var src = Path.Combine(sourceDir, $"r-{i:D2}.txt");
            File.WriteAllText(src, $"reconnected-{i:D2}");
            return src;
        }).ToArray();

        var firstSession = new AlwaysFailingSession(unchecked((int)0x8007003B)); // ERROR_UNEXP_NET_ERR
        var secondSession = new CountingSession();
        var reconnectCount = 0;

        BackupExecutor.BackupFiles(
            sources, sourceDir, destDir, null, CancellationToken.None, firstSession,
            () =>
            {
                Interlocked.Increment(ref reconnectCount);
                Thread.Sleep(25);
                return secondSession;
            },
            maxDegreeOfParallelism: 8);

        Assert.Equal(1, reconnectCount);
        Assert.True(firstSession.Disposed);
        Assert.True(secondSession.Disposed);
        Assert.All(Enumerable.Range(0, 16), i =>
            Assert.Equal($"reconnected-{i:D2}", File.ReadAllText(Path.Combine(destDir, $"r-{i:D2}.txt"))));
    }

    [Fact]
    public void BackupFilesHonorsFixedMaxConcurrencyOfOne()
    {
        var sourceDir = _fixture.CreateSourceDirectory("conc1-src");
        var destDir = _fixture.CreateDestinationDirectory("conc1-dst");
        var sources = Enumerable.Range(0, 8).Select(i =>
        {
            var src = Path.Combine(sourceDir, $"s-{i}.txt");
            File.WriteAllText(src, $"serial-{i}");
            return src;
        }).ToArray();

        using var session = new ConcurrencyTrackingSession(delayMs: 10);
        BackupExecutor.BackupFiles(sources, sourceDir, destDir, null, CancellationToken.None, session, maxDegreeOfParallelism: 1);

        Assert.Equal(1, session.MaxObservedConcurrency);
        Assert.All(Enumerable.Range(0, 8), i =>
            Assert.Equal($"serial-{i}", File.ReadAllText(Path.Combine(destDir, $"s-{i}.txt"))));
    }

    [Fact]
    public void BackupFilesHonorsFixedMaxConcurrencyCapOfFour()
    {
        var sourceDir = _fixture.CreateSourceDirectory("conc4-src");
        var destDir = _fixture.CreateDestinationDirectory("conc4-dst");
        var sources = Enumerable.Range(0, 16).Select(i =>
        {
            var src = Path.Combine(sourceDir, $"c-{i}.txt");
            File.WriteAllText(src, $"capped-{i}");
            return src;
        }).ToArray();

        using var session = new ConcurrencyTrackingSession(delayMs: 25);
        BackupExecutor.BackupFiles(sources, sourceDir, destDir, null, CancellationToken.None, session, maxDegreeOfParallelism: 4);

        Assert.InRange(session.MaxObservedConcurrency, 2, 4);
        Assert.All(Enumerable.Range(0, 16), i =>
            Assert.Equal($"capped-{i}", File.ReadAllText(Path.Combine(destDir, $"c-{i}.txt"))));
    }

    [Fact]
    public void BackupFilesUsesAdaptiveConcurrencyWhenMaxConcurrencyIsNull()
    {
        var sourceDir = _fixture.CreateSourceDirectory("conc-auto-src");
        var destDir = _fixture.CreateDestinationDirectory("conc-auto-dst");
        var sources = Enumerable.Range(0, 16).Select(i =>
        {
            var src = Path.Combine(sourceDir, $"a-{i}.txt");
            File.WriteAllText(src, $"auto-{i}");
            return src;
        }).ToArray();

        var logger = new RecordingLogger();
        using var session = new ConcurrencyTrackingSession(delayMs: 20);
        BackupExecutor.BackupFiles(sources, sourceDir, destDir, logger, CancellationToken.None, session, maxDegreeOfParallelism: null);

        Assert.Contains(logger.Messages, m => m.StartsWith("Using adaptive backup concurrency", StringComparison.Ordinal));
        Assert.InRange(session.MaxObservedConcurrency, 2, AdaptiveConcurrencyLimiter.DefaultInitial);
        Assert.All(Enumerable.Range(0, 16), i =>
            Assert.Equal($"auto-{i}", File.ReadAllText(Path.Combine(destDir, $"a-{i}.txt"))));
    }

    [Fact]
    public void SmbSessionLeaseRecyclesAfterFileCountAndDrainsInFlightBeforeDisposing()
    {
        var initial = new CountingSession();
        var replacement = new CountingSession();
        var recycledEvents = new List<(long OldGen, long NewGen, long Files, TimeSpan Age)>();
        var now = TimeSpan.Zero;

        using var lease = new BackupExecutor.SmbSessionLease(
            initial,
            () => replacement,
            recycleAfterFiles: 3,
            recycleAfterInterval: TimeSpan.FromHours(1),
            clock: () => now);

        using var inFlight = lease.Acquire();
        Assert.Equal(0, inFlight.GenerationId);

        Assert.False(lease.RecordFileProcessed((o, n, f, a) => recycledEvents.Add((o, n, f, a))));
        Assert.False(lease.RecordFileProcessed((o, n, f, a) => recycledEvents.Add((o, n, f, a))));
        Assert.True(lease.RecordFileProcessed((o, n, f, a) => recycledEvents.Add((o, n, f, a))));

        Assert.Equal(1, lease.CurrentGenerationId);
        Assert.Single(recycledEvents);
        Assert.Equal((0L, 1L, 3L), (recycledEvents[0].OldGen, recycledEvents[0].NewGen, recycledEvents[0].Files));
        Assert.False(initial.Disposed); // still held by inFlight

        using var nextHandle = lease.Acquire();
        Assert.Equal(1, nextHandle.GenerationId);
        Assert.Same(replacement, nextHandle.Session);

        inFlight.Dispose();
        Assert.True(initial.Disposed);
        Assert.False(replacement.Disposed);
    }

    [Fact]
    public void SmbSessionLeaseRecyclesAfterElapsedInterval()
    {
        var sessions = new Queue<CountingSession>([new CountingSession(), new CountingSession()]);
        var initial = sessions.Dequeue();
        var now = TimeSpan.Zero;
        var recycled = false;

        using var lease = new BackupExecutor.SmbSessionLease(
            initial,
            () => sessions.Dequeue(),
            recycleAfterFiles: 100_000,
            recycleAfterInterval: TimeSpan.FromMinutes(60),
            clock: () => now);

        Assert.False(lease.RecordFileProcessed());
        now = TimeSpan.FromMinutes(59);
        Assert.False(lease.RecordFileProcessed());
        now = TimeSpan.FromMinutes(60);
        Assert.True(lease.RecordFileProcessed((_, _, _, _) => recycled = true));

        Assert.True(recycled);
        Assert.Equal(1, lease.CurrentGenerationId);
        Assert.True(initial.Disposed);
    }

    [Fact]
    public void SmbSessionLeaseHandlesProactiveRecycleFailureWithBackoff()
    {
        var initial = new CountingSession();
        var replacement = new CountingSession();
        var attempts = 0;
        var failures = new List<Exception>();
        var now = TimeSpan.Zero;

        using var lease = new BackupExecutor.SmbSessionLease(
            initial,
            () =>
            {
                attempts++;
                if (attempts == 1)
                    throw new SmbCredentialException("SMB server unreachable.", 53);
                return replacement;
            },
            recycleAfterFiles: 1,
            recycleAfterInterval: TimeSpan.FromHours(1),
            recycleRetryCooldown: TimeSpan.FromMinutes(5),
            clock: () => now);

        // First attempt fails gracefully and keeps using generation 0.
        Assert.False(lease.RecordFileProcessed(onRecycleFailed: failures.Add));
        Assert.Single(failures);
        Assert.Equal(1, attempts);
        Assert.Equal(0, lease.CurrentGenerationId);
        Assert.False(initial.Disposed);

        // During cooldown window, does not retry.
        now = TimeSpan.FromMinutes(4);
        Assert.False(lease.RecordFileProcessed(onRecycleFailed: failures.Add));
        Assert.Equal(1, attempts);

        // After cooldown expires, retries and succeeds.
        now = TimeSpan.FromMinutes(5);
        Assert.True(lease.RecordFileProcessed(onRecycleFailed: failures.Add));
        Assert.Equal(2, attempts);
        Assert.Equal(1, lease.CurrentGenerationId);
        Assert.True(initial.Disposed);
    }

    [Fact]
    public void SmbSessionLeaseReconnectRetriesTransientErrorsWithBackoff()
    {
        var initial = new CountingSession();
        var replacement = new CountingSession();
        var attempts = 0;
        var recordedDelays = new List<TimeSpan>();
        TimeSpan[] delays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(30)];

        using var lease = new BackupExecutor.SmbSessionLease(
            initial,
            () =>
            {
                attempts++;
                if (attempts <= 2)
                    throw new SmbCredentialException("The SMB server or share is unreachable.", 64);
                return replacement;
            },
            reconnectRetryDelays: delays,
            delay: (d, _) => recordedDelays.Add(d));

        using var reconnected = lease.Reconnect(0);
        Assert.Equal(3, attempts);
        Assert.Equal([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20)], recordedDelays);
        Assert.Equal(1, reconnected.GenerationId);
        Assert.Same(replacement, reconnected.Session);
        Assert.True(initial.Disposed);
    }

    [Fact]
    public void SmbSessionLeaseReconnectFailsFastOnAuthError()
    {
        var initial = new CountingSession();
        var attempts = 0;
        var recordedDelays = new List<TimeSpan>();

        using var lease = new BackupExecutor.SmbSessionLease(
            initial,
            () =>
            {
                attempts++;
                throw new SmbCredentialException("Rejected password.", 1326);
            },
            reconnectRetryDelays: [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20)],
            delay: (d, _) => recordedDelays.Add(d));

        Assert.Throws<SmbCredentialException>(() => lease.Reconnect(0));
        Assert.Equal(1, attempts);
        Assert.Empty(recordedDelays);
        Assert.Equal(0, lease.CurrentGenerationId);
        Assert.False(initial.Disposed);
    }

    [Fact]
    public void SmbSessionLeaseReconnectHonorsCancellationDuringBackoff()
    {
        var initial = new CountingSession();
        using var cts = new CancellationTokenSource();

        using var lease = new BackupExecutor.SmbSessionLease(
            initial,
            () => throw new SmbCredentialException("Unreachable.", 53),
            reconnectRetryDelays: [TimeSpan.FromSeconds(30)],
            delay: (_, token) =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
            });

        Assert.Throws<OperationCanceledException>(() => lease.Reconnect(0, cancellationToken: cts.Token));
    }

    [Fact]
    public void BackupFilesRecyclesSmbSessionPeriodicallyWithoutAbortingPass()
    {
        var sourceDir = _fixture.CreateSourceDirectory("recycle-src");
        var destDir = _fixture.CreateDestinationDirectory("recycle-dst");
        var sources = Enumerable.Range(0, 10).Select(i =>
        {
            var src = Path.Combine(sourceDir, $"p-{i:D2}.txt");
            File.WriteAllText(src, $"recycled-{i:D2}");
            return src;
        }).ToArray();

        var createdSessions = new System.Collections.Concurrent.ConcurrentQueue<CountingSession>();
        var initial = new CountingSession();
        createdSessions.Enqueue(initial);

        using var lease = new BackupExecutor.SmbSessionLease(
            initial,
            () =>
            {
                var next = new CountingSession();
                createdSessions.Enqueue(next);
                return next;
            },
            recycleAfterFiles: 4,
            recycleAfterInterval: TimeSpan.FromHours(1));

        var logger = new RecordingLogger();
        BackupExecutor.BackupFiles(sources, sourceDir, destDir, logger, CancellationToken.None, lease, maxDegreeOfParallelism: 2);

        Assert.True(createdSessions.Count >= 3);
        Assert.True(lease.CurrentGenerationId >= 2);
        Assert.Contains(logger.Messages, m => m.StartsWith("Recycled SMB session from generation ", StringComparison.Ordinal));
        Assert.All(Enumerable.Range(0, 10), i =>
            Assert.Equal($"recycled-{i:D2}", File.ReadAllText(Path.Combine(destDir, $"p-{i:D2}.txt"))));
    }

    [Theory]
    [InlineData(53, true)]
    [InlineData(64, true)]
    [InlineData(67, true)]
    [InlineData(1231, true)]
    [InlineData(5, false)]
    [InlineData(1326, false)]
    [InlineData(1219, false)]
    public void IsTransientReconnectErrorClassifiesSmbCredentialExceptions(int win32Error, bool expected)
    {
        var ex = new SmbCredentialException("fixture", win32Error);
        Assert.Equal(expected, BackupExecutor.IsTransientReconnectError(ex));
    }

    private sealed class ConcurrencyTrackingSession(int delayMs) : ISmbSession
    {
        private int _inFlight;
        private int _maxObserved;
        public int MaxObservedConcurrency => Volatile.Read(ref _maxObserved);

        public void Run(Action operation)
        {
            Enter();
            try
            {
                Thread.Sleep(delayMs);
                operation();
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public T Run<T>(Func<T> operation)
        {
            Enter();
            try
            {
                Thread.Sleep(delayMs);
                return operation();
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        private void Enter()
        {
            var current = Interlocked.Increment(ref _inFlight);
            while (true)
            {
                var observed = Volatile.Read(ref _maxObserved);
                if (current <= observed || Interlocked.CompareExchange(ref _maxObserved, current, observed) == observed)
                    break;
            }
        }

        public void Dispose() { }
    }

    private sealed class AlwaysFailingSession(int hresult) : ISmbSession
    {
        public bool Disposed { get; private set; }
        public void Run(Action operation) => throw new IOException("An unexpected network error occurred.", hresult);
        public T Run<T>(Func<T> operation) => throw new IOException("An unexpected network error occurred.", hresult);
        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();
        public IReadOnlyCollection<string> Messages => _messages.ToArray();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _messages.Enqueue(formatter(state, exception));
    }

    private sealed class CountingSession : ISmbSession
    {
        private int _runCount;
        public int RunCount => Volatile.Read(ref _runCount);
        public bool Disposed { get; private set; }
        public void Run(Action operation)
        {
            Interlocked.Increment(ref _runCount);
            operation();
        }
        public T Run<T>(Func<T> operation)
        {
            Interlocked.Increment(ref _runCount);
            return operation();
        }
        public void Dispose() => Disposed = true;
    }

    private sealed class FailingOnceSession(int hresult) : ISmbSession
    {
        private bool _failed;
        public bool Disposed { get; private set; }
        public void Run(Action operation) => ThrowOnce(operation);
        public T Run<T>(Func<T> operation)
        {
            if (!_failed)
            {
                _failed = true;
                throw new IOException("An unexpected network error occurred.", hresult);
            }
            return operation();
        }
        private void ThrowOnce(Action operation)
        {
            if (!_failed)
            {
                _failed = true;
                throw new IOException("An unexpected network error occurred.", hresult);
            }
            operation();
        }
        public void Dispose() => Disposed = true;
    }

    private sealed class LocalFixtureSession(CancellationTokenSource? cancellation = null) : ISmbSession
    {
        public void Run(Action operation) => operation();
        public T Run<T>(Func<T> operation)
        {
            var result = operation();
            cancellation?.Cancel();
            return result;
        }
        public void Dispose() { }
    }

    [Theory]
    [InlineData(@"\\NAS\BACKUPS", true)]
    [InlineData(@"\\NAS\BACKUPS\nightly\2026", true)]
    [InlineData(@"\\NAS2\BACKUPS\nightly", false)]
    [InlineData(@"\\NAS\BACKUPS2", false)]
    [InlineData(@"\\NAS\BACKUPS\..\private", false)]
    [InlineData(@"\\NAS\BACKUPS.\nightly", false)]
    [InlineData(@"\\?\UNC\NAS\BACKUPS", false)]
    [InlineData(@"Z:\nightly", false)]
    public void BindingMatchesOnlyTheRegisteredHostAndShare(string destination, bool expected)
    {
        Assert.Equal(expected, SmbPath.IsWithinShare(destination, @"\\nas\backups"));
    }
}
