using System.Buffers.Binary;
using System.Text.Json;
using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Core;
using Orinasako.Pulse.Transport;

namespace Orinasako.Pulse.Tests;

public sealed class StorageIdentityTests
{
    private const string UsbPath = @"\\?\USBSTOR#Disk&Ven_SanDisk&Prod_Cruzer&Rev_1.00#4C530001230123456789&0#{53f56307-b6bf-11d0-94f2-00a0c91efb8b}";
    private const string GeneratedUsbPath = @"\\?\USBSTOR#Disk&Ven_Generic&Prod_Flash&Rev_1.00#6&2a3b4c5d&0&000000#{53f56307-b6bf-11d0-94f2-00a0c91efb8b}";
    private const string GptGuid = "{7F6F1C2E-0A5B-4C3D-9E8F-1A2B3C4D5E6F}";

    [Fact]
    public void DescriptorIdentifiersKeepTypeAssociationAndEveryValidEntry()
    {
        var data = new byte[51];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), 51);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), 2);
        WriteEntry(data, 12, 2, 0, [0x41, 0x42, 0x43, 0x44], 20);
        WriteEntry(data, 32, 8, 1, [0x31, 0x32, 0x33], 0);

        var identifiers = StorageIdentifierParser.Parse(data);

        Assert.Equal(2, identifiers.Count);
        Assert.Equal(2, identifiers[0].Type);
        Assert.Equal(0, identifiers[0].Association);
        Assert.Equal("41424344", Convert.ToHexString(identifiers[0].Value));
        Assert.Equal(8, identifiers[1].Type);
        Assert.Equal(1, identifiers[1].Association);
        Assert.Equal("313233", Convert.ToHexString(identifiers[1].Value));
    }

    [Fact]
    public void TruncatedIdentifierBuffersYieldNoIdentifiersWithoutThrowing()
    {
        Assert.Empty(StorageIdentifierParser.Parse(null));
        Assert.Empty(StorageIdentifierParser.Parse([1, 0, 0, 0, 200, 0, 0, 0, 2, 0, 0, 0]));
        Assert.Empty(StorageIdentifierParser.Parse([1, 0, 0]));
    }

    [Fact]
    public void UsbSerialInstanceIsPseudonymizedAndWindowsGeneratedInstancesAreRejected()
    {
        using var temporary = new TemporaryIdentity();
        var identities = temporary.Store;

        var serial = StorageIdentityBuilder.Build(Input(null, UsbPath), identities);
        Assert.Equal(MetricStatus.Available, serial.UsbInstanceId.Status);
        Assert.Equal(identities.CreateStoragePseudonym("usb-instance", "4C530001230123456789"), serial.UsbInstanceId.Value);
        Assert.False(serial.UsbInstanceGenerated.Value);

        var generated = StorageIdentityBuilder.Build(Input(null, GeneratedUsbPath), identities);
        Assert.Equal(MetricStatus.Unavailable, generated.UsbInstanceId.Status);
        Assert.True(generated.UsbInstanceGenerated.Value);
        Assert.DoesNotContain("2a3b4c5d", Serialize(generated), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlaceholderAndMissingSerialsAreNotTrusted()
    {
        using var temporary = new TemporaryIdentity();
        Assert.Equal("placeholder", StorageIdentityBuilder.Build(Input("00000000", UsbPath), temporary.Store).SerialTrust);
        Assert.Equal("missing", StorageIdentityBuilder.Build(Input(" ", UsbPath), temporary.Store).SerialTrust);
        Assert.Equal("reported", StorageIdentityBuilder.Build(Input("4C530001", UsbPath), temporary.Store).SerialTrust);
    }

    [Fact]
    public void DiskSignatureUsesGptGuidOrNonZeroMbrSignature()
    {
        using var temporary = new TemporaryIdentity();
        var identities = temporary.Store;

        var gpt = StorageIdentityBuilder.Build(Input(null, UsbPath), identities);
        Assert.Equal(identities.CreateStoragePseudonym("disk-guid", "7F6F1C2E-0A5B-4C3D-9E8F-1A2B3C4D5E6F"), gpt.DiskSignatureId.Value);

        var mbr = StorageIdentityBuilder.Build(Input(null, UsbPath, style: "mbr", guid: null, signature: 305441741u), identities);
        Assert.Equal(identities.CreateStoragePseudonym("disk-signature", "305441741"), mbr.DiskSignatureId.Value);

        var zeroSignature = StorageIdentityBuilder.Build(Input(null, UsbPath, style: "mbr", guid: null, signature: 0u), identities);
        Assert.Equal(MetricStatus.Unavailable, zeroSignature.DiskSignatureId.Status);

        var zeroGuid = StorageIdentityBuilder.Build(Input(null, UsbPath, guid: "{00000000-0000-0000-0000-000000000000}"), identities);
        Assert.Equal(MetricStatus.Unavailable, zeroGuid.DiskSignatureId.Status);
    }

    [Fact]
    public void PartitionIdentifiersFollowGuidsOrMbrGeometry()
    {
        using var temporary = new TemporaryIdentity();
        var identities = temporary.Store;

        var gpt = StorageIdentityBuilder.Build(Input(null, UsbPath, partitions:
        [
            new StorageRawPartition(2, 1048576, 52428800, "{AAAAAAAA-0000-4000-8000-000000000002}", null),
            new StorageRawPartition(1, 0, 1024, "{AAAAAAAA-0000-4000-8000-000000000001}", null)
        ]), identities);

        Assert.Equal(2, gpt.PartitionIds.Count);
        Assert.Equal(identities.CreateStoragePseudonym("partition-guid", "AAAAAAAA-0000-4000-8000-000000000001"), gpt.PartitionIds[0]);
        Assert.Equal(identities.CreateStoragePseudonym("partition-guid", "AAAAAAAA-0000-4000-8000-000000000002"), gpt.PartitionIds[1]);
        Assert.Equal(2, gpt.PartitionCount.Value);

        var mbr = StorageIdentityBuilder.Build(Input(null, UsbPath, style: "mbr", guid: null, signature: 42u,
            partitions: [new StorageRawPartition(1, 1048576, 1000, null, 7)]), identities);
        Assert.Equal(identities.CreateStoragePseudonym("partition-mbr", "42|1048576|1000"), Assert.Single(mbr.PartitionIds));
        Assert.Equal(1, mbr.PartitionCount.Value);
    }

    [Fact]
    public void StorageIdentityNeverSerializesRawHardwareValues()
    {
        using var temporary = new TemporaryIdentity();
        var identity = StorageIdentityBuilder.Build(Input("PRIVATE-SERIAL-9", UsbPath,
            partitions: [new StorageRawPartition(1, 1, 1, "{ABCDEF00-0000-4000-8000-000000000001}", null)],
            identifiers: [new StorageRawIdentifier("storageDeviceId", 2, 0, [0x50, 0x52, 0x49, 0x56])]), temporary.Store);

        var json = Serialize(identity);
        Assert.DoesNotContain("PRIVATE-SERIAL-9", json);
        Assert.DoesNotContain("4C530001230123456789", json);
        Assert.DoesNotContain("ABCDEF00-0000-4000-8000-000000000001", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("50524956", json);
    }

    [Fact]
    public void StoragePseudonymsAreMachineLocalAndDomainSeparated()
    {
        using var first = new TemporaryIdentity();
        using var second = new TemporaryIdentity();
        var value = first.Store.CreateStoragePseudonym("disk-guid", "ABC");

        Assert.Matches("^[0-9A-F]{40}$", value);
        Assert.Equal(value, first.Store.CreateStoragePseudonym("disk-guid", "ABC"));
        Assert.NotEqual(value, first.Store.CreateStoragePseudonym("partition-guid", "ABC"));
        Assert.NotEqual(value, second.Store.CreateStoragePseudonym("disk-guid", "ABC"));
    }

    [Fact]
    public void RemoteSnapshotOmitsStorageIdentity()
    {
        using var temporary = new TemporaryIdentity();
        var identity = StorageIdentityBuilder.Build(Input("PRIVATE-SERIAL-9", UsbPath), temporary.Store);
        var snapshot = new PulseSnapshot(PulseProtocol.Major, PulseProtocol.Minor, DateTimeOffset.UtcNow,
            [Disk(identity)], [], []);

        Assert.Contains("storageIdentity", Serialize(snapshot));
        var remote = RemoteTelemetrySanitizer.Snapshot(snapshot, "https://one.example", temporary.Store);
        Assert.Null(Assert.Single(remote.Disks).StorageIdentity);
        Assert.DoesNotContain("storageIdentity", Serialize(remote));
    }

    [Fact]
    public void IdentityConfidenceDistinguishesSerialDeviceInstanceAndSession()
    {
        Assert.Equal(PulseIdentityConfidence.HardwareId, StorageIdentityBuilder.Confidence(true, true));
        Assert.Equal(PulseIdentityConfidence.DeviceInstance, StorageIdentityBuilder.Confidence(false, true));
        Assert.Equal(PulseIdentityConfidence.SessionOnly, StorageIdentityBuilder.Confidence(false, false));
    }

    private static void WriteEntry(byte[] buffer, int offset, uint type, uint association, byte[] payload, ushort nextOffset)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 4, 4), type);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset + 8, 2), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset + 10, 2), nextOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 12, 4), association);
        payload.CopyTo(buffer, offset + 16);
    }

    private static StorageIdentityInput Input(string? serial, string? devicePath, string? style = "gpt", string? guid = GptGuid,
        uint? signature = null, IReadOnlyList<StorageRawPartition>? partitions = null,
        IReadOnlyList<StorageRawIdentifier>? identifiers = null) =>
        new(serial, identifiers ?? Array.Empty<StorageRawIdentifier>(),
            new StorageWmiDisk(style, guid, signature, devicePath, null, partitions ?? Array.Empty<StorageRawPartition>()));

    private static string Serialize(object value) => JsonSerializer.Serialize(value, PulseContractJson.Options);

    private static PulseDisk Disk(PulseStorageIdentity? identity) =>
        new("0123456789ABCDEF0123456789ABCDEF01234567", PulseIdentityConfidence.HardwareId, 0, "Model",
            Metric<string>.Unavailable("driver"), Metric<string>.Available("Model", "descriptor"),
            Metric<string>.Unavailable("driver"), Metric<long>.Available(1000, "ioctl"), PulseTechnology.Unknown,
            PulseTransport.Unknown, Metric<int>.Unavailable("driver"), PulseHealth.Unknown, null,
            Metric<int>.Unavailable("smart"), Metric<int>.Unavailable("smart"), Metric<int>.Unavailable("smart"),
            Metric<int>.Unavailable("smart"), Metric<int>.Unavailable("smart"), Metric<int>.Unavailable("smart"),
            Metric<int>.Unavailable("smart"), Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"),
            Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"),
            Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"),
            Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"),
            Metric<string>.Unavailable("smart"), Metric<string>.Unavailable("smart"), Metric<bool>.Unavailable("smart"),
            [], [], DateTimeOffset.UtcNow, identity);

    private sealed class TemporaryIdentity : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

        public TemporaryIdentity()
        {
            Directory.CreateDirectory(directory);
            Store = new MachineIdentityStore(Path.Combine(directory, "identity.key"), new TestProtector());
        }

        public MachineIdentityStore Store { get; }

        public void Dispose() => Directory.Delete(directory, recursive: true);
    }

    private sealed class TestProtector : IMachineKeyProtector
    {
        public byte[] Protect(ReadOnlySpan<byte> plaintext) => plaintext.ToArray().Select(static value => (byte)(value ^ 0x27)).ToArray();
        public byte[] Unprotect(ReadOnlySpan<byte> ciphertext) => ciphertext.ToArray().Select(static value => (byte)(value ^ 0x27)).ToArray();
    }
}
