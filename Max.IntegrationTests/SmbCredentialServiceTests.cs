using MaxBackup.ServiceApp;
using MaxBackup.Shared;

namespace Max.IntegrationTests;

public sealed class SmbCredentialServiceTests : IAsyncLifetime
{
    private const string Share = @"\\test-server\backups";
    private const string Id = "nas-backup";
    private const string TestPassword = "fixture secret";
    private readonly CliTestHelper _fixture = new();
    private string StorePath => Path.Combine(_fixture.TestDirectory, "smb-credentials");

    public Task InitializeAsync() => _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task NamedCredentialSurvivesStoreRestartAndDuplicateCannotReplaceIt()
    {
        var service = new SmbCredentialService(StorePath);
        var added = await service.HandleAsync(SmbActions.Add, NewCredential(), CancellationToken.None);
        Assert.Equal("Success", added.Status);
        Assert.Contains(Id, added.Message);
        Assert.DoesNotContain(TestPassword, added.Message);

        var reopened = new SmbCredentialService(StorePath);
        var duplicate = NewCredential();
        duplicate.Id = Id.ToUpperInvariant();
        duplicate.Password = "unwanted replacement";
        Assert.Equal("Error", (await reopened.HandleAsync(SmbActions.Add, duplicate, CancellationToken.None)).Status);

        var stored = reopened.Resolve(Id, Share);
        Assert.Equal(TestPassword, stored.Password);
        Assert.DoesNotContain(TestPassword, File.ReadAllText(Assert.Single(Directory.GetFiles(StorePath))));
    }

    [Fact]
    public async Task GeneratedIdsHaveTwelveCharactersAndCanBeResolved()
    {
        var service = new SmbCredentialService(StorePath);
        var request = NewCredential();
        request.Id = null;

        var first = await service.HandleAsync(SmbActions.Add, request, CancellationToken.None);
        var second = await service.HandleAsync(SmbActions.Add, request, CancellationToken.None);

        Assert.Equal("Success", first.Status);
        Assert.Equal("Success", second.Status);
        Assert.Matches("^[a-z0-9]{12}$", first.Message);
        Assert.NotEqual(first.Message, second.Message);
        Assert.Equal(TestPassword, service.Resolve(first.Message, Share).Password);
    }

    [Fact]
    public async Task RotatePreservesBindingAndRemoveReportsMissing()
    {
        var service = new SmbCredentialService(StorePath);
        await service.HandleAsync(SmbActions.Add, NewCredential(), CancellationToken.None);

        var rotated = await service.HandleAsync(SmbActions.Rotate, new()
        {
            Id = Id,
            Account = @"NAS\new-user",
            Password = "replacement secret",
            Path = @"\\other\share"
        }, CancellationToken.None);
        Assert.Equal("Success", rotated.Status);
        var credential = service.Resolve(Id, Share.ToUpperInvariant() + @"\subfolder");
        Assert.Equal(@"NAS\new-user", credential.Account);
        Assert.Equal("replacement secret", credential.Password);
        Assert.Throws<SmbCredentialException>(() => service.Resolve(Id, @"\\test-server\backups2"));

        var removed = await service.HandleAsync(SmbActions.Remove, new() { Id = Id }, CancellationToken.None);
        Assert.Equal("Success", removed.Status);
        var error = Assert.Throws<SmbCredentialException>(() => service.Resolve(Id, Share));
        Assert.Contains("not found", error.Message);
    }

    [Fact]
    public async Task ProbeRejectsAnotherShareBeforeOpeningASession()
    {
        var opened = false;
        var service = new SmbCredentialService(StorePath, (_, _, _) =>
        {
            opened = true;
            throw new InvalidOperationException();
        });
        await service.HandleAsync(SmbActions.Add, NewCredential(), CancellationToken.None);
        var result = await service.HandleAsync(SmbActions.Test, new() { Id = Id, Path = Share + "2" }, CancellationToken.None);
        Assert.Equal("Error", result.Status);
        Assert.Contains("registered SMB share", result.Message);
        Assert.False(opened);
    }

    [Fact]
    public async Task UnexpectedProbeFailureIsRedacted()
    {
        var service = new SmbCredentialService(StorePath, (_, _, _) => throw new IOException(TestPassword));
        await service.HandleAsync(SmbActions.Add, NewCredential(), CancellationToken.None);

        var result = await service.HandleAsync(SmbActions.Test, new() { Id = Id, Path = Share }, CancellationToken.None);

        Assert.Equal("Error", result.Status);
        Assert.DoesNotContain(TestPassword, result.Message);
    }

    [Fact]
    public void ProbeLeavesExistingFilesAndCleansUpItsOwnFile()
    {
        var existing = Path.Combine(_fixture.TestDirectory, "existing.txt");
        File.WriteAllText(existing, "keep");

        SmbCredentialService.Probe(_fixture.TestDirectory);

        Assert.Equal(existing, Assert.Single(Directory.GetFiles(_fixture.TestDirectory)));
        Assert.Equal("keep", File.ReadAllText(existing));
    }

    private static SmbRequest NewCredential() => new()
    {
        Id = Id,
        Path = Share,
        Account = @"NAS\backup",
        Password = TestPassword
    };
}
