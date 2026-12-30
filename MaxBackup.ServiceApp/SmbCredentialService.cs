using System.Security.Cryptography;
using System.Text.Json;
using MaxBackup.Shared;

namespace MaxBackup.ServiceApp;

public sealed class SmbCredentialService
{
    private const string IdAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
    private readonly string _storePath;
    private readonly Func<string, string, string, ISmbSession> _connect;
    private readonly object _storeLock = new();

    public SmbCredentialService() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "MaxBackup", "smb-credentials"))
    {
    }

    internal SmbCredentialService(string storePath, Func<string, string, string, ISmbSession>? connect = null)
    {
        _storePath = storePath;
        _connect = connect ?? WindowsSmbSession.Connect;
    }

    internal async Task<PipeResponse> HandleAsync(string action, SmbRequest? request, CancellationToken stoppingToken)
    {
        try
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (request == null)
                throw new SmbCredentialException("An SMB request is required.");

            string message;
            switch (action)
            {
                case SmbActions.Add:
                    message = Add(request);
                    break;
                case SmbActions.Rotate:
                    Rotate(request);
                    message = "SMB credential rotated.";
                    break;
                case SmbActions.Remove:
                    Remove(request.Id);
                    message = "SMB credential removed.";
                    break;
                case SmbActions.Validate:
                    Resolve(request.Id, request.Path);
                    message = "SMB credential matches the destination.";
                    break;
                case SmbActions.Test:
                    await Task.Run(() =>
                    {
                        using var session = Connect(request.Id, request.Path);
                        stoppingToken.ThrowIfCancellationRequested();
                        session.Run(() => Probe(request.Path!));
                    }, stoppingToken);
                    message = "The service wrote, read and deleted the SMB probe file.";
                    break;
                default:
                    throw new SmbCredentialException("Unknown SMB action.");
            }

            return new() { Status = "Success", Message = message, IsFinal = true };
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SmbCredentialException ex)
        {
            return new() { Status = "Error", Message = ex.Message, IsFinal = true };
        }
        catch (Exception ex) when (action == SmbActions.Test && ex is IOException or UnauthorizedAccessException)
        {
            return new()
            {
                Status = "Error",
                Message = $"The SMB probe could not write, read or delete the file (error 0x{ex.HResult:X8}). Verify the destination exists and the NAS account has access.",
                IsFinal = true
            };
        }
        catch (Exception)
        {
            return new() { Status = "Error", Message = "The service could not complete the SMB credential request.", IsFinal = true };
        }
    }

    internal SmbCredential Resolve(string? id, string? destination)
    {
        var file = RecordPath(id);
        if (!SmbPath.TryGetShareRoot(destination, out _))
            throw new SmbCredentialException("An SMB credential requires a valid UNC destination.");

        var record = Read(file, id!);
        if (!SmbPath.IsWithinShare(destination, record.Share))
            throw new SmbCredentialException("The destination must use the registered SMB share.");

        var password = CredentialProtection.IsEncrypted(record.ProtectedPassword)
            ? CredentialProtection.TryDecrypt(record.ProtectedPassword, out _)
            : null;
        if (string.IsNullOrEmpty(password))
            throw new SmbCredentialException("The service cannot decrypt this SMB credential. Rotate it to set a new password.");

        return new SmbCredential(record.Share, record.Account, password);
    }

    internal ISmbSession Connect(string? id, string? destination)
    {
        var credential = Resolve(id, destination);
        return _connect(credential.Share, credential.Account, credential.Password);
    }

    private string Add(SmbRequest request)
    {
        if (!SmbPath.TryGetShareRoot(request.Path, out var root) ||
            !string.Equals(root, request.Path!.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new SmbCredentialException("Specify a UNC share root when registering an SMB credential.");

        var record = MakeRecord(root, request);
        lock (_storeLock)
        {
            var id = request.Id;
            if (id == null)
            {
                do
                {
                    id = RandomNumberGenerator.GetString(IdAlphabet, 12);
                }
                while (File.Exists(RecordPath(id)));
            }

            var file = RecordPath(id);
            if (File.Exists(file))
                throw new SmbCredentialException($"SMB credential '{id}' already exists. Use rotate to replace it.");

            Save(file, record, overwrite: false);
            return id;
        }
    }

    private void Rotate(SmbRequest request)
    {
        var file = RecordPath(request.Id);
        lock (_storeLock)
        {
            var previous = Read(file, request.Id!);
            Save(file, MakeRecord(previous.Share, request), overwrite: true);
        }
    }

    private void Remove(string? id)
    {
        var file = RecordPath(id);
        lock (_storeLock)
        {
            if (!File.Exists(file))
                throw Missing(id!);

            File.Delete(file);
        }
    }

    private StoredCredential Read(string file, string id)
    {
        lock (_storeLock)
        {
            try
            {
                var record = JsonSerializer.Deserialize<StoredCredential>(File.ReadAllText(file));
                if (record == null || !SmbPath.TryGetShareRoot(record.Share, out var root) ||
                    !string.Equals(root, record.Share, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(record.Account) || record.Account.Contains('\0'))
                    throw new SmbCredentialException("The stored SMB credential record is invalid.");

                return record;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw Missing(id);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                throw new SmbCredentialException("The service cannot read the stored SMB credential.");
            }
        }
    }

    private static SmbCredentialException Missing(string id) => new($"SMB credential '{id}' was not found.");

    private void Save(string file, StoredCredential record, bool overwrite)
    {
        Directory.CreateDirectory(_storePath);
        var temp = Path.Combine(_storePath, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, record);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, file, overwrite);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static StoredCredential MakeRecord(string share, SmbRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Account) || request.Account.Contains('\0') ||
            string.IsNullOrEmpty(request.Password) || request.Password.Contains('\0'))
            throw new SmbCredentialException("Specify a valid NAS account and password.");

        return new(share, request.Account, CredentialProtection.Encrypt(request.Password));
    }

    private string RecordPath(string? id)
    {
        if (id == null || id.Length is < 1 or > 64 ||
            !char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')))
            throw new SmbCredentialException("Use an SMB credential ID of 1 to 64 ASCII letters, numbers, hyphens, underscores or dots, starting with a letter or number.");

        if (!Path.IsPathFullyQualified(_storePath))
            throw new SmbCredentialException("The service's Windows profile directory could not be resolved.");

        return Path.Combine(_storePath, $"credential-{id.ToLowerInvariant()}.json");
    }

    internal static void Probe(string destination)
    {
        var path = Path.Combine(destination, $".maxbackup-smb-probe-{Guid.NewGuid():N}.tmp");
        var expected = RandomNumberGenerator.GetBytes(32);
        var created = false;
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(expected);
                stream.Flush(flushToDisk: true);
            }
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(expected))
                throw new SmbCredentialException("The SMB probe contents did not match.");
        }
        finally
        {
            if (created)
                File.Delete(path);
        }
    }

    private sealed record StoredCredential(string Share, string Account, string ProtectedPassword);
}

internal sealed class SmbCredential(string share, string account, string password)
{
    public string Share { get; } = share;
    public string Account { get; } = account;
    public string Password { get; } = password;
}

internal sealed class SmbCredentialException(string message, int? windowsErrorCode = null) : Exception(message)
{
    public int? WindowsErrorCode { get; } = windowsErrorCode;
}
