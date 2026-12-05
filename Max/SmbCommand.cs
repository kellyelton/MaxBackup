using System.CommandLine;
using System.Text;
using MaxBackup.Shared;

namespace Max;

internal sealed class SmbCommand : Command
{
    private readonly Func<string, SmbRequest, Task<PipeResponse>> _requestAsync;
    private readonly Func<string?> _readPassword;

    public SmbCommand() : this(RequestAsync, PromptForPassword) { }

    internal SmbCommand(Func<string, SmbRequest, Task<PipeResponse>> requestAsync, Func<string?> readPassword)
        : base("smb", "Manage SMB destination credentials in the MaxBackup service")
    {
        _requestAsync = requestAsync;
        _readPassword = readPassword;

        var add = new Command("add", "Register a credential for a UNC share");
        var share = new Argument<string>("share") { Description = @"UNC share root, for example \\server\backups" };
        var addAccount = AccountArgument();
        var namedId = new Option<string?>("--id") { Description = "Credential ID (default: generate 12 characters)" };
        add.Arguments.Add(share);
        add.Arguments.Add(addAccount);
        add.Options.Add(namedId);
        add.SetAction(async (parse, _) =>
        {
            var path = parse.GetValue(share)!;
            if (!SmbPath.TryGetShareRoot(path, out var root) ||
                !string.Equals(path.TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase))
                return ReportError(@"Specify a UNC share root such as \\server\share.");

            return await SendWithPasswordAsync(SmbActions.Add, parse.GetValue(namedId), root, parse.GetValue(addAccount)!);
        });

        var rotate = new Command("rotate", "Replace the account and password for a saved credential");
        var rotateId = IdArgument();
        var rotateAccount = AccountArgument();
        rotate.Arguments.Add(rotateId);
        rotate.Arguments.Add(rotateAccount);
        rotate.SetAction((parse, _) =>
            SendWithPasswordAsync(SmbActions.Rotate, parse.GetValue(rotateId), null, parse.GetValue(rotateAccount)!));

        var remove = new Command("remove", "Delete a saved credential");
        var removeId = IdArgument();
        remove.Arguments.Add(removeId);
        remove.SetAction((parse, _) => SendAsync(SmbActions.Remove, new() { Id = parse.GetValue(removeId) }));

        var test = new Command("test", "Ask the service to write, read and delete a probe file");
        var testId = IdArgument();
        var destination = new Argument<string>("destination") { Description = "Existing UNC destination directory" };
        test.Arguments.Add(testId);
        test.Arguments.Add(destination);
        test.SetAction((parse, _) => SendAsync(SmbActions.Test, new()
        {
            Id = parse.GetValue(testId),
            Path = parse.GetValue(destination)
        }));

        Subcommands.Add(add);
        Subcommands.Add(test);
        Subcommands.Add(rotate);
        Subcommands.Add(remove);
    }

    private static Argument<string> IdArgument() => new("id") { Description = "Saved credential ID" };
    private static Argument<string> AccountArgument() => new("account") { Description = @"NAS account, for example NAS\backup" };

    internal static async Task<bool> ValidateLinkAsync(
        string id,
        string destination,
        string? provider,
        Func<string, SmbRequest, Task<PipeResponse>> requestAsync)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            ReportError("Specify an SMB credential ID.");
            return false;
        }

        if (!string.IsNullOrEmpty(provider) || !SmbPath.TryGetShareRoot(destination, out _))
        {
            ReportError("An SMB credential requires a UNC destination and cannot be used with a cloud provider.");
            return false;
        }

        var response = await requestAsync(SmbActions.Validate, new() { Id = id, Path = destination });
        if (response.Status == "Success")
            return true;

        ReportError(response.Message);
        return false;
    }

    private async Task<int> SendWithPasswordAsync(string action, string? id, string? path, string account)
    {
        var password = _readPassword();
        if (password == null)
            return ReportError("Run this command in an interactive console to enter the NAS password.");

        if (password.Length == 0)
            return ReportError("The NAS password cannot be empty.");

        return await SendAsync(action, new() { Id = id, Path = path, Account = account, Password = password });
    }

    private static string? PromptForPassword()
    {
        if (Console.IsInputRedirected)
            return null;

        Console.Write("NAS password: ");
        var password = ReadMaskedPassword(Console.ReadKey);
        Console.WriteLine();
        return password;
    }

    internal static string ReadMaskedPassword(Func<bool, ConsoleKeyInfo> readKey)
    {
        var password = new StringBuilder();
        while (true)
        {
            var key = readKey(true); // Intercept so the console never echoes the key.
            if (key.Key == ConsoleKey.Enter)
                break;

            if (key.Key == ConsoleKey.Backspace)
            {
                if (password.Length > 0)
                    password.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                password.Append(key.KeyChar);
            }
        }

        return password.ToString();
    }

    private async Task<int> SendAsync(string action, SmbRequest request)
    {
        var response = await _requestAsync(action, request);
        if (response.Status != "Success")
            return ReportError(response.Message);

        Console.WriteLine(response.Message);
        return 0;
    }

    internal static async Task<PipeResponse> RequestAsync(string action, SmbRequest request)
    {
        var responses = await PipeClient.SendRequestAsync(action, smb: request);
        return responses.LastOrDefault() is { } response && (response.IsFinal || response.Status == "Error")
            ? response
            : new PipeResponse { Status = "Error", Message = "The MaxBackup service returned no final response." };
    }

    private static int ReportError(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
