using System.Diagnostics;
using System.Text.Json;
using Orinasako.Pulse.Contracts;

namespace Orinasako.Pulse.Service;

/// <summary>Lists direct subdirectories with the active user's permissions through a bounded worker. Never runs as SYSTEM.</summary>
internal static class DirectoryListWorker
{
    private const int MaxDirectories = 300;

    /// <returns>null when no interactive user session can run the worker.</returns>
    internal static async Task<IReadOnlyList<string>?> ScanAsync(string root, CancellationToken token)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "Orinasako.Pulse.Service.exe");
        var output = Path.GetTempFileName();
        Process? child = null;
        try
        {
            // Use the active user's permissions even for local paths. Never fall back to SYSTEM.
            child = InteractiveUserProcess.TryStart(executable, ["--directory-list", root, output], output, out _);
            if (child is null) return null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(20));
            await child.WaitForExitAsync(budget.Token);
            if (child.ExitCode != 0 || new FileInfo(output).Length > 1024 * 1024)
                throw new IOException("Directory worker failed or exceeded its output budget.");
            await using var input = File.OpenRead(output);
            var result = await JsonSerializer.DeserializeAsync<List<string>>(input, PulseContractJson.Options, budget.Token)
                ?? throw new InvalidDataException("Directory worker returned no data.");
            if (result.Count > MaxDirectories || result.Any(path => !IsDirectChild(root, path)))
                throw new InvalidDataException("Directory worker returned invalid paths.");
            return result;
        }
        finally
        {
            if (child is not null)
            {
                try
                {
                    if (!child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                        using var termination = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await child.WaitForExitAsync(termination.Token);
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException) { }
                child.Dispose();
            }
            try { File.Delete(output); } catch (IOException) { }
        }
    }

    private static bool IsDirectChild(string root, string path)
    {
        try
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(path));
            return parent is not null && string.Equals(
                Path.TrimEndingDirectorySeparator(parent), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
    }
}
