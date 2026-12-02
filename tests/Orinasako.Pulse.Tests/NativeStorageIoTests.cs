using System.Buffers.Binary;
using Orinasako.Pulse.Core;

namespace Orinasako.Pulse.Tests;

public sealed class NativeStorageIoTests
{
    [Fact]
    public void StoragePropertyQueryCarriesTheFullStructure()
    {
        var query = NativeStorageIo.BuildStoragePropertyQuery(7);

        Assert.Equal(12, query.Length);
        Assert.Equal(12, NativeStorageIo.StoragePropertyQueryLength);
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(query.AsSpan(0, 4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(query.AsSpan(4, 4)));
    }
}
