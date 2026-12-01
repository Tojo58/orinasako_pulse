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
    public void OnlyDirectoryListingMayUseTheActiveSessionUserException()
    {
        foreach (var operation in Enum.GetValues<PulseOperation>())
            Assert.Equal(operation == PulseOperation.Directories, PulseProtocol.AllowsActiveSessionUser(operation));
        Assert.True(PulseProtocol.RequiresAdministrator(PulseOperation.Directories));
    }
}
