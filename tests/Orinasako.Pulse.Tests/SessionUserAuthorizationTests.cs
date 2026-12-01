using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Service;

namespace Orinasako.Pulse.Tests;

public sealed class SessionUserAuthorizationTests
{
    [Fact]
    public void SameUserRequiresBothSidsAndEqualityIgnoringCase()
    {
        Assert.True(NamedPipeServer.SameUser("S-1-5-21-1-2-3-1001", "s-1-5-21-1-2-3-1001"));
        Assert.False(NamedPipeServer.SameUser("S-1-5-21-1-2-3-1002", "S-1-5-21-1-2-3-1001"));
        Assert.False(NamedPipeServer.SameUser(null, "S-1-5-21-1-2-3-1001"));
        Assert.False(NamedPipeServer.SameUser("S-1-5-21-1-2-3-1001", null));
        Assert.False(NamedPipeServer.SameUser(string.Empty, string.Empty));
    }

    [Fact]
    public void ActiveConsoleSessionUserResolvesToTheInteractiveUsersSid()
    {
        // Only meaningful when the test itself runs in the active console session (a developer machine).
        if (!OperatingSystem.IsWindows() || System.Diagnostics.Process.GetCurrentProcess().SessionId != (int)WTSGetActiveConsoleSessionId()) return;
        var current = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        Assert.True(NamedPipeServer.SameUser(current, NamedPipeServer.ActiveSessionUserSid()));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

}
