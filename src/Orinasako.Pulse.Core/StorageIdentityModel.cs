using System.Buffers.Binary;

namespace Orinasako.Pulse.Core;

internal sealed record StorageRawIdentifier(string Source, int? Type, int? Association, byte[] Value);

internal sealed record StorageRawPartition(long Number, ulong? Offset, ulong? Size, string? PartitionGuid, long? MbrType);

internal sealed record StorageWmiDisk(string? PartitionStyle, string? DiskGuid, uint? MbrSignature, string? DevicePath,
    StorageRawIdentifier? UniqueId, IReadOnlyList<StorageRawPartition> Partitions);

internal sealed record StorageIdentityInput(string? DescriptorSerial, IReadOnlyList<StorageRawIdentifier> Identifiers,
    StorageWmiDisk? Wmi);

internal static class StorageIdentifierParser
{
    private const int HeaderLength = 12;
    private const int EntryHeaderLength = 16;
    private const int MaxVisitedEntries = 64;

    public static IReadOnlyList<StorageRawIdentifier> Parse(byte[]? data)
    {
        if (data is not { Length: >= HeaderLength }) return [];
        var size = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4)), (uint)data.Length);
        var identifiers = new List<StorageRawIdentifier>();
        var next = HeaderLength;
        for (var visited = 0; visited < MaxVisitedEntries && next + EntryHeaderLength <= size; visited++)
        {
            var length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(next + 8, 2));
            var nextOffset = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(next + 10, 2));
            if (length > 0 && next + EntryHeaderLength + length <= size)
                identifiers.Add(new StorageRawIdentifier("storageDeviceId",
                    (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(next + 4, 4)),
                    (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(next + 12, 4)),
                    data.AsSpan(next + EntryHeaderLength, length).ToArray()));
            if (nextOffset == 0) break;
            next += nextOffset;
        }
        return identifiers;
    }
}
