using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Core;

namespace Orinasako.Pulse.Service;

/// <summary>A mapped network drive, read inside the active user's session where the drive letter exists.</summary>
public sealed record NetworkDriveRead(string DriveRoot, string RemoteName, ulong? TotalBytes, ulong? FreeBytes);

/// <summary>Pure mapping and merging of network volumes. Testable without Windows.</summary>
internal static class NetworkVolumes
{
    private const string CapacitySource = "GetDiskFreeSpaceEx";

    public static bool IsValidDriveRoot(string? root) =>
        root is { Length: 3 } && char.IsAsciiLetterUpper(root[0]) && root[1] == ':' && root[2] == '\\';

    public static bool IsValidRemoteName(string? remote) =>
        remote is not null && remote.StartsWith(@"\\", StringComparison.Ordinal) && remote.Length > 2 && remote.Length <= 1024;

    /// <summary>Keeps well-formed entries only, one volume per remote share, so a worker output cannot inject arbitrary paths.</summary>
    public static IReadOnlyList<PulseVolume> Build(IEnumerable<NetworkDriveRead?> reads, Func<string, string> createVolumeId) =>
        reads.Where(read => read is not null && IsValidDriveRoot(read.DriveRoot) && IsValidRemoteName(read.RemoteName))
            .Select(read => read!)
            .DistinctBy(read => read.RemoteName, StringComparer.OrdinalIgnoreCase)
            .Select(read => ToVolume(read, createVolumeId))
            .ToArray();

    /// <summary>Replaces the service-account view of network volumes, which cannot see mapped drives, by the user-session view.</summary>
    public static IReadOnlyList<PulseVolume> Merge(IReadOnlyList<PulseVolume> local, IReadOnlyList<PulseVolume> network) =>
        [.. local.Where(volume => volume.Kind != PulseVolumeKind.Network), .. network];

    private static PulseVolume ToVolume(NetworkDriveRead read, Func<string, string> createVolumeId)
    {
        var total = ToLong(read.TotalBytes);
        var free = ToLong(read.FreeBytes);
        var capacity = total is { } totalBytes ? Metric<long>.Available(totalBytes, CapacitySource)
            : Metric<long>.Unavailable(CapacitySource, "Capacité non lue dans la session utilisateur.");
        var freeMetric = free is { } freeBytes ? Metric<long>.Available(freeBytes, CapacitySource)
            : Metric<long>.Unavailable(CapacitySource, "Espace libre non lu dans la session utilisateur.");
        var used = total is { } capacityBytes && free is { } availableBytes && capacityBytes >= availableBytes
            ? Metric<long>.Available(capacityBytes - availableBytes, CapacitySource)
            : Metric<long>.Unavailable(CapacitySource, "Espace utilisé indisponible.");
        return new PulseVolume(createVolumeId(read.RemoteName), null, null, PulseVolumeKind.Network,
            [read.DriveRoot], capacity, freeMetric, used, [], null, null, read.RemoteName);
    }

    private static long? ToLong(ulong? value) => value is { } number && number <= long.MaxValue ? (long)number : null;
}

/// <summary>Runs in the user's session (PulseService.exe --network-volumes): mapped drives exist only there.</summary>
[SupportedOSPlatform("windows")]
internal static class NetworkVolumeProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable,
        out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnectionW(string localName, StringBuilder remoteName, ref int length);

    public static async Task<IReadOnlyList<NetworkDriveRead>> ReadMappedDrivesAsync(TimeSpan perDrive)
    {
        var drives = DriveInfo.GetDrives().Where(static drive => drive.DriveType == DriveType.Network)
            .Select(static drive => (Root: drive.Name, Remote: ReadRemoteName(drive.Name.TrimEnd('\\'))))
            .Where(static drive => drive.Remote is not null)
            .ToArray();
        // An unreachable share can block GetDiskFreeSpaceEx for minutes. Each drive gets its own budget: a drive that
        // does not answer is reported without capacity instead of making the whole scan time out.
        return await Task.WhenAll(drives.Select(async drive =>
        {
            var capacity = Task.Run(() => GetDiskFreeSpaceEx(drive.Root, out var free, out var total, out _)
                ? (Total: (ulong?)total, Free: (ulong?)free)
                : (Total: null, Free: null));
            try
            {
                var value = await capacity.WaitAsync(perDrive);
                return new NetworkDriveRead(drive.Root, drive.Remote!, value.Total, value.Free);
            }
            catch (TimeoutException) { return new NetworkDriveRead(drive.Root, drive.Remote!, null, null); }
        }));
    }

    private static string? ReadRemoteName(string localName)
    {
        var length = 1024;
        var buffer = new StringBuilder(length);
        return WNetGetConnectionW(localName, buffer, ref length) == 0 ? buffer.ToString() : null;
    }
}

public sealed class NetworkVolumeScanner(MachineIdentityStore identities, ILogger<NetworkVolumeScanner> logger)
{
    public async Task<IReadOnlyList<PulseVolume>> ScanAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return [];
        var executable = Path.Combine(AppContext.BaseDirectory, "PulseService.exe");
        var output = Path.GetTempFileName();
        Process? child = null;
        try
        {

            child = InteractiveUserProcess.TryStart(executable, ["--network-volumes", output], output, out _);
            if (child is null) return [];
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(20));
            await child.WaitForExitAsync(budget.Token);
            if (child.ExitCode != 0 || new FileInfo(output).Length > 256 * 1024)
            {
                logger.LogWarning("Network volume worker failed or exceeded its output budget (exit {Code}).", child.ExitCode);
                return [];
            }
            await using var input = File.OpenRead(output);
            var reads = await JsonSerializer.DeserializeAsync<List<NetworkDriveRead?>>(input, PulseContractJson.Options, budget.Token) ?? [];
            return NetworkVolumes.Build(reads, identities.CreateVolumeId);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException or JsonException
            or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            logger.LogWarning("Network volume scan unavailable ({Type}).", error.GetType().Name);
            return [];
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
}
