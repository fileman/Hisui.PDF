using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.Core.IO;

/// <summary>What a recovery copy describes: the file it came from (null for a new or merged document), the name shown
/// for it, the process that wrote it (an entry is offered only once that process is gone), and
/// <paramref name="OriginalStamp"/>: the original file as the tab found it when it last read or wrote it (null:
/// unknown). The stamp is carried unchanged through every later copy, so a file written by anyone else since then
/// never matches it, however recent the copy. <paramref name="Zone"/>: the Mark of the Web of the content (the most
/// restrictive zone of the files it came from; see <see cref="ZoneIdentifier"/>), so a restored document is marked from
/// the start; null: none known (also every copy written before copies carried it). <paramref name="MayHoldLeftOutContent"/>:
/// the copy was built with a page kept whole that may carry content of pages left out of it (see
/// <see cref="Model.LeftOutContentReport"/>), so a restored document says so again on every output.</summary>
public sealed record RecoveryInfo(string? OriginalPath, string Title, int ProcessId, DateTime? ProcessStartUtc, string? AppVersion,
    FileStamp? OriginalStamp = null, int? Zone = null, bool MayHoldLeftOutContent = false);

/// <summary>A recovery copy on disk: <see cref="Info"/> plus when it was written (UTC).</summary>
public sealed record RecoveryEntry(string Id, RecoveryInfo Info, DateTime SavedAtUtc);

/// <summary>A file as it was on disk at one moment: last write time (UTC) and length. The same path showing an equal
/// stamp later means nobody wrote it in between (as far as its file system records).</summary>
public readonly record struct FileStamp(DateTime LastWriteUtc, long Length)
{
    /// <summary>The file's bytes and its stamp, both from one handle that keeps writers out while it is open: the stamp
    /// describes exactly these bytes. Throws as <see cref="File.ReadAllBytes"/> does.</summary>
    public static (byte[] Bytes, FileStamp Stamp) Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan);
        var stamp = new FileStamp(File.GetLastWriteTimeUtc(stream.SafeFileHandle), stream.Length);
        if (stamp.Length > Array.MaxLength) throw new IOException($"{path} is too large to read");
        var bytes = new byte[stamp.Length];
        stream.ReadExactly(bytes);
        return (bytes, stamp);
    }

    /// <summary>The stamp of <paramref name="path"/>; null when it is not there or can't be read.</summary>
    public static FileStamp? TryOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileStamp(info.LastWriteTimeUtc, info.Length) : null;
        }
        catch (Exception) { return null; }
    }
}

/// <summary>How the original file of a recovered document compares with the stamp its copy carries.</summary>
public enum OriginalState
{
    /// <summary>Same stamp: nobody wrote it since the tab last read or wrote it. Save may write back to it.</summary>
    Unchanged,
    /// <summary>The copy carries no stamp (an older copy, or the tab never had the file's stamp): can't tell.</summary>
    Unknown,
    /// <summary>Written since (another time or length).</summary>
    Changed,
    Missing,
    Unreadable,
}

/// <summary>Result of <see cref="RecoveryStore.CheckOriginal"/>: the state, the file's bytes when it could be read, and
/// the failure when it could not.</summary>
public sealed record OriginalCheck(OriginalState State, byte[]? Bytes, Exception? Error);

/// <summary>
/// Crash-recovery copies of documents with unsaved changes: <c>&lt;id&gt;.pdf</c> plus <c>&lt;id&gt;.json</c>
/// (<see cref="RecoveryInfo"/> and the time written) in one folder. Each file is written beside its target, flushed to
/// disk and moved into place, so a crash or power loss mid-write leaves the previous copy, never a truncated one; the
/// JSON is written last and is what makes an entry exist. Never throws: a failure is logged and reported as
/// false / null / skipped, so a broken folder or entry can't break saving, closing or starting the app.
/// </summary>
public sealed class RecoveryStore
{
    /// <summary>Entries (and leftovers) older than this are deleted by <see cref="RemoveStale"/>.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(14);

    /// <summary>A temporary file left by a write that never finished is useless once this old.</summary>
    private static readonly TimeSpan TempStaleAfter = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly Func<DateTime> _utcNow;
    private readonly Func<int, (bool Running, DateTime? StartUtc)> _process;
    private readonly ILogger? _log;

    public RecoveryStore(string folder, ILogger? log = null) : this(folder, () => DateTime.UtcNow, LookUpProcess, log) { }

    /// <param name="folder">Where the entries live (created on the first write).</param>
    /// <param name="utcNow">Clock for the time written and for staleness.</param>
    /// <param name="process">Whether a process id is running, and since when (null: unknown).</param>
    /// <param name="log">Where failures go.</param>
    internal RecoveryStore(string folder, Func<DateTime> utcNow, Func<int, (bool Running, DateTime? StartUtc)> process, ILogger? log)
    {
        Folder = folder;
        _utcNow = utcNow;
        _process = process;
        _log = log;
    }

    public string Folder { get; }

    /// <summary>A fresh entry id (32 hex digits: safe as a file name).</summary>
    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>Writes (or replaces) entry <paramref name="id"/>. False when it could not be written.</summary>
    public bool Write(string id, byte[] pdf, RecoveryInfo info)
    {
        if (!IsValidId(id)) return false;
        try
        {
            Directory.CreateDirectory(Folder);
            var meta = new Meta
            {
                OriginalPath = info.OriginalPath,
                Title = info.Title,
                SavedAtUtc = _utcNow(),
                ProcessId = info.ProcessId,
                ProcessStartUtc = info.ProcessStartUtc,
                AppVersion = info.AppVersion,
                OriginalWriteUtc = info.OriginalStamp?.LastWriteUtc,
                OriginalLength = info.OriginalStamp?.Length,
                Zone = info.Zone is { } zone ? ZoneIdentifier.Normalize(zone) : null,
                MayHoldLeftOutContent = info.MayHoldLeftOutContent,
            };
            WriteAtomic(PdfPath(id), pdf);
            WriteAtomic(JsonPath(id), JsonSerializer.SerializeToUtf8Bytes(meta, Json));
            return true;
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Writing recovery copy {Id} failed", id);
            return false;
        }
    }

    /// <summary>Every readable entry, newest first. Entries with unreadable metadata or no PDF are skipped.</summary>
    public IReadOnlyList<RecoveryEntry> List()
    {
        var entries = new List<RecoveryEntry>();
        foreach (var json in Files("*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(json);
            if (!IsValidId(id) || !File.Exists(PdfPath(id))) continue;
            if (ReadMeta(json) is { } meta) entries.Add(ToEntry(id, meta));
        }
        return entries.OrderByDescending(e => e.SavedAtUtc).ToList();
    }

    /// <summary>The PDF of entry <paramref name="id"/>; null when it is missing or unreadable.</summary>
    public byte[]? ReadPdf(string id)
    {
        if (!IsValidId(id)) return null;
        try { return File.ReadAllBytes(PdfPath(id)); }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Reading recovery copy {Id} failed", id);
            return null;
        }
    }

    /// <summary>Deletes entry <paramref name="id"/> (metadata first, so a half-deleted entry is not listed). True when
    /// nothing of it is left.</summary>
    public bool Delete(string id)
    {
        if (!IsValidId(id)) return false;
        return TryDelete(JsonPath(id)) & TryDelete(PdfPath(id));
    }

    /// <summary>
    /// Deletes entries written more than <see cref="StaleAfter"/> ago, metadata that can't be read or has no PDF and
    /// PDFs without metadata once their file is that old (a write in progress is younger), and temporary files of
    /// writes that never finished. Returns the number of files deleted.
    /// </summary>
    public int RemoveStale()
    {
        var now = _utcNow();
        var deleted = 0;
        foreach (var json in Files("*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(json);
            var meta = IsValidId(id) ? ReadMeta(json) : null;
            var stale = meta is not null && File.Exists(PdfPath(id))
                ? now - meta.SavedAtUtc > StaleAfter
                : now - WriteTimeUtc(json) > StaleAfter;
            if (!stale) continue;
            if (TryDelete(json)) deleted++;
            if (IsValidId(id) && File.Exists(PdfPath(id)) && TryDelete(PdfPath(id))) deleted++;
        }
        foreach (var pdf in Files("*.pdf"))
            if (!File.Exists(Path.ChangeExtension(pdf, ".json")) && now - WriteTimeUtc(pdf) > StaleAfter && TryDelete(pdf))
                deleted++;
        foreach (var temp in Files("*.tmp"))
            if (now - WriteTimeUtc(temp) > TempStaleAfter && TryDelete(temp))
                deleted++;
        return deleted;
    }

    /// <summary>True when the process that wrote <paramref name="entry"/> is still running (its id is in use by a
    /// process started at the same time; with no start time to compare, any process with that id counts).</summary>
    public bool IsOwnerRunning(RecoveryEntry entry)
    {
        var (running, start) = _process(entry.Info.ProcessId);
        if (!running) return false;
        if (start is not { } actual || entry.Info.ProcessStartUtc is not { } recorded) return true;
        return (actual - recorded).Duration() < TimeSpan.FromSeconds(2); // else the id was reused by another process
    }

    /// <summary>
    /// Reads the original file of a recovered document (blocking: call it off the UI thread) and compares it with
    /// <paramref name="baseline"/>, the stamp the copy carries. Only <see cref="OriginalState.Unchanged"/> lets Save write
    /// back to it; no stamp is <see cref="OriginalState.Unknown"/>, never "unchanged". Never throws.
    /// </summary>
    public static OriginalCheck CheckOriginal(string path, FileStamp? baseline)
    {
        try
        {
            var (bytes, stamp) = FileStamp.Read(path);
            var state = baseline is not { } known ? OriginalState.Unknown
                : stamp == known ? OriginalState.Unchanged
                : OriginalState.Changed;
            return new OriginalCheck(state, bytes, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new OriginalCheck(OriginalState.Missing, null, ex);
        }
        catch (Exception ex)
        {
            return new OriginalCheck(OriginalState.Unreadable, null, ex);
        }
    }

    /// <summary>Start time (UTC) of this process, to tell it from a later process that reuses its id.</summary>
    public static DateTime? CurrentProcessStartUtc()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            return self.StartTime.ToUniversalTime();
        }
        catch (Exception) { return null; }
    }

    private static (bool Running, DateTime? StartUtc) LookUpProcess(int id)
    {
        Process process;
        try { process = Process.GetProcessById(id); }
        catch (Exception) { return (false, null); } // not running
        using (process)
        {
            try
            {
                if (process.HasExited) return (false, null);
                return (true, process.StartTime.ToUniversalTime());
            }
            catch (Exception) { return (true, null); } // running, but not ours to inspect (e.g. elevated)
        }
    }

    // ── Files ───────────────────────────────────────────────────────────────

    private string PdfPath(string id) => Path.Combine(Folder, id + ".pdf");
    private string JsonPath(string id) => Path.Combine(Folder, id + ".json");

    internal static bool IsValidId(string? id) =>
        id is { Length: 32 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Writes beside <paramref name="path"/>, flushes to disk, then moves into place: the target is either the
    /// old file or the complete new one, also after a power loss.</summary>
    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception) { } // left for RemoveStale
        }
    }

    private string[] Files(string pattern)
    {
        try { return Directory.Exists(Folder) ? Directory.GetFiles(Folder, pattern) : []; }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Listing recovery copies failed");
            return [];
        }
    }

    private Meta? ReadMeta(string path)
    {
        try
        {
            var meta = JsonSerializer.Deserialize<Meta>(File.ReadAllBytes(path), Json);
            if (meta is null || string.IsNullOrWhiteSpace(meta.Title) || meta.SavedAtUtc == default) return null;
            return meta;
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Skipping unreadable recovery entry {Path}", path);
            return null;
        }
    }

    private static RecoveryEntry ToEntry(string id, Meta meta) => new(id,
        new RecoveryInfo(meta.OriginalPath, meta.Title!, meta.ProcessId, meta.ProcessStartUtc, meta.AppVersion,
            // Both halves or none (an older copy has neither): half a stamp is no stamp.
            meta is { OriginalWriteUtc: { } written, OriginalLength: { } length }
                ? new FileStamp(DateTime.SpecifyKind(written, DateTimeKind.Utc), length) : null,
            meta.Zone is { } zone ? ZoneIdentifier.Normalize(zone) : null, meta.MayHoldLeftOutContent),
        DateTime.SpecifyKind(meta.SavedAtUtc, DateTimeKind.Utc));

    private static DateTime WriteTimeUtc(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch (Exception) { return DateTime.MaxValue; } // can't tell its age: never stale
    }

    private bool TryDelete(string path)
    {
        try
        {
            File.Delete(path); // no error when it is already gone
            return true;
        }
        catch (DirectoryNotFoundException) { return true; } // nor when its folder is
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Deleting recovery file {Path} failed", path);
            return false;
        }
    }

    private sealed class Meta
    {
        public string? OriginalPath { get; set; }
        public string? Title { get; set; }
        public DateTime SavedAtUtc { get; set; }
        public int ProcessId { get; set; }
        public DateTime? ProcessStartUtc { get; set; }
        public string? AppVersion { get; set; }
        public DateTime? OriginalWriteUtc { get; set; }
        public long? OriginalLength { get; set; }
        public int? Zone { get; set; }
        public bool MayHoldLeftOutContent { get; set; }
    }
}
