using Orinasako.Pulse.Transport;
using System.Text.Json;
using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Core;
using Orinasako.Pulse.Service;

namespace Orinasako.Pulse.Tests;

public sealed class ContractAndPrivacyTests
{
    [Fact]
    public void ContractHasExplicitMetricAvailabilityAndNoSerialField()
    {
        var disk = new PulseDisk("0123456789ABCDEF0123456789ABCDEF01234567", PulseIdentityConfidence.HardwareId,
            0, "Model", Metric<string>.Unavailable("driver"), Metric<string>.Available("Model", "descriptor"),
            Metric<string>.Unavailable("driver"), Metric<long>.Available(1000, "ioctl"), PulseTechnology.Unknown,
            PulseTransport.Unknown, Metric<int>.Unavailable("driver"), PulseHealth.Unknown, null,
            Metric<int>.Unavailable("smart"), Metric<int>.Unavailable("smart"), Metric<int>.Unavailable("smart"),
            Metric<int>.Unavailable("smart"), Metric<int>.Unavailable("smart"), Metric<int>.Unavailable("smart"),
            Metric<int>.Unavailable("smart"), Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"),
            Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"),
            Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"),
            Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"),
            Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"), Metric<bool>.Unavailable("smart"),
            [], [], DateTimeOffset.UtcNow);

        var json = JsonSerializer.Serialize(disk, PulseContractJson.Options);
        Assert.Contains("\"status\":\"unavailable\"", json);
        Assert.DoesNotContain("serial", json, StringComparison.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("temperatureC").GetProperty("value").ValueKind);
        var roundTrip = JsonSerializer.Deserialize<PulseDisk>(json, PulseContractJson.Options)!;
        Assert.Equal(MetricStatus.Unavailable, roundTrip.TemperatureC.Status);
        Assert.False(roundTrip.TemperatureC.HasValue);
    }

    [Fact]
    public void DiskIdentityIsMachineLocalPseudonymousAndStableForSameHardwareKey()
    {
        var keyPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "identity.key");
        var store = new MachineIdentityStore(keyPath, new TestIdentityProtector());
        var first = store.CreateDiskId("serial|private-serial|model");
        var same = store.CreateDiskId("serial|private-serial|model");
        var otherDisk = store.CreateDiskId("serial|other-serial|model");
        var afterRestart = new MachineIdentityStore(keyPath, new TestIdentityProtector()).CreateDiskId("serial|private-serial|model");

        Assert.Matches("^[0-9A-F]{40}$", first);
        Assert.Equal(first, same);
        Assert.Equal(first, afterRestart);
        Assert.NotEqual(first, otherDisk);
        Assert.Equal(store.CreateAgentId("https://one.example"), store.CreateAgentId("https://one.example/"));
        Assert.NotEqual(store.CreateAgentId("https://one.example"), store.CreateAgentId("https://two.example"));
        Assert.NotEqual(store.CreateRemoteDeviceId("https://one.example", "disk", first),
            store.CreateRemoteDeviceId("https://two.example", "disk", first));
        Assert.DoesNotContain("private-serial", first, StringComparison.Ordinal);
        Directory.Delete(Path.GetDirectoryName(keyPath)!, recursive: true);
    }

    [Fact]
    public void RemoteSnapshotOmitsLocalPathsAndUserDefinedVolumeLabels()
    {
        var keyPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "identity.key");
        var identity = new MachineIdentityStore(keyPath, new TestIdentityProtector());
        var disk = TestDisk("local-disk-id") with { Transport = PulseTransport.Sd };
        var snapshot = new PulseSnapshot(PulseProtocol.Major, PulseProtocol.Minor, DateTimeOffset.UtcNow,
            [disk],
            [new PulseVolume("local-volume-id", "private-label", "NTFS", PulseVolumeKind.Local,
                [@"C:\Users\Person\Mount"], Metric<long>.Available(1024, "test"),
                Metric<long>.Available(512, "test"), Metric<long>.Available(512, "test"), [disk.Id], null, "local-only-mount-fingerprint", @"\\private-nas\family")], []);

        var remote = RemoteTelemetrySanitizer.Snapshot(snapshot, "https://one.example", identity);
        var json = JsonSerializer.Serialize(remote, PulseContractJson.Options);
        Assert.Empty(Assert.Single(remote.Volumes).MountPoints);
        Assert.Null(Assert.Single(remote.Volumes).Label);
        Assert.Null(Assert.Single(remote.Volumes).LocalMountFingerprint);
        Assert.Null(Assert.Single(remote.Volumes).RemoteName);
        Assert.DoesNotContain("private-nas", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PulseTransport.Other, Assert.Single(remote.Disks).Transport);
        Assert.DoesNotContain("local-only-mount-fingerprint", json, StringComparison.Ordinal);
        Assert.NotEqual(disk.Id, Assert.Single(remote.Disks).Id);
        Assert.Null(Assert.Single(remote.Disks).DeviceNumber);
        Assert.DoesNotContain("C:\\Users\\Person", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private-label", json, StringComparison.Ordinal);
        Directory.Delete(Path.GetDirectoryName(keyPath)!, recursive: true);
    }

    [Fact]
    public void NetworkVolumeHasNoPhysicalDiskAssociation()
    {
        var volume = new PulseVolume("id", "nas", null, PulseVolumeKind.Network, ["\\\\server\\share\\"],
            Metric<long>.Unavailable("network volumes are not queried"), Metric<long>.Unavailable("network volumes are not queried"),
            Metric<long>.Unavailable("network volumes are not queried"), [], "Remote NAS SMART is not queried locally.");
        Assert.Equal(PulseVolumeKind.Network, volume.Kind);
        Assert.Empty(volume.PhysicalDiskIds);
    }

    [Fact]
    public void ProtocolMajorIsVersionedAndRefreshIsExplicit()
    {
        var request = new PulseRequest(PulseProtocol.Major, PulseProtocol.Minor, "id", PulseOperation.Refresh, Force: true);
        var json = JsonSerializer.Serialize(request, PulseContractJson.Options);
        var roundTrip = JsonSerializer.Deserialize<PulseRequest>(json, PulseContractJson.Options)!;
        Assert.Equal(PulseOperation.Refresh, roundTrip.Operation);
        Assert.True(roundTrip.Force);
    }

    [Fact]
    public void NonAdministrativeClientsAreRestrictedToLocalReadOperations()
    {
        foreach (var operation in Enum.GetValues<PulseOperation>())
        {
            var readOnly = operation is PulseOperation.Status or PulseOperation.Inventory or
                PulseOperation.Diagnostics or PulseOperation.ResolvePath or PulseOperation.Subscribe or PulseOperation.Watch;
            Assert.Equal(!readOnly, PulseProtocol.RequiresAdministrator(operation));
        }
        Assert.True(PulseProtocol.RequiresAdministrator((PulseOperation)999));
    }

    private sealed class TestIdentityProtector : IMachineKeyProtector
    {
        public byte[] Protect(ReadOnlySpan<byte> plaintext) => plaintext.ToArray().Select(static value => (byte)(value ^ 0x27)).ToArray();
        public byte[] Unprotect(ReadOnlySpan<byte> ciphertext) => ciphertext.ToArray().Select(static value => (byte)(value ^ 0x27)).ToArray();
    }

    private static PulseDisk TestDisk(string id) => new(id, PulseIdentityConfidence.HardwareId, 0, "Test disk",
        Metric<string>.Unavailable("test"), Metric<string>.Unavailable("test"), Metric<string>.Unavailable("test"),
        Metric<long>.Unavailable("test"), PulseTechnology.Unknown, PulseTransport.Unknown,
        Metric<int>.Unavailable("test"), PulseHealth.Unknown, null, Metric<int>.Unavailable("test"),
        Metric<int>.Unavailable("test"), Metric<int>.Unavailable("test"), Metric<int>.Unavailable("test"),
        Metric<int>.Unavailable("test"), Metric<int>.Unavailable("test"), Metric<int>.Unavailable("test"),
        Metric<string>.Unavailable("test"), Metric<string>.Unavailable("test"), Metric<string>.Unavailable("test"),
        Metric<string>.Unavailable("test"), Metric<string>.Unavailable("test"), Metric<string>.Unavailable("test"),
        Metric<string>.Unavailable("test"), Metric<string>.Unavailable("test"), Metric<string>.Unavailable("test"),
        Metric<string>.Unavailable("test"), Metric<string>.Unavailable("test"), Metric<string>.Unavailable("test"),
        Metric<string>.Unavailable("test"), Metric<bool>.Unavailable("test"), [], [], DateTimeOffset.UtcNow);
}
