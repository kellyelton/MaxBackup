using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MaxBackup.ServiceApp;

internal interface ISmbSession : IDisposable
{
    void Run(Action operation);
    T Run<T>(Func<T> operation);
}

internal sealed class WindowsSmbSession : ISmbSession
{
    private const int NewCredentialsLogon = 9;
    private const int WinNt50Provider = 3;
    private const uint DiskResource = 1;
    private const uint TemporaryConnection = 4;

    private readonly SafeAccessTokenHandle _token;
    private readonly string _share;

    private WindowsSmbSession(SafeAccessTokenHandle token, string share)
    {
        _token = token;
        _share = share;
    }

    public static WindowsSmbSession Connect(string share, string account, string password)
    {
        var token = CreateNetworkToken(account, password);
        try
        {
            var error = WindowsIdentity.RunImpersonated(token, () =>
            {
                var resource = new NetResource { Type = DiskResource, RemoteName = share };
                // A deviceless, temporary connection belongs to the new logon session.
                return WNetAddConnection2(ref resource, password, account, TemporaryConnection);
            });

            if (error != 0)
                throw new SmbCredentialException(ConnectionError(error), error);

            return new WindowsSmbSession(token, share);
        }
        catch
        {
            token.Dispose();
            throw;
        }
    }

    internal static SafeAccessTokenHandle CreateNetworkToken(string account, string password)
    {
        var separator = account.IndexOf('\\');
        var user = separator < 0 ? account : account[(separator + 1)..];
        var domain = separator < 0 ? (account.Contains('@') ? null : ".") : account[..separator];

        if (!LogonUser(user, domain, password, NewCredentialsLogon, WinNt50Provider, out var token))
        {
            var error = Marshal.GetLastWin32Error();
            token?.Dispose();
            throw new SmbCredentialException($"Could not create an isolated SMB logon session (Windows error {error}).");
        }
        return token;
    }

    public void Run(Action operation) => WindowsIdentity.RunImpersonated(_token, operation);

    public T Run<T>(Func<T> operation) => WindowsIdentity.RunImpersonated(_token, operation);

    public void Dispose()
    {
        try
        {
            // Only this session's share is disconnected. Never force close other handles.
            Run(() => { _ = WNetCancelConnection2(_share, 0, false); });
        }
        finally
        {
            _token.Dispose();
        }
    }

    private static string ConnectionError(int error)
    {
        var reason = error switch
        {
            5 => "Access to the share was denied.",
            53 or 64 or 67 or 1231 => "The SMB server or share is unreachable.",
            86 or 1326 => "The SMB server rejected the NAS account or password.",
            1219 => "Windows reported a conflicting SMB session.",
            _ => "Could not connect to the registered SMB share."
        };

        return $"{reason} (Windows error {error})";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public uint Scope;
        public uint Type;
        public uint DisplayType;
        public uint Usage;
        public string? LocalName;
        public string? RemoteName;
        public string? Comment;
        public string? Provider;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUser(
        string user, string? domain, string password, int logonType, int logonProvider, out SafeAccessTokenHandle token);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NetResource resource, string password, string userName, uint flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string name, uint flags, [MarshalAs(UnmanagedType.Bool)] bool force);
}
