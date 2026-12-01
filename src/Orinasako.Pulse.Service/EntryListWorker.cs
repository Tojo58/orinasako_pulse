using System.Diagnostics;
using System.Text.Json;
using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Core;

namespace Orinasako.Pulse.Service;

/// <summary>Lists the direct children of a folder with the active user's permissions through a bounded worker. Never runs as SYSTEM.</summary>
internal static class EntryListWorker
{
    private const long MaxOutputBytes = 4 * 1024 * 1024;

    /// <returns>null when no interactive user session can run the worker.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist for the active user.</exception>
    internal static async Task<DirectoryEntryPage?> ScanAsync(string root, CancellationToken token)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "PulseService.exe");
        var output = Path.GetTempFileName();
        Process? child = null;
        try
        {
            child = InteractiveUserProcess.TryStart(executable, ["--entry-list", root, output], output, out _);
            if (child is null) return null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(20));
            await child.WaitForExitAsync(budget.Token);
            if (child.ExitCode == 2) throw new DirectoryNotFoundException("The requested folder does not exist.");
            if (child.ExitCode != 0 || new FileInfo(output).Length > MaxOutputBytes)
                throw new IOException("Entry worker failed or exceeded its output budget.");
            await using var input = File.OpenRead(output);
            var result = await JsonSerializer.DeserializeAsync<DirectoryEntryPage>(input, PulseContractJson.Options, budget.Token)
                ?? throw new InvalidDataException("Entry worker returned no data.");
            if (result.Entries.Count > FileSystemInventory.MaxListedEntries || result.Entries.Any(entry => !IsValidEntry(root, entry)))
                throw new InvalidDataException("Entry worker returned invalid entries.");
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

    private static bool IsValidEntry(string root, DirectoryEntry entry) =>
        entry.Name.Length is > 0 and <= 260
        && entry.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && entry.SizeBytes >= 0
        && (!entry.Directory || entry.SizeBytes == 0)
        && Path.GetFileName(entry.Path) == entry.Name
        && FileSystemInventory.IsDirectChild(root, entry.Path);
}
