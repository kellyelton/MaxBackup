using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using MaxBackup.ServiceApp;
using Microsoft.Win32.SafeHandles;

namespace Max.IntegrationTests;

public sealed class WindowsSmbSessionTests
{
    [Fact]
    public async Task DestinationScopesUseDistinctLogonSessionsAndRestoreTheOriginal()
    {
        var original = CurrentLogonId();
        using var first = WindowsSmbSession.CreateNetworkToken(@"FIXTURE\first", "fixture password");
        using var second = WindowsSmbSession.CreateNetworkToken(@"FIXTURE\second", "fixture password");

        // Move off the initiating thread just as the executor does. Each synchronous
        // destination scope establishes and then reverts its own identity.
        var firstId = await Task.Run(() => WindowsIdentity.RunImpersonated(first, CurrentLogonId));
        var secondId = await Task.Run(() => WindowsIdentity.RunImpersonated(second, CurrentLogonId));

        Assert.NotEqual(original, firstId);
        Assert.NotEqual(original, secondId);
        Assert.NotEqual(firstId, secondId);
        Assert.Equal(original, CurrentLogonId());
    }

    [Fact]
    public async Task SingleNetworkTokenSupportsConcurrentRunImpersonatedCalls()
    {
        var original = CurrentLogonId();
        using var token = WindowsSmbSession.CreateNetworkToken(@"FIXTURE\parallel", "fixture password");

        var observed = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            var impersonated = WindowsIdentity.RunImpersonated(token, () =>
            {
                Thread.Sleep(15);
                return CurrentLogonId();
            });
            Assert.Equal(original, CurrentLogonId());
            return impersonated;
        })));

        Assert.All(observed, id => Assert.NotEqual(original, id));
        Assert.Single(observed.Distinct());
        Assert.Equal(original, CurrentLogonId());
    }

    private static long CurrentLogonId()
    {
        using var identity = WindowsIdentity.GetCurrent();
        // TOKEN_STATISTICS starts with TokenId followed by AuthenticationId (the logon LUID).
        var buffer = new byte[56];
        if (!GetTokenInformation(identity.AccessToken, 10, buffer, buffer.Length, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return BitConverter.ToInt64(buffer, 8);
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle token, int informationClass, [Out] byte[] information, int size, out int returnLength);
}
