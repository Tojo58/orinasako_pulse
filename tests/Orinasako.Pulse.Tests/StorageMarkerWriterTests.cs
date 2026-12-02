using Orinasako.Pulse.Core;

namespace Orinasako.Pulse.Tests;

public sealed class StorageMarkerWriterTests
{
    [Theory]
    [InlineData(".orinasako-support", true)]
    [InlineData(".a", true)]
    [InlineData("orinasako-support", false)]
    [InlineData(".Orinasako", false)]
    [InlineData("..\\system", false)]
    [InlineData(".a/b", false)]
    [InlineData(".", false)]
    public void Names_are_hidden_lowercase_identifiers(string name, bool valid) =>
        Assert.Equal(valid, StorageMarkerWriter.IsValidName(name));

    [Theory]
    [InlineData("E:\\", true)]
    [InlineData("e:\\", true)]
    [InlineData("E:", false)]
    [InlineData("\\\\server\\share\\", false)]
    [InlineData("E:\\Films\\", false)]
    public void Roots_are_volume_roots_only(string root, bool valid) =>
        Assert.Equal(valid, StorageMarkerWriter.IsVolumeRoot(root));

    [Fact]
    public void Content_is_limited_to_512_utf8_bytes()
    {
        Assert.True(StorageMarkerWriter.IsValidContent(new string('a', 512)));
        Assert.False(StorageMarkerWriter.IsValidContent(new string('a', 513)));
        Assert.False(StorageMarkerWriter.IsValidContent(string.Empty));
        Assert.False(StorageMarkerWriter.IsValidContent(new string('é', 257)));
    }
}
