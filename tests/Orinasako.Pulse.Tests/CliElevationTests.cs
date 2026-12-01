using Orinasako.Pulse.Cli;
using Orinasako.Pulse.Contracts;

namespace Orinasako.Pulse.Tests;

public sealed class CliElevationTests
{
    [Theory]
    [InlineData("connect --server https://api.example.test --collectors storage", PulseOperation.Connect)]
    [InlineData("connections list", PulseOperation.ConnectionsList)]
    [InlineData("disconnect connection-1", PulseOperation.Disconnect)]
    [InlineData("sync", PulseOperation.Sync)]
    [InlineData("watch configure consumer C:\\Media", PulseOperation.FileWatchConfigure)]
    [InlineData("watch clear consumer", PulseOperation.FileWatchConfigure)]
    [InlineData("watch list consumer", PulseOperation.FileWatchStatus)]
    [InlineData("system --json", PulseOperation.SystemReport)]
    [InlineData("logs 20", PulseOperation.Logs)]
    public void PrivilegedCommandsMapToTheLocalOperation(string commandLine, PulseOperation expected)
    {
        var arguments = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var operation = PulseCommandElevation.RequiredOperation(arguments);

        Assert.Equal(expected, operation);
        Assert.True(PulseProtocol.RequiresAdministrator(expected));
    }

    [Theory]
    [InlineData("status")]
    [InlineData("help")]
    public void ReadOnlyCommandsDoNotTriggerElevation(string command)
    {
        Assert.Null(PulseCommandElevation.RequiredOperation([command]));
    }

    [Fact]
    public void IncompleteCommandDoesNotTriggerElevation() =>
        Assert.Null(PulseCommandElevation.RequiredOperation(["connect", "--server"]));

    [Fact]
    public void EnrollmentSecretIsNotPartOfTheCommandArguments()
    {
        var arguments = new[] { "connect", "--server", "https://api.example.test", "--collectors", "storage,cpu" };

        Assert.Equal(PulseOperation.Connect, PulseCommandElevation.RequiredOperation(arguments));
        Assert.DoesNotContain("enrollment-code", arguments);
    }
}
