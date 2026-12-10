using System.Collections.Concurrent;
using System.Security.Cryptography;
using MaxBackup.ServiceApp;
using MaxBackup.ServiceApp.Providers;
using MaxBackup.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Max.IntegrationTests;

public sealed class BackupExecutorServiceTests : IDisposable
{
    private const string Share = @"\\fixture-server\backups";
    private readonly string root = Directory.CreateTempSubdirectory("MaxBackup-worker-").FullName;

    [Fact]
    public async Task UnreadableAzureCredentialLogsJobFailureAndLaterJobsRun()
    {
        var provider = new AzureBlobProviderConfig
        {
            Name = "azure-fixture",
            AccountName = "fixture",
            AccountKey = "enc:" + Convert.ToBase64String(new byte[32]),
            ContainerName = "backups"
        };
        Assert.ThrowsAny<CryptographicException>(() => new StorageProviderFactory([provider]).CreateProvider(provider.Name));
        var azureJob = Job("azure-job", "prefix");
        azureJob.Provider = provider.Name;
        var smbJob = Job("smb-job", Share);
        smbJob.SmbCredentialId = "fixture";
        var smbAttempts = 0;
        var credentials = new SmbCredentialService(Path.Combine(root, "credentials"), (_, _, _) =>
        {
            Interlocked.Increment(ref smbAttempts);
            throw new SmbCredentialException("Fixture connector stops before network access.");
        });
        var added = await credentials.HandleAsync(SmbActions.Add, new SmbRequest
        {
            Id = smbJob.SmbCredentialId,
            Path = Share,
            Account = "fixture-user",
            Password = "fixture-password"
        }, CancellationToken.None);
        Assert.Equal("Success", added.Status);
        var localJob = Job("local-job", Path.Combine(root, "destination"));
        var logger = new WorkerLogger(message => message.StartsWith("Backed up ", StringComparison.Ordinal)
            || message == "Error in backup loop");
        using var worker = CreateWorker([azureJob, smbJob, localJob], [provider], credentials, logger);

        await RunUntilSignaledAsync(worker, logger);

        Assert.Equal(1, smbAttempts);
        var copied = Path.Combine(localJob.Destination, "keep.txt");
        Assert.True(File.Exists(copied), "The backup pass did not reach the later local job.");
        Assert.Equal("fixture data", File.ReadAllText(copied));
        var failure = Assert.Single(logger.Errors, message => message.Contains(azureJob.Name, StringComparison.Ordinal));
        Assert.Contains(provider.Name, failure);
        Assert.Contains(nameof(CryptographicException), failure);
        Assert.DoesNotContain(provider.AccountKey, failure);
        Assert.DoesNotContain("Error in backup loop", logger.Errors);
    }

    [Fact]
    public async Task CancellationDuringJobStopsPassWithoutLoggingFailure()
    {
        var first = Job("first", Path.Combine(root, "first"));
        var later = Job("later", Path.Combine(root, "later"));
        using var cancellation = new CancellationTokenSource();
        var logger = new WorkerLogger(message => message == "Backup worker stopped");
        using var worker = CreateWorker([first, later], [],
            new SmbCredentialService(Path.Combine(root, "credentials")), logger);
        logger.OnMessage = message =>
        {
            if (message.StartsWith("Scanning for files", StringComparison.Ordinal))
                cancellation.Cancel();
        };

        await RunUntilSignaledAsync(worker, logger, cancellation.Token);

        Assert.Empty(logger.Errors);
        Assert.False(File.Exists(Path.Combine(first.Destination, "keep.txt")));
        Assert.False(Directory.Exists(later.Destination));
    }

    private BackupJobConfig Job(string name, string destination)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "keep.txt"), "fixture data");
        return new BackupJobConfig { Name = name, Source = source, Destination = destination, Include = ["**/*"] };
    }

    private BackupExecutorService CreateWorker(BackupJobConfig[] jobs, ProviderConfig[] providers,
        SmbCredentialService credentials, WorkerLogger logger) =>
        new(logger, NullLoggerFactory.Instance, new FixedOptions<BackupConfig>(new() { Jobs = jobs }),
            new FixedOptions<ServiceRootConfig>(new() { Providers = providers }), root, credentials);

    private static async Task RunUntilSignaledAsync(BackupExecutorService worker, WorkerLogger logger,
        CancellationToken stoppingToken = default)
    {
        await worker.StartAsync(stoppingToken);
        try
        {
            await logger.Signal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StopAsync(timeout.Token);
        }
    }

    public void Dispose() => Directory.Delete(root, true);

    private sealed class FixedOptions<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class WorkerLogger(Func<string, bool> signal) : ILogger<BackupExecutorService>
    {
        internal TaskCompletionSource Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<string> Errors { get; } = new();
        internal Action<string>? OnMessage { get; set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (logLevel == LogLevel.Error) Errors.Enqueue(message);
            OnMessage?.Invoke(message);
            if (signal(message)) Signal.TrySetResult();
        }
    }
}
