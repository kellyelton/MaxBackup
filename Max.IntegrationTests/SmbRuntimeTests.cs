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
