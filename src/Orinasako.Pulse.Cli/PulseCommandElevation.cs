using Orinasako.Pulse.Contracts;

namespace Orinasako.Pulse.Cli;

/// <summary>Maps interactive CLI commands to the local IPC operation they invoke.</summary>
public static class PulseCommandElevation
{
    public static PulseOperation? RequiredOperation(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0) return null;

        return arguments[0].ToLowerInvariant() switch
        {
            "connect" when (arguments.Count is 3 or 5) && arguments[1] == "--server" &&
                (arguments.Count == 3 || arguments[3] == "--collectors") => PulseOperation.Connect,
            "connections" when arguments.Count == 2 && arguments[1] == "list" => PulseOperation.ConnectionsList,
            "disconnect" when arguments.Count == 2 => PulseOperation.Disconnect,
            "sync" when arguments.Count == 1 => PulseOperation.Sync,
            "watch" when arguments.Count == 3 && arguments[1] is "clear" or "list" =>
                arguments[1] == "list" ? PulseOperation.FileWatchStatus : PulseOperation.FileWatchConfigure,
            "watch" when arguments.Count >= 4 && arguments[1] == "configure" => PulseOperation.FileWatchConfigure,
            "system" when arguments.Count == 1 || (arguments.Count == 2 && arguments[1] == "--json") => PulseOperation.SystemReport,
            "logs" => PulseOperation.Logs,
            _ => null
        };
    }
}
