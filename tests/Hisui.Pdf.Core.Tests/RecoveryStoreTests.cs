using Hisui.Pdf.Core.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Crash-recovery copies: atomic write, list, delete, stale cleanup, corrupt entries skipped, and the
/// "is the writer still running" check. A temp folder per test, a settable clock and a fake process table.</summary>
public sealed class RecoveryStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hisui-recovery-tests", Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private readonly Dictionary<int, DateTime?> _running = [];

    private RecoveryStore Store() => new(_folder, () => _now,
        pid => _running.TryGetValue(pid, out var start) ? (true, start) : (false, null), log: null);

    private static RecoveryInfo Info(string? path = @"C:\docs\a.pdf", string title = "a.pdf", int pid = 4242,
        DateTime? start = null) => new(path, title, pid, start, "1.0.0");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Write_ThenList_ReturnsTheEntry_AndItsPdf()
    {
        var store = Store();
        var id = RecoveryStore.NewId();
        var start = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

        Assert.True(store.Write(id, [1, 2, 3], Info(start: start)));

        var entry = Assert.Single(store.List());
        Assert.Equal(id, entry.Id);
        Assert.Equal(@"C:\docs\a.pdf", entry.Info.OriginalPath);
        Assert.Equal("a.pdf", entry.Info.Title);
        Assert.Equal(4242, entry.Info.ProcessId);
        Assert.Equal(start, entry.Info.ProcessStartUtc);
        Assert.Equal("1.0.0", entry.Info.AppVersion);
        Assert.Equal(_now, entry.SavedAtUtc);
        Assert.Equal(DateTimeKind.Utc, entry.SavedAtUtc.Kind);
        Assert.Equal(new byte[] { 1, 2, 3 }, store.ReadPdf(id));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp")); // the temp file was moved into place
    }

    [Fact]
    public void Write_AgainWithTheSameId_ReplacesTheCopy()
    {
        var store = Store();
        var id = RecoveryStore.NewId();
        store.Write(id, [1], Info(title: "old"));
        _now = _now.AddMinutes(2);

        store.Write(id, [2, 2], Info(path: null, title: "new"));

        var entry = Assert.Single(store.List());
        Assert.Equal("new", entry.Info.Title);
        Assert.Null(entry.Info.OriginalPath);
        Assert.Equal(_now, entry.SavedAtUtc);
        Assert.Equal(new byte[] { 2, 2 }, store.ReadPdf(id));
        Assert.Equal(2, Directory.GetFiles(_folder).Length);
    }

    [Fact]
    public void List_IsNewestFirst()
    {
        var store = Store();
        var older = RecoveryStore.NewId();
        var newer = RecoveryStore.NewId();
        store.Write(older, [1], Info());
        _now = _now.AddMinutes(5);
        store.Write(newer, [1], Info());

        Assert.Equal([newer, older], store.List().Select(e => e.Id));
    }

    [Fact]
    public void List_OfAMissingFolder_IsEmpty_AndNothingThrows()
    {
        var store = Store();
        Assert.Empty(store.List());
        Assert.Equal(0, store.RemoveStale());
        Assert.True(store.Delete(RecoveryStore.NewId()));
        Assert.Null(store.ReadPdf(RecoveryStore.NewId()));
    }

    [Fact]
    public void List_SkipsCorruptAndIncompleteEntries()
    {
        var store = Store();
        var good = RecoveryStore.NewId();
        store.Write(good, [1], Info());
        var corrupt = RecoveryStore.NewId();
        File.WriteAllText(Path.Combine(_folder, corrupt + ".json"), "{ not json");
        File.WriteAllBytes(Path.Combine(_folder, corrupt + ".pdf"), [1]);
        var noPdf = RecoveryStore.NewId();
        store.Write(noPdf, [1], Info());
        File.Delete(Path.Combine(_folder, noPdf + ".pdf"));
        var noJson = RecoveryStore.NewId(); // a first write interrupted before its metadata
        File.WriteAllBytes(Path.Combine(_folder, noJson + ".pdf"), [1]);
        var emptyTitle = RecoveryStore.NewId();
        File.WriteAllText(Path.Combine(_folder, emptyTitle + ".json"), """{ "Title": "", "SavedAtUtc": "2026-12-01T10:00:00Z" }""");
        File.WriteAllBytes(Path.Combine(_folder, emptyTitle + ".pdf"), [1]);
        File.WriteAllText(Path.Combine(_folder, "not-an-id.json"), """{ "Title": "x", "SavedAtUtc": "2026-12-01T10:00:00Z" }""");
        File.WriteAllBytes(Path.Combine(_folder, "not-an-id.pdf"), [1]);

        Assert.Equal([good], store.List().Select(e => e.Id));
    }

    [Fact]
    public void Write_RejectsAnIdThatIsNotOurs()
    {
        var store = Store();
        Assert.False(store.Write(@"..\evil", [1], Info()));
        Assert.False(store.Write("ABCDEF0123456789ABCDEF0123456789", [1], Info())); // upper case is not NewId's
        Assert.False(store.Delete(@"..\..\settings"));
        Assert.Null(store.ReadPdf(@"..\x"));
        Assert.False(Directory.Exists(_folder));
    }

    [Fact]
    public void Delete_RemovesBothFiles()
    {
        var store = Store();
        var keep = RecoveryStore.NewId();
        var gone = RecoveryStore.NewId();
        store.Write(keep, [1], Info());
        store.Write(gone, [1], Info());

        Assert.True(store.Delete(gone));

        Assert.Equal([keep], store.List().Select(e => e.Id));
        Assert.Equal(2, Directory.GetFiles(_folder).Length);
    }

    [Fact]
    public void Write_FailingOnDisk_ReturnsFalse_AndKeepsThePreviousCopy()
    {
        // The failure is a Windows sharing violation (the target held open without delete sharing); elsewhere the
        // rename succeeds.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Needs Windows file-sharing semantics");
        var store = Store();
        var id = RecoveryStore.NewId();
        store.Write(id, [1], Info());
        var pdf = Path.Combine(_folder, id + ".pdf");

        using (new FileStream(pdf, FileMode.Open, FileAccess.Read, FileShare.Read)) // held open: the move can't replace it
            Assert.False(store.Write(id, [2], Info()));

        Assert.Equal(new byte[] { 1 }, store.ReadPdf(id));
        Assert.Single(store.List());
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void Write_ToAnUnusableFolder_ReturnsFalse()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_folder)!);
        File.WriteAllText(_folder, "a file where the folder should be");
        try
        {
            var store = Store();
            Assert.False(store.Write(RecoveryStore.NewId(), [1], Info()));
            Assert.Empty(store.List());
        }
        finally { File.Delete(_folder); }
    }

    [Fact]
    public void RemoveStale_DeletesEntriesOlderThan14Days_Only()
    {
        var store = Store();
        var old = RecoveryStore.NewId();
        store.Write(old, [1], Info());
        _now = _now.AddDays(10);
        var recent = RecoveryStore.NewId();
        store.Write(recent, [1], Info());
        _now = _now.AddDays(4).AddMinutes(1); // old: 14 days 1 minute, recent: 4 days

        Assert.Equal(2, store.RemoveStale());

        Assert.Equal([recent], store.List().Select(e => e.Id));
        Assert.False(File.Exists(Path.Combine(_folder, old + ".pdf")));
    }

    [Fact]
    public void RemoveStale_DeletesOldLeftovers_ButNotAWriteInProgress()
    {
        var store = Store();
        Directory.CreateDirectory(_folder);
        var fileTime = DateTime.UtcNow;
        _now = fileTime.AddDays(15);
        string Leftover(string name)
        {
            var path = Path.Combine(_folder, name);
            File.WriteAllBytes(path, [1]);
            File.SetLastWriteTimeUtc(path, fileTime);
            return path;
        }
        var corrupt = Leftover(RecoveryStore.NewId() + ".json");
        var orphanPdf = Leftover(RecoveryStore.NewId() + ".pdf");
        var temp = Leftover(RecoveryStore.NewId() + ".pdf.0123.tmp");
        var freshTemp = Path.Combine(_folder, RecoveryStore.NewId() + ".pdf.4567.tmp");
        File.WriteAllBytes(freshTemp, [1]);
        File.SetLastWriteTimeUtc(freshTemp, _now.AddMinutes(-1));
        var freshPdf = Path.Combine(_folder, RecoveryStore.NewId() + ".pdf"); // metadata not written yet
        File.WriteAllBytes(freshPdf, [1]);
        File.SetLastWriteTimeUtc(freshPdf, _now.AddSeconds(-1));

        Assert.Equal(3, store.RemoveStale());

        Assert.False(File.Exists(corrupt));
        Assert.False(File.Exists(orphanPdf));
        Assert.False(File.Exists(temp));
        Assert.True(File.Exists(freshTemp));
        Assert.True(File.Exists(freshPdf));
    }

    [Fact]
    public void IsOwnerRunning_FollowsTheWritingProcess()
    {
        var store = Store();
        var start = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        store.Write(RecoveryStore.NewId(), [1], Info(pid: 10, start: start));
        var entry = Assert.Single(store.List());

        Assert.False(store.IsOwnerRunning(entry)); // crashed: offer it

        _running[10] = start.AddMilliseconds(300);
        Assert.True(store.IsOwnerRunning(entry)); // still running (hung, or a restart racing it): don't

        _running[10] = start.AddHours(1);
        Assert.False(store.IsOwnerRunning(entry)); // the id now belongs to another process

        _running[10] = null;
        Assert.True(store.IsOwnerRunning(entry)); // running, start time not readable: assume it is the writer
    }

    // ── The original file of a recovered document ───────────────────────────

    private string Original(byte[] bytes, DateTime writtenUtc)
    {
        var path = Path.Combine(_folder, "original", "doc.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, writtenUtc);
        return path;
    }

    [Fact]
    public void OriginalStamp_RoundTripsExactly_AndOlderEntriesHaveNone()
    {
        var store = Store();
        var stamp = new FileStamp(new DateTime(2026, 11, 30, 8, 15, 42, DateTimeKind.Utc).AddTicks(1234567), 98765);
        var id = RecoveryStore.NewId();
        store.Write(id, [1], Info() with { OriginalStamp = stamp });
        var old = RecoveryStore.NewId(); // written before copies carried a stamp
        File.WriteAllText(Path.Combine(_folder, old + ".json"),
            """{ "OriginalPath": "C:\\docs\\a.pdf", "Title": "a.pdf", "SavedAtUtc": "2026-12-01T10:00:00Z" }""");
        File.WriteAllBytes(Path.Combine(_folder, old + ".pdf"), [1]);
        var half = RecoveryStore.NewId();
        File.WriteAllText(Path.Combine(_folder, half + ".json"),
            """{ "OriginalPath": "C:\\docs\\a.pdf", "Title": "a.pdf", "SavedAtUtc": "2026-12-01T10:00:00Z", "OriginalLength": 5 }""");
        File.WriteAllBytes(Path.Combine(_folder, half + ".pdf"), [1]);

        var entries = store.List().ToDictionary(e => e.Id);

        Assert.Equal(stamp, entries[id].Info.OriginalStamp);
        Assert.Null(entries[old].Info.OriginalStamp);
        Assert.Null(entries[half].Info.OriginalStamp);
    }

    /// <summary>The flag (a copy that may hold content of pages left out): written and read back; an entry written
    /// before copies carried it reads as not holding any, and the rest of it still reads.</summary>
    [Fact]
    public void MayHoldLeftOutContent_RoundTrips_AndOlderEntriesHaveItFalse()
    {
        var store = Store();
        var holding = RecoveryStore.NewId();
        store.Write(holding, [1], Info() with { MayHoldLeftOutContent = true });
        var clean = RecoveryStore.NewId();
        store.Write(clean, [1], Info());
        var old = RecoveryStore.NewId(); // written before copies carried the flag
        File.WriteAllText(Path.Combine(_folder, old + ".json"),
            """{ "OriginalPath": "C:\\docs\\a.pdf", "Title": "a.pdf", "SavedAtUtc": "2026-12-01T10:00:00Z", "Zone": 3 }""");
        File.WriteAllBytes(Path.Combine(_folder, old + ".pdf"), [1]);

        var entries = store.List().ToDictionary(e => e.Id);

        Assert.True(entries[holding].Info.MayHoldLeftOutContent);
        Assert.False(entries[clean].Info.MayHoldLeftOutContent);
        Assert.False(entries[old].Info.MayHoldLeftOutContent);
        Assert.Equal(3, entries[old].Info.Zone);
        Assert.Equal("a.pdf", entries[old].Info.Title);
    }

    [Fact]
    public void Zone_RoundTrips_AndOlderEntriesHaveNone()
    {
        var store = Store();
        var internet = RecoveryStore.NewId();
        store.Write(internet, [1], Info() with { Zone = 3 });
        var local = RecoveryStore.NewId();
        store.Write(local, [1], Info() with { Zone = 0 });
        var none = RecoveryStore.NewId();
        store.Write(none, [1], Info());
        var old = RecoveryStore.NewId(); // written before copies carried a zone
        File.WriteAllText(Path.Combine(_folder, old + ".json"),
            """{ "OriginalPath": "C:\\docs\\a.pdf", "Title": "a.pdf", "SavedAtUtc": "2026-12-01T10:00:00Z", "OriginalWriteUtc": "2026-11-30T08:00:00Z", "OriginalLength": 5 }""");
        File.WriteAllBytes(Path.Combine(_folder, old + ".pdf"), [1]);
        var odd = RecoveryStore.NewId(); // numbers no standard zone has: never read as a weaker one
        File.WriteAllText(Path.Combine(_folder, odd + ".json"),
            """{ "Title": "a.pdf", "SavedAtUtc": "2026-12-01T10:00:00Z", "Zone": -1 }""");
        File.WriteAllBytes(Path.Combine(_folder, odd + ".pdf"), [1]);
        var high = RecoveryStore.NewId();
        File.WriteAllText(Path.Combine(_folder, high + ".json"),
            """{ "Title": "a.pdf", "SavedAtUtc": "2026-12-01T10:00:00Z", "Zone": 9 }""");
        File.WriteAllBytes(Path.Combine(_folder, high + ".pdf"), [1]);

        var entries = store.List().ToDictionary(e => e.Id);

        Assert.Equal(3, entries[internet].Info.Zone);
        Assert.Equal(0, entries[local].Info.Zone); // "this computer" is a zone, not none
        Assert.Null(entries[none].Info.Zone);
        Assert.Null(entries[old].Info.Zone);
        Assert.NotNull(entries[old].Info.OriginalStamp); // the rest of an older entry still reads
        Assert.Equal(ZoneIdentifier.Internet, entries[odd].Info.Zone);
        Assert.Equal(ZoneIdentifier.Restricted, entries[high].Info.Zone);
    }

    [Fact]
    public void FileStamp_Read_DescribesTheBytesRead_AndSurvivesAMoveIntoPlace()
    {
        var path = Original([1, 2, 3], new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc));

        var (bytes, stamp) = FileStamp.Read(path);

        Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
        Assert.Equal(new FileStamp(new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc), 3), stamp);
        Assert.Equal(stamp, FileStamp.TryOf(path));
        Assert.Null(FileStamp.TryOf(path + ".missing"));

        // Save writes beside the file and moves it into place: the stamp taken before the move is the file's after it.
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, [4, 5, 6, 7]);
        var written = FileStamp.TryOf(temp);
        File.Move(temp, path, overwrite: true);
        Assert.NotNull(written);
        Assert.Equal(written, FileStamp.TryOf(path));
    }

    [Fact]
    public void CheckOriginal_Unchanged_OnlyWhenTheStampStillMatches()
    {
        var opened = new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);
        var path = Original([1, 2, 3], opened);
        var baseline = FileStamp.Read(path).Stamp;

        var check = RecoveryStore.CheckOriginal(path, baseline);
        Assert.Equal(OriginalState.Unchanged, check.State);
        Assert.Equal(new byte[] { 1, 2, 3 }, check.Bytes);

        File.SetLastWriteTimeUtc(path, opened.AddSeconds(2)); // touched, same length
        Assert.Equal(OriginalState.Changed, RecoveryStore.CheckOriginal(path, baseline).State);
        File.SetLastWriteTimeUtc(path, opened.AddSeconds(-2)); // an older time is not "unchanged" either
        Assert.Equal(OriginalState.Changed, RecoveryStore.CheckOriginal(path, baseline).State);

        File.WriteAllBytes(path, [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(path, opened); // same time, other length
        Assert.Equal(OriginalState.Changed, RecoveryStore.CheckOriginal(path, baseline).State);
    }

    [Fact]
    public void CheckOriginal_WithoutAStamp_IsUnknown_NeverUnchanged()
    {
        var path = Original([1, 2, 3], new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc));

        var check = RecoveryStore.CheckOriginal(path, null);

        Assert.Equal(OriginalState.Unknown, check.State);
        Assert.Equal(new byte[] { 1, 2, 3 }, check.Bytes); // still read: its signatures are checked
    }

    [Fact]
    public void CheckOriginal_MissingOrUnreadable()
    {
        var path = Original([1], new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc));
        var baseline = FileStamp.Read(path).Stamp;

        Assert.Equal(OriginalState.Missing, RecoveryStore.CheckOriginal(path + ".gone", baseline).State);
        Assert.Equal(OriginalState.Missing, RecoveryStore.CheckOriginal(Path.Combine(_folder, "no-dir", "x.pdf"), baseline).State);

        Assert.SkipUnless(OperatingSystem.IsWindows(), "Needs Windows file-sharing semantics");
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) // held by another writer
        {
            var check = RecoveryStore.CheckOriginal(path, baseline);
            Assert.Equal(OriginalState.Unreadable, check.State);
            Assert.Null(check.Bytes);
            Assert.IsType<IOException>(check.Error, exactMatch: false);
        }
    }

    [Fact]
    public void CheckOriginal_AfterTwoCrashes_StillSeesTheOutsideEdit()
    {
        // The tab opens doc.pdf (baseline), edits, a copy is written, the app crashes.
        var opened = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var path = Original([1, 2, 3], opened);
        var baseline = FileStamp.Read(path).Stamp;
        var store = Store();
        var id = RecoveryStore.NewId();
        store.Write(id, [9], Info(path) with { OriginalStamp = baseline });

        // Someone else edits doc.pdf; the copy is restored and finds it changed.
        File.WriteAllBytes(path, [7, 7, 7]);
        var outsideEdit = _now.AddMinutes(1);
        File.SetLastWriteTimeUtc(path, outsideEdit);
        var first = Assert.Single(store.List());
        Assert.Equal(OriginalState.Changed, RecoveryStore.CheckOriginal(path, first.Info.OriginalStamp).State);

        // More edits, another copy (written after the outside edit, carrying the same stamp), a second crash.
        _now = _now.AddMinutes(5);
        store.Write(id, [9, 9], first.Info);
        var second = Assert.Single(store.List());
        Assert.True(second.SavedAtUtc > outsideEdit); // a "newer than the copy" check would call it unchanged

        Assert.Equal(OriginalState.Changed, RecoveryStore.CheckOriginal(path, second.Info.OriginalStamp).State);
    }

    [Fact]
    public void IsOwnerRunning_WithTheRealProcessTable_SeesThisProcess()
    {
        var store = new RecoveryStore(_folder);
        var self = new RecoveryEntry(RecoveryStore.NewId(),
            new RecoveryInfo(null, "x", Environment.ProcessId, RecoveryStore.CurrentProcessStartUtc(), null), _now);
        Assert.True(store.IsOwnerRunning(self));
        Assert.False(store.IsOwnerRunning(self with { Info = self.Info with { ProcessStartUtc = DateTime.UtcNow.AddDays(-30) } }));
    }
}
