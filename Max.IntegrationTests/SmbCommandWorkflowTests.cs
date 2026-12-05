using System.CommandLine;
using System.Text.Json.Nodes;
using MaxBackup.ServiceApp;
using MaxBackup.Shared;

namespace Max.IntegrationTests;

public sealed class SmbCommandWorkflowTests : IAsyncLifetime
{
    private readonly CliTestHelper _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task ParsedCommandsRegisterRotateTestRemoveAndValidateJobEdits()
    {
        const string share = @"\\test-server\backups";
        const string folder = @"\\TEST-SERVER\BACKUPS\nightly";
        var service = new SmbCredentialService(Path.Combine(_fixture.TestDirectory, "credentials"), (_, _, _) =>
            throw new SmbCredentialException("The SMB server rejected the NAS account or password."));
        var replies = new List<PipeResponse>();
        async Task<PipeResponse> SendAsync(string action, SmbRequest request)
        {
            var reply = await service.HandleAsync(action, request, CancellationToken.None);
            replies.Add(reply);
            return reply;
        }

        var configPath = new Option<string>("--config-path")
        {
            Recursive = true,
            DefaultValueFactory = _ => _fixture.ConfigFilePath
        };
        var verbose = new Option<bool>("--verbose") { Recursive = true };
        var root = new RootCommand();
        root.Options.Add(configPath);
        root.Options.Add(verbose);
        root.Subcommands.Add(new global::Max.SmbCommand(SendAsync, () => "fixture password"));
        root.Subcommands.Add(new global::max.JobsCommand(configPath, verbose, SendAsync));

        Task<int> InvokeAsync(params string[] command) => root.Parse(command).InvokeAsync();

        Assert.Equal(0, await InvokeAsync("smb", "add", share, @"NAS\backup", "--id", "nas-backup"));
        Assert.Equal("nas-backup", replies[^1].Message);
        Assert.Equal(1, await InvokeAsync("smb", "add", share, @"NAS\duplicate", "--id", "nas-backup"));

        Assert.Equal(0, await InvokeAsync("smb", "add", share, @"NAS\backup"));
        var generatedId = replies[^1].Message;
        Assert.Matches("^[a-z0-9]{12}$", generatedId);

        var source = _fixture.CreateSourceDirectory();
        Assert.Equal(0, await InvokeAsync("jobs", "create", "Fixture", source, folder, "--smb-credential-id", "nas-backup"));
        var originalConfig = _fixture.ReadConfigFile();
        Assert.Equal(1, await InvokeAsync("jobs", "modify", "Fixture", "--destination", share + "-other"));
        Assert.Equal(originalConfig, _fixture.ReadConfigFile());

        Assert.Equal(0, await InvokeAsync("jobs", "modify", "Fixture", "--smb-credential-id", generatedId));
        var job = JsonNode.Parse(_fixture.ReadConfigFile())!["Backup"]!["Jobs"]![0]!;
        Assert.Equal(generatedId, job["SmbCredentialId"]!.GetValue<string>());
        Assert.DoesNotContain("fixture password", _fixture.ReadConfigFile());

        Assert.Equal(0, await InvokeAsync("smb", "rotate", generatedId, @"NAS\another"));
        Assert.Equal(@"NAS\another", service.Resolve(generatedId, folder).Account);
        Assert.Equal(1, await InvokeAsync("smb", "test", generatedId, folder));
        Assert.Contains("rejected", replies[^1].Message);
        Assert.Equal(0, await InvokeAsync("smb", "remove", generatedId));
        Assert.Equal(1, await InvokeAsync("smb", "test", generatedId, folder));
        Assert.Contains("not found", replies[^1].Message);
    }

    [Fact]
    public void PasswordReaderInterceptsEveryKeyIncludingBackspace()
    {
        var keys = new Queue<ConsoleKeyInfo>(
        [
            new('a', ConsoleKey.A, false, false, false),
            new('b', ConsoleKey.B, false, false, false),
            new('\b', ConsoleKey.Backspace, false, false, false),
            new('\r', ConsoleKey.Enter, false, false, false)
        ]);

        var password = global::Max.SmbCommand.ReadMaskedPassword(intercept =>
        {
            Assert.True(intercept);
            return keys.Dequeue();
        });

        Assert.Equal("a", password);
        Assert.Empty(keys);
    }
}
