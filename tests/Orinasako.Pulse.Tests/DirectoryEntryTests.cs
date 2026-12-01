using System.Text.Json;
using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Core;

namespace Orinasako.Pulse.Tests;

public sealed class DirectoryEntryTests
{
    [Fact]
    public void EntryPageListsFoldersFirstWithSizes()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "Films"));
        File.WriteAllBytes(Path.Combine(directory, "b.mkv"), new byte[7]);
        File.WriteAllBytes(Path.Combine(directory, "a.txt"), new byte[3]);
        try
        {
            var page = FileSystemInventory.EntryPage(directory);
            Assert.False(page.Truncated);
            Assert.Equal(new[] { "Films", "a.txt", "b.mkv" }, page.Entries.Select(entry => entry.Name));
            Assert.True(page.Entries[0].Directory);
            Assert.Equal(0, page.Entries[0].SizeBytes);
            Assert.Equal(3, page.Entries[1].SizeBytes);
            Assert.Equal(7, page.Entries[2].SizeBytes);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void EntryPageReportsTruncationOnlyWhenEntriesAreLeftOut()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        for (var index = 0; index < 3; index++)
            File.WriteAllBytes(Path.Combine(directory, $"file-{index}.bin"), []);
        try
        {
            var limited = FileSystemInventory.EntryPage(directory, maxEntries: 2);
            Assert.True(limited.Truncated);
            Assert.Equal(2, limited.Entries.Count);
            var complete = FileSystemInventory.EntryPage(directory, maxEntries: 3);
            Assert.False(complete.Truncated);
            Assert.Equal(3, complete.Entries.Count);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void MissingFolderIsDistinctFromEmptyFolder()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.Throws<DirectoryNotFoundException>(() => FileSystemInventory.EntryPage(missing));
    }

    [Fact]
    public void DirectChildCheckRejectsGrandchildrenAndSiblings()
    {
        var root = Path.Combine(Path.GetTempPath(), "pulse-root");
        Assert.True(FileSystemInventory.IsDirectChild(root, Path.Combine(root, "Films")));
        Assert.False(FileSystemInventory.IsDirectChild(root, Path.Combine(root, "Films", "2024")));
        Assert.False(FileSystemInventory.IsDirectChild(root, Path.Combine(root, "..", "other")));
    }

    [Fact]
    public void EntryPageRoundTripsWithoutLosingTimestampPrecision()
    {
        var modified = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(1234567);
        var page = new DirectoryEntryPage("D:\\Films",
            [new DirectoryEntry("a.mkv", "D:\\Films\\a.mkv", false, 42, modified, modified)], true);
        var json = JsonSerializer.Serialize(page, PulseContractJson.Options);
        var back = JsonSerializer.Deserialize<DirectoryEntryPage>(json, PulseContractJson.Options);
        Assert.NotNull(back);
        Assert.Equal(page.Path, back.Path);
        Assert.True(back.Truncated);
        var entry = Assert.Single(back.Entries);
        Assert.Equal("a.mkv", entry.Name);
        Assert.Equal(42, entry.SizeBytes);
        Assert.Equal(modified.UtcTicks, entry.CreatedAt.UtcTicks);
        Assert.Equal(modified.UtcTicks, entry.ModifiedAt.UtcTicks);
    }
}
