using Hisui.Pdf.Core.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>The recent-files list probes paths through <see cref="FileProbe"/>; an unreachable share
/// (\\server\share\x.pdf) blocks a check for the SMB timeout, which used to freeze the UI thread for 14-28 s.
/// A gated fake reader stands in for the dead share, a settable clock for time.</summary>
public class FileProbeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private static readonly FileProbe.FileStatus Found = new(true, 1234, new DateTime(2026, 1, 2));
    private static readonly FileProbe.FileStatus Missing = default;

    private sealed class FakeDisk
    {
        private readonly Dictionary<string, int> _reads = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Dead = new(StringComparer.OrdinalIgnoreCase); // block until Revive
        public readonly ManualResetEventSlim Revive = new(false);
        public FileProbe.FileStatus Next = Found;
        public int ReaderThread;
        public long Now;

        public FileProbe Probe(int ttlMs = 30_000) =>
            new(Read, () => Interlocked.Read(ref Now), TimeSpan.FromMilliseconds(ttlMs));

        public int Reads(string path) { lock (_reads) return _reads.GetValueOrDefault(path); }

        private FileProbe.FileStatus Read(string path)
        {
            ReaderThread = Environment.CurrentManagedThreadId;
            lock (_reads) _reads[path] = _reads.GetValueOrDefault(path) + 1;
            if (Dead.Contains(path)) Revive.Wait(Wait); // bounded: a check run on the caller fails the test, not hangs it
            return Next;
        }
    }

    private static FileProbe.FileStatus Done(Task<FileProbe.FileStatus> task)
    {
        Assert.True(task.Wait(Wait), "probe did not finish");
        return task.Result;
    }

    [Fact]
    public void StatusAsync_ReturnsAtOnce_WhileTheCheckIsBlocked()
    {
        var disk = new FakeDisk { Dead = { "dead.pdf" } };
        var probe = disk.Probe();

        var task = probe.StatusAsync("dead.pdf"); // used to be a synchronous FileInfo.Exists on the caller

        Assert.False(task.IsCompleted);
        disk.Revive.Set();
        Assert.Equal(Found, Done(task));
        Assert.NotEqual(Environment.CurrentManagedThreadId, disk.ReaderThread);
    }

    [Fact]
    public void DeadPath_DoesNotDelayOtherPaths()
    {
        var disk = new FakeDisk { Dead = { "dead.pdf" } };
        var probe = disk.Probe();

        var dead = probe.StatusAsync("dead.pdf");
        var alive = probe.StatusAsync("alive.pdf");

        Assert.Equal(Found, Done(alive));
        Assert.False(dead.IsCompleted);
        disk.Revive.Set();
        Done(dead);
    }

    [Fact]
    public void RunningCheck_IsShared_EvenByAFreshRequest()
    {
        var disk = new FakeDisk { Dead = { "dead.pdf" } };
        var probe = disk.Probe();

        var first = probe.StatusAsync("dead.pdf");
        var second = probe.StatusAsync("dead.pdf");
        var fresh = probe.StatusAsync("dead.pdf", fresh: true);

        Assert.Same(first, second);
        Assert.Same(first, fresh);
        disk.Revive.Set();
        Done(first);
        Assert.Equal(1, disk.Reads("dead.pdf"));
    }

    [Fact]
    public void FinishedResult_IsReusedUntilTheTtlRunsOut()
    {
        var disk = new FakeDisk();
        var probe = disk.Probe(ttlMs: 30_000);
        var first = probe.StatusAsync("a.pdf");
        Done(first);

        disk.Now += 29_999;
        Assert.Same(first, probe.StatusAsync("a.pdf"));
        Assert.Equal(1, disk.Reads("a.pdf"));

        disk.Now += 1;
        var second = probe.StatusAsync("a.pdf");
        Assert.NotSame(first, second);
        Done(second);
        Assert.Equal(2, disk.Reads("a.pdf"));
    }

    [Fact]
    public void TtlCounts_FromWhenTheCheckFinished()
    {
        var disk = new FakeDisk { Dead = { "dead.pdf" } };
        var probe = disk.Probe(ttlMs: 30_000);
        var first = probe.StatusAsync("dead.pdf");

        disk.Now += 21_000; // the SMB timeout elapses while the check runs
        disk.Revive.Set();
        Done(first);
        disk.Now += 20_000;

        Assert.Same(first, probe.StatusAsync("dead.pdf"));
    }

    [Fact]
    public void Fresh_BypassesAFinishedResult()
    {
        var disk = new FakeDisk();
        var probe = disk.Probe();
        var first = probe.StatusAsync("a.pdf");
        Done(first);

        var fresh = probe.StatusAsync("a.pdf", fresh: true);

        Assert.NotSame(first, fresh);
        Done(fresh);
        Assert.Equal(2, disk.Reads("a.pdf"));
        Assert.Same(fresh, probe.StatusAsync("a.pdf")); // and replaces it
    }

    [Fact]
    public void ExistsAsync_ChecksAgain()
    {
        var disk = new FakeDisk();
        var probe = disk.Probe();
        Done(probe.StatusAsync("a.pdf"));

        disk.Next = Missing;
        var exists = probe.ExistsAsync("a.pdf");

        Assert.True(exists.Wait(Wait));
        Assert.False(exists.Result);
        Assert.Equal(2, disk.Reads("a.pdf"));
    }

    [Fact]
    public void LastKnown_KeepsThePreviousResult_WhileARecheckRuns()
    {
        var disk = new FakeDisk { Next = Missing };
        var probe = disk.Probe();
        Assert.Null(probe.LastKnown("a.pdf"));
        Done(probe.StatusAsync("a.pdf"));

        disk.Dead.Add("a.pdf");
        disk.Next = Found;
        var recheck = probe.StatusAsync("a.pdf", fresh: true);

        Assert.False(recheck.IsCompleted);
        Assert.Equal(Missing, probe.LastKnown("a.pdf"));
        disk.Revive.Set();
        Done(recheck);
        Assert.Equal(Found, probe.LastKnown("a.pdf"));
    }

    [Fact]
    public void Forget_DropsTheResult_SoTheNextLookRereads()
    {
        var disk = new FakeDisk();
        var probe = disk.Probe();
        var first = probe.StatusAsync("a.pdf");
        Done(first);

        probe.Forget("a.pdf");

        Assert.Null(probe.LastKnown("a.pdf"));
        Assert.NotSame(first, probe.StatusAsync("a.pdf"));
    }

    [Fact]
    public void PathCase_SharesTheEntryOnWindows()
    {
        var disk = new FakeDisk();
        var probe = disk.Probe();
        var lower = probe.StatusAsync(@"c:\docs\a.pdf");
        Done(lower);

        var upper = probe.StatusAsync(@"C:\Docs\A.PDF");

        Assert.Equal(OperatingSystem.IsWindows(), ReferenceEquals(lower, upper));
    }

    [Fact]
    public void ReadFile_ReportsSizeAndWriteTime_AndMissingOrMalformedAsNotFound()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fileprobe-{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, new byte[5000]);
        try
        {
            var status = FileProbe.ReadFile(path);
            Assert.True(status.Exists);
            Assert.Equal(5000, status.Length);
            Assert.Equal(File.GetLastWriteTime(path), status.LastWriteTime);
        }
        finally { File.Delete(path); }

        Assert.False(FileProbe.ReadFile(path).Exists);
        Assert.False(FileProbe.ReadFile("bad\0name.pdf").Exists);
        Assert.False(FileProbe.ReadFile("").Exists);
    }
}
