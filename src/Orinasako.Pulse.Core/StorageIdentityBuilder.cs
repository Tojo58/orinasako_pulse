using System.Globalization;
using Orinasako.Pulse.Contracts;

namespace Orinasako.Pulse.Core;

internal static class StorageIdentityBuilder
{
    private const int MaxIdentifiers = 16;
    private const int MaxPartitions = 64;

    public static PulseIdentityConfidence Confidence(bool hasSerial, bool hasDeviceId) =>
        hasSerial ? PulseIdentityConfidence.HardwareId
        : hasDeviceId ? PulseIdentityConfidence.DeviceInstance
        : PulseIdentityConfidence.SessionOnly;

    public static PulseStorageIdentity Build(StorageIdentityInput input, MachineIdentityStore identities)
    {
        var disk = input.Wmi;
        var raw = disk?.UniqueId is { } unique ? input.Identifiers.Append(unique) : input.Identifiers;
        var identifiers = raw.Take(MaxIdentifiers)
            .Select(identifier => new PulseStorageIdentifier(identifier.Source, identifier.Type, identifier.Association,
                identities.CreateStoragePseudonym("identifier",
                    $"{identifier.Source}|{identifier.Type}|{identifier.Association}|{Convert.ToHexString(identifier.Value)}")))
            .ToArray();
        var partitions = (disk?.Partitions ?? Array.Empty<StorageRawPartition>())
            .OrderBy(static partition => partition.Number)
            .Take(MaxPartitions)
            .ToArray();
        var partitionIds = partitions
            .Select(partition => PartitionIdentifier(partition, disk, identities))
            .OfType<string>()
            .ToArray();
        var usb = UsbInstance(disk, identities);
        return new PulseStorageIdentity(
            disk?.PartitionStyle is { } style
                ? Metric<string>.Available(style, "MSFT_Disk.PartitionStyle")
                : Metric<string>.Unavailable("MSFT_Disk.PartitionStyle", "Storage partition style unavailable."),
            DiskSignature(disk, identities),
            disk is null
                ? Metric<int>.Unavailable("MSFT_Partition", "Storage partition query unavailable.")
                : Metric<int>.Available(partitions.Length, "MSFT_Partition"),
            partitionIds,
            usb.Id,
            usb.Generated,
            SerialTrust(input.DescriptorSerial),
            identifiers);
    }

    private static Metric<string> DiskSignature(StorageWmiDisk? disk, MachineIdentityStore identities)
    {
        if (disk is null) return Metric<string>.Unavailable("MSFT_Disk", "Storage disk query unavailable.");
        if (disk.PartitionStyle == "gpt" && NormalizeGuid(disk.DiskGuid) is { } guid)
            return Metric<string>.Available(identities.CreateStoragePseudonym("disk-guid", guid), "MSFT_Disk.Guid");
        if (disk.PartitionStyle == "mbr" && disk.MbrSignature is { } signature && signature != 0)
            return Metric<string>.Available(
                identities.CreateStoragePseudonym("disk-signature", signature.ToString(CultureInfo.InvariantCulture)),
                "MSFT_Disk.Signature");
        return Metric<string>.Unavailable("MSFT_Disk", "No non-zero GPT disk GUID or MBR disk signature was exposed.");
    }

    private static string? PartitionIdentifier(StorageRawPartition partition, StorageWmiDisk? disk, MachineIdentityStore identities)
    {
        if (NormalizeGuid(partition.PartitionGuid) is { } guid)
            return identities.CreateStoragePseudonym("partition-guid", guid);
        var signature = disk?.MbrSignature;
        if (signature is null or 0 || partition.Offset is not { } offset || partition.Size is not { } size)
            return null;
        return identities.CreateStoragePseudonym("partition-mbr", $"{signature.Value}|{offset}|{size}");
    }

    private static (Metric<string> Id, Metric<bool> Generated) UsbInstance(StorageWmiDisk? disk, MachineIdentityStore identities)
    {
        if (disk?.DevicePath is not { } path)
            return (Metric<string>.Unavailable("MSFT_Disk.Path", "Device path unavailable."),
                Metric<bool>.Unavailable("MSFT_Disk.Path", "Device path unavailable."));
        if (!path.Contains("USBSTOR#", StringComparison.OrdinalIgnoreCase))
            return (Metric<string>.Unsupported("MSFT_Disk.Path", "Not a USB mass-storage device."),
                Metric<bool>.Unsupported("MSFT_Disk.Path", "Not a USB mass-storage device."));
        var segments = path.Split('#');
        var instance = segments.Length > 2 ? segments[2] : string.Empty;
        var parts = instance.Split('&');
        if (parts.Length > 2)
            return (Metric<string>.Unavailable("MSFT_Disk.Path", "Windows generated this instance identifier; it is tied to the port, not to the device."),
                Metric<bool>.Available(true, "MSFT_Disk.Path"));
        var serial = parts[0];
        if (serial.Length < 4 || LooksPlaceholder(serial))
            return (Metric<string>.Unavailable("MSFT_Disk.Path", "The USB serial is missing or a placeholder."),
                Metric<bool>.Available(false, "MSFT_Disk.Path"));
        return (Metric<string>.Available(identities.CreateStoragePseudonym("usb-instance", serial), "MSFT_Disk.Path"),
            Metric<bool>.Available(false, "MSFT_Disk.Path"));
    }

    private static string SerialTrust(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return "missing";
        return LooksPlaceholder(serial.Trim()) ? "placeholder" : "reported";
    }

    private static bool LooksPlaceholder(string value) =>
        value.Length < 4
        || value.All(character => character == value[0])
        || value.All(static character => character is '0' or 'F' or 'f' or '-' or ' ');

    private static string? NormalizeGuid(string? value)
    {
        var text = value?.Trim().Trim('{', '}').ToUpperInvariant();
        return string.IsNullOrEmpty(text) || text.All(static character => character is '0' or '-') ? null : text;
    }
}
