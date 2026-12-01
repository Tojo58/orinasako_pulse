using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Orinasako.Pulse.Core;

[SupportedOSPlatform("windows")]
internal static class StorageIdentityWmi
{
    private const string StorageNamespace = "root\\Microsoft\\Windows\\Storage";

    public static IReadOnlyDictionary<int, StorageWmiDisk> ReadByDiskNumber()
    {
        var partitions = ReadPartitions();
        var disks = new Dictionary<int, StorageWmiDisk>();
        try
        {
            using var searcher = new ManagementObjectSearcher(StorageNamespace, "SELECT * FROM MSFT_Disk");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    if (Integer(item, "Number") is not { } number || number < 0) continue;
                    var key = (int)number;
                    var uniqueId = Text(item, "UniqueId");
                    disks[key] = new StorageWmiDisk(
                        PartitionStyle(Integer(item, "PartitionStyle")),
                        Text(item, "Guid"),
                        Unsigned(item, "Signature"),
                        Text(item, "Path"),
                        uniqueId is null ? null : new StorageRawIdentifier("msftUniqueId", (int?)Integer(item, "UniqueIdFormat"), null, Encoding.UTF8.GetBytes(uniqueId)),
                        PartitionsOf(partitions, key));
                }
            }
        }
        catch (ManagementException) { }
        catch (UnauthorizedAccessException) { }
        catch (COMException) { }
        catch (InvalidOperationException) { }
        return disks;
    }

    private static Dictionary<int, List<StorageRawPartition>> ReadPartitions()
    {
        var partitions = new Dictionary<int, List<StorageRawPartition>>();
        try
        {
            using var searcher = new ManagementObjectSearcher(StorageNamespace, "SELECT * FROM MSFT_Partition");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    if (Integer(item, "DiskNumber") is not { } disk || disk < 0) continue;
                    if (Integer(item, "PartitionNumber") is not { } number || number < 0) continue;
                    var key = (int)disk;
                    if (!partitions.TryGetValue(key, out var list))
                    {
                        list = [];
                        partitions[key] = list;
                    }
                    list.Add(new StorageRawPartition(number, Unsigned64(item, "Offset"), Unsigned64(item, "Size"),
                        Text(item, "Guid"), Integer(item, "MbrType")));
                }
            }
        }
        catch (ManagementException) { }
        catch (UnauthorizedAccessException) { }
        catch (COMException) { }
        catch (InvalidOperationException) { }
        return partitions;
    }

    private static IReadOnlyList<StorageRawPartition> PartitionsOf(Dictionary<int, List<StorageRawPartition>> partitions, int number)
    {
        if (partitions.TryGetValue(number, out var list)) return list;
        return [];
    }

    private static string? PartitionStyle(long? value) => value switch { 0L => "raw", 1L => "gpt", 2L => "mbr", _ => null };

    private static object? Value(ManagementBaseObject item, string name)
    {
        try { return item[name]; }
        catch (ManagementException) { return null; }
    }

    private static string? Text(ManagementBaseObject item, string name)
    {
        var value = Value(item, name);
        if (value is null) return null;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static long? Integer(ManagementBaseObject item, string name)
    {
        var value = Value(item, name);
        if (value is null) return null;
        try { return Convert.ToInt64(value, CultureInfo.InvariantCulture); }
        catch (Exception error) when (error is FormatException or InvalidCastException or OverflowException) { return null; }
    }

    private static ulong? Unsigned64(ManagementBaseObject item, string name)
    {
        var value = Value(item, name);
        if (value is null) return null;
        try { return Convert.ToUInt64(value, CultureInfo.InvariantCulture); }
        catch (Exception error) when (error is FormatException or InvalidCastException or OverflowException) { return null; }
    }

    private static uint? Unsigned(ManagementBaseObject item, string name)
    {
        var value = Integer(item, name);
        if (value is >= 0 and <= uint.MaxValue) return (uint)value.Value;
        return null;
    }
}
