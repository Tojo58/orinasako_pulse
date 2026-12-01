using System.Text.Json;
using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Service;

namespace Orinasako.Pulse.Tests;

public sealed class NetworkVolumeTests
{
    private static string VolumeId(string remote) => "volume|" + remote.ToLowerInvariant();

    [Fact]
    public void MappedDriveBecomesNetworkVolumeWithCapacityAndUncName()
    {
        var volume = Assert.Single(NetworkVolumes.Build(
            [new NetworkDriveRead("F:\\", @"\\nas\films", 2_000_000_000_000UL, 800_000_000_000UL)], VolumeId));

        Assert.Equal(PulseVolumeKind.Network, volume.Kind);
        Assert.Equal(new[] { "F:\\" }, volume.MountPoints);
        Assert.Equal(@"\\nas\films", volume.RemoteName);
        Assert.Equal(MetricStatus.Available, volume.CapacityBytes.Status);
        Assert.Equal(2_000_000_000_000L, volume.CapacityBytes.Value);
        Assert.Equal(800_000_000_000L, volume.FreeBytes.Value);
        Assert.Equal(1_200_000_000_000L, volume.UsedBytes.Value);
        Assert.Empty(volume.PhysicalDiskIds);
    }

    [Fact]
    public void MalformedWorkerEntriesAreDroppedAndOneShareIsReportedOnce()
    {
        var reads = new NetworkDriveRead?[]
        {
            new NetworkDriveRead("ab", @"\\nas\bad-root", 1, 1),
            new NetworkDriveRead("G:\\", @"C:\local\folder", 1, 1),
            new NetworkDriveRead("H:\\", null!, 1, 1),
            null,
            new NetworkDriveRead("Z:\\", @"\\nas\share", 10, 4),
            new NetworkDriveRead("Y:\\", @"\\NAS\SHARE", 10, 4),
        };

        var volume = Assert.Single(NetworkVolumes.Build(reads, VolumeId));
        Assert.Equal("Z:\\", Assert.Single(volume.MountPoints));
    }

    [Fact]
    public void UnreadableCapacityIsExplicitlyUnavailableInsteadOfZero()
    {
        var volume = Assert.Single(NetworkVolumes.Build(
            [new NetworkDriveRead("Z:\\", @"\\nas\offline", null, null)], VolumeId));

        Assert.Equal(MetricStatus.Unavailable, volume.CapacityBytes.Status);
        Assert.False(volume.CapacityBytes.HasValue);
        Assert.NotNull(volume.CapacityBytes.Detail);
        Assert.Equal(MetricStatus.Unavailable, volume.UsedBytes.Status);
    }

    [Fact]
    public void ServiceAccountNetworkEntriesAreReplacedByUserSessionVolumes()
    {
        var local = new PulseVolume("local-volume", "System", "NTFS", PulseVolumeKind.Local, ["C:\\"],
            Metric<long>.Available(1, "test"), Metric<long>.Available(1, "test"), Metric<long>.Available(0, "test"), [], null);
        var blind = new PulseVolume("blind-network", null, null, PulseVolumeKind.Network, ["Z:\\"],
            Metric<long>.Unavailable("test"), Metric<long>.Unavailable("test"), Metric<long>.Unavailable("test"), [], null);
        var user = NetworkVolumes.Build([new NetworkDriveRead("Z:\\", @"\\nas\share", 10, 4)], VolumeId);

        var merged = NetworkVolumes.Merge([local, blind], user);

        Assert.Equal(2, merged.Count);
        Assert.Equal("local-volume", merged[0].Id);
        Assert.Equal(@"\\nas\share", merged[1].RemoteName);
        Assert.DoesNotContain(merged, volume => volume.Id == "blind-network");
    }

    [Fact]
    public void RemoteNameIsOmittedFromLocalVolumesAndPresentOnNetworkVolumes()
    {
        var local = new PulseVolume("local-volume", "System", "NTFS", PulseVolumeKind.Local, ["C:\\"],
            Metric<long>.Available(1, "test"), Metric<long>.Available(1, "test"), Metric<long>.Available(0, "test"), [], null);
        var network = Assert.Single(NetworkVolumes.Build([new NetworkDriveRead("Z:\\", @"\\nas\share", 10, 4)], VolumeId));

        Assert.DoesNotContain("remoteName", JsonSerializer.Serialize(local, PulseContractJson.Options), StringComparison.Ordinal);
        Assert.Contains("\"remoteName\":", JsonSerializer.Serialize(network, PulseContractJson.Options), StringComparison.Ordinal);
    }
}
