using Orinasako.Pulse.Cli;
using Orinasako.Pulse.Contracts;

namespace Orinasako.Pulse.Tests;

public sealed class CliElevationTests
{
    [Theory]
    [InlineData("connect --server https://api.example.test --collectors storage", StorageOperation.Connect)]
    [InlineData("connections list", StorageOperation.ConnectionsList)]
    [InlineData("disconnect connection-1", StorageOperation.Disconnect)]
    [InlineData("sync", StorageOperation.Sync)]
    [InlineData("watch configure consumer C:\\Media", StorageOperation.FileWatchConfigure)]
    [InlineData("watch clear consumer", StorageOperation.FileWatchConfigure)]
    [InlineData("watch list consumer", StorageOperation.FileWatchStatus)]
    [InlineData("system --json", StorageOperation.SystemReport)]
    [InlineData("logs 20", StorageOperation.Logs)]
    public void PrivilegedCommandsMapToTheLocalOperation(string commandLine, StorageOperation expected)
    {
        var arguments = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var operation = PulseCommandElevation.RequiredOperation(arguments);

        Assert.Equal(expected, operation);
        Assert.True(StorageProtocol.RequiresAdministrator(expected));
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

        Assert.Equal(StorageOperation.Connect, PulseCommandElevation.RequiredOperation(arguments));
        Assert.DoesNotContain("enrollment-code", arguments);
    }
}
