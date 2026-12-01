using Orinasako.Pulse.Installer;

namespace Orinasako.Pulse.Tests;

public sealed class InstallerPathTests
{
    private const string Install = @"C:\Program Files\Orinasako Pulse";

    [Fact]
    public void AddAppendsInstallDirectoryOnceAndKeepsExistingEntries()
    {
        var path = ServiceInstaller.AddPathEntry(@"C:\Windows\system32;C:\Tools", Install);
        Assert.Equal(@"C:\Windows\system32;C:\Tools;" + Install, path);
        Assert.Equal(path, ServiceInstaller.AddPathEntry(path, Install));
    }

    [Fact]
    public void AddRecognisesEquivalentEntriesRegardlessOfCaseAndTrailingSeparator()
    {
        var existing = @"C:\WINDOWS;c:\program files\orinasako pulse\";
        Assert.Equal(existing, ServiceInstaller.AddPathEntry(existing, Install));
    }

    [Fact]
    public void AddOnEmptyPathReturnsOnlyTheInstallDirectory()
    {
        Assert.Equal(Install, ServiceInstaller.AddPathEntry(string.Empty, Install));
    }

    [Fact]
    public void RemoveKeepsOtherEntriesInOrder()
    {
        var path = @"C:\Windows\system32;" + Install + @";C:\Tools;c:\program files\orinasako pulse\";
        Assert.Equal(@"C:\Windows\system32;C:\Tools", ServiceInstaller.RemovePathEntry(path, Install));
    }

    [Fact]
    public void RemoveLeavesPathUntouchedWhenInstallDirectoryIsAbsent()
    {
        Assert.Equal(@"C:\Windows\system32;C:\Tools", ServiceInstaller.RemovePathEntry(@"C:\Windows\system32;C:\Tools", Install));
    }
}
