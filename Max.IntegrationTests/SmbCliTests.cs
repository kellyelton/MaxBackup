using System.Text.Json;
using System.Text.Json.Nodes;

namespace Max.IntegrationTests;

public sealed class SmbCliTests : IAsyncLifetime
{
    private readonly CliTestHelper _cli = new();

    public Task InitializeAsync() => _cli.InitializeAsync();
    public Task DisposeAsync() => _cli.DisposeAsync();

    [Theory]
    [InlineData("add", "--id")]
    [InlineData("rotate", "account")]
    [InlineData("remove", "id")]
    [InlineData("test", "destination")]
    public async Task HelpExposesSmbWorkflowWithoutAPasswordArgument(string command, string expected)
    {
        var result = await _cli.RunMaxAsync("smb", command, "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(expected, result.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--password", result.AllOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task JobEditsPreserveExistingLinksAndClearOnlyTheSelectedJob()
    {
        var source = _cli.CreateSourceDirectory();
        const string destination = @"\\nas\backup\nightly";
        _cli.CreateConfigFile(new("First", source, destination), new("Second", source, destination));
        var config = JsonNode.Parse(_cli.ReadConfigFile())!;
        var jobs = config["Backup"]!["Jobs"]!.AsArray();
        jobs[0]!["SmbCredentialId"] = "nas-backup";
        jobs[1]!["smbCredentialId"] = "nas-backup";
        File.WriteAllText(_cli.ConfigFilePath, config.ToJsonString());

        var edit = await _cli.RunMaxWithConfigAsync("jobs", "modify", "First", "--include", "*.txt");
        Assert.Equal(0, edit.ExitCode);
        Assert.Equal("nas-backup", GetJob(0).GetProperty("SmbCredentialId").GetString());

        var list = await _cli.RunMaxWithConfigAsync("jobs", "list");
        Assert.Equal(0, list.ExitCode);
        Assert.Contains("nas-backup", list.StandardOutput);

        var conflicting = await _cli.RunMaxWithConfigAsync(
            "jobs", "modify", "First", "--clear-smb-credential", "--smb-credential-id", "other");
        Assert.NotEqual(0, conflicting.ExitCode);
        Assert.Contains("both", conflicting.AllOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("nas-backup", GetJob(0).GetProperty("SmbCredentialId").GetString());

        var clear = await _cli.RunMaxWithConfigAsync("jobs", "modify", "First", "--clear-smb-credential");
        Assert.Equal(0, clear.ExitCode);
        Assert.False(GetJob(0).TryGetProperty("SmbCredentialId", out _));
        Assert.Equal("nas-backup", GetJob(1).GetProperty("SmbCredentialId").GetString());
    }

    [Fact]
    public async Task CreateRejectsCredentialWithLocalDestinationBeforeContactingService()
    {
        var result = await _cli.RunMaxWithConfigAsync(
            "jobs", "create", "First", _cli.CreateSourceDirectory(), _cli.CreateDestinationDirectory(),
            "--smb-credential-id", "nas-backup");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("UNC", result.AllOutput);
        Assert.False(File.Exists(_cli.ConfigFilePath));
    }

    private JsonElement GetJob(int index)
    {
        using var doc = JsonDocument.Parse(_cli.ReadConfigFile());
        return doc.RootElement.GetProperty("Backup").GetProperty("Jobs")[index].Clone();
    }
}
