using Hisui.Pdf.Core.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>The start screen reads recent files in full only from local fixed disks (<see cref="PathLocality"/>): a
/// network or removable path keeps its icon. A fake query stands in for the system; a gated one for a dead server.</summary>
public class PathLocalityTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private sealed class FakeDrives
    {
        public readonly Dictionary<string, DriveType> Types = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Asked = [];
        public readonly ManualResetEventSlim Release = new(true);
        public int QueryThread;

        public PathLocality Locality(bool windows = true, int timeoutMs = 5_000) =>
            new(windows, Query, TimeSpan.FromMilliseconds(timeoutMs));

        private DriveType Query(string key)
        {
            QueryThread = Environment.CurrentManagedThreadId;
            lock (Asked) Asked.Add(key);
            Release.Wait(Wait); // bounded: a query run on the caller fails the test, not hangs it
            return Types.TryGetValue(key, out var type) ? type : throw new IOException("no such drive");
        }
    }

    private static bool Local(PathLocality locality, string path) => Answer(locality.IsLocalAsync(path));

    private static bool Answer(Task<bool> task)
    {
        Assert.True(task.Wait(Wait), "query did not finish");
        return task.Result;
    }

    [Theory]
    [InlineData(@"\\server\share\a.pdf")]
    [InlineData("//server/share/a.pdf")]
    [InlineData(@"\\?\UNC\server\share\a.pdf")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData("a.pdf")]
    [InlineData(@"docs\a.pdf")]
    [InlineData("C:a.pdf")]
    [InlineData("")]
    public void Windows_UncDeviceAndRelativePaths_AreNotLocal_WithoutAsking(string path)
    {
        var drives = new FakeDrives { Types = { [@"C:\"] = DriveType.Fixed } };

        Assert.False(Local(drives.Locality(), path));
        Assert.Empty(drives.Asked);
    }

    [Theory]
    [InlineData(DriveType.Fixed, true)]
    [InlineData(DriveType.Ram, true)]
    [InlineData(DriveType.Network, false)]
    [InlineData(DriveType.Removable, false)]
    [InlineData(DriveType.CDRom, false)]
    [InlineData(DriveType.NoRootDirectory, false)]
    [InlineData(DriveType.Unknown, false)]
    public void Windows_DriveLetter_IsLocalOnlyOnFixedOrRamDisks(DriveType type, bool local)
    {
        var drives = new FakeDrives { Types = { [@"Z:\"] = type } };

        Assert.Equal(local, Local(drives.Locality(), @"Z:\work\a.pdf"));
        Assert.Equal([@"Z:\"], drives.Asked);
    }

    [Fact]
    public void Windows_ExtendedLengthAndForwardSlashPaths_AskTheirDrive()
    {
        var drives = new FakeDrives { Types = { [@"C:\"] = DriveType.Fixed } };
        var locality = drives.Locality();

        Assert.True(Local(locality, @"\\?\C:\long\a.pdf"));
        Assert.True(Local(locality, "c:/docs/a.pdf"));
        Assert.Equal([@"C:\"], drives.Asked); // one query per drive, whatever the case or form of the path
    }

    [Fact]
    public void Drive_IsAskedOnce_OffTheCallingThread()
    {
        var drives = new FakeDrives { Types = { [@"D:\"] = DriveType.Network } };
        drives.Release.Reset();
        var locality = drives.Locality();

        var first = locality.IsLocalAsync(@"D:\a.pdf"); // used to be a synchronous query on the UI thread
        var second = locality.IsLocalAsync(@"d:\other\b.pdf");

        Assert.False(first.IsCompleted);
        drives.Release.Set();
        Assert.False(Answer(first));
        Assert.False(Answer(second));
        Assert.Single(drives.Asked);
        Assert.NotEqual(Environment.CurrentManagedThreadId, drives.QueryThread);
    }

    [Fact]
    public void Drive_ThatDoesNotAnswerInTime_IsNotLocal()
    {
        var drives = new FakeDrives { Types = { [@"M:\"] = DriveType.Fixed } };
        drives.Release.Reset(); // a mapped drive whose server is gone
        var locality = drives.Locality(timeoutMs: 100);

        var started = Environment.TickCount64;
        Assert.False(Local(locality, @"M:\a.pdf"));
        Assert.True(Environment.TickCount64 - started < 4_000, "waited for the query instead of the time limit");
        drives.Release.Set();
    }

    [Fact]
    public void FailingQuery_IsNotLocal()
    {
        var drives = new FakeDrives(); // no such drive: the query throws

        Assert.False(Local(drives.Locality(), @"Q:\a.pdf"));
    }

    [Theory]
    [InlineData("/home/u/a.pdf", "/home/u")]
    [InlineData("/a.pdf", "/")]
    [InlineData("a.pdf", null)]
    [InlineData("docs/a.pdf", null)]
    [InlineData("", null)]
    public void Unix_KeyIsTheFolder(string path, string? key) =>
        Assert.Equal(key, PathLocality.Key(path, windows: false));

    [Fact]
    public void Unix_FolderAnswer_IsShared_AndRelativePathsAreNotLocal()
    {
        var drives = new FakeDrives { Types = { ["/home/u"] = DriveType.Fixed } };
        var locality = drives.Locality(windows: false);

        Assert.True(Local(locality, "/home/u/a.pdf"));
        Assert.True(Local(locality, "/home/u/b.pdf"));
        Assert.False(Local(locality, "a.pdf"));
        Assert.Equal(["/home/u"], drives.Asked);
    }

    [Theory]
    [InlineData("/home/u/docs", "/home/")]
    [InlineData("/mnt/nas/x", "/mnt/nas")]
    [InlineData("/mnt/nasx", "/")] // a sibling with the same prefix is not inside the mount
    [InlineData("/", "/")]
    public void MountOf_TakesTheLongestMountHoldingTheFolder(string folder, string mount) =>
        Assert.Equal(mount, PathLocality.MountOf(folder, ["/", "/home/", "/mnt/nas", "/boot"]));

    [Theory]
    [InlineData("/media/u/USB", true)]
    [InlineData("/run/media/u/USB", true)]
    [InlineData("/Volumes/Stick", true)]
    [InlineData("/", false)]
    [InlineData("/home", false)]
    public void RemovableMounts_AreRecognised(string mount, bool removable) =>
        Assert.Equal(removable, PathLocality.IsRemovableMount(mount));
}
