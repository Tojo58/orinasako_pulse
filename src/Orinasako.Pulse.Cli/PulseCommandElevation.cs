using Orinasako.Pulse.Contracts;

namespace Orinasako.Pulse.Cli;

/// <summary>Maps interactive CLI commands to the local IPC operation they invoke.</summary>
public static class PulseCommandElevation
{
    public static StorageOperation? RequiredOperation(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0) return null;

        return arguments[0].ToLowerInvariant() switch
        {
            "connect" when (arguments.Count is 3 or 5) && arguments[1] == "--server" &&
                (arguments.Count == 3 || arguments[3] == "--collectors") => StorageOperation.Connect,
            "connections" when arguments.Count == 2 && arguments[1] == "list" => StorageOperation.ConnectionsList,
            "disconnect" when arguments.Count == 2 => StorageOperation.Disconnect,
            "sync" when arguments.Count == 1 => StorageOperation.Sync,
            "watch" when arguments.Count == 3 && arguments[1] is "clear" or "list" =>
                arguments[1] == "list" ? StorageOperation.FileWatchStatus : StorageOperation.FileWatchConfigure,
            "watch" when arguments.Count >= 4 && arguments[1] == "configure" => StorageOperation.FileWatchConfigure,
            "system" when arguments.Count == 1 || (arguments.Count == 2 && arguments[1] == "--json") => StorageOperation.SystemReport,
            "logs" => StorageOperation.Logs,
            _ => null
        };
    }
}
