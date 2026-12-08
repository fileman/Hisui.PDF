namespace Hisui.Pdf.Core.IO;

/// <summary>Existence, size and write time of files, read off the calling thread: on an unreachable network share
/// (\\server\share\x.pdf) a single check blocks for the SMB timeout, ~14-21 s. Results are kept for a short while
/// (<see cref="Shared"/>: process-wide), so a tab switch or a new tab does not ask a dead share again.</summary>
public sealed class FileProbe
{
    public readonly record struct FileStatus(bool Exists, long Length, DateTime LastWriteTime);

    /// <summary>The instance the app uses: one cache for every tab and window.</summary>
    public static FileProbe Shared { get; } = new(ReadFile, () => Environment.TickCount64, TimeSpan.FromSeconds(30));

    private sealed class Probe(Task<FileStatus> status, FileStatus? previous)
    {
        public Task<FileStatus> Status { get; } = status;
        public long DoneAt = long.MaxValue; // clock reading when the check returned; MaxValue while running
        /// <summary>Result of the check this one replaced, shown while this one runs.</summary>
        public FileStatus? Previous { get; } = previous;
        public FileStatus? Last => Status.IsCompletedSuccessfully ? Status.Result : Previous;
    }

    private readonly Func<string, FileStatus> _read;
    private readonly Func<long> _clockMs;
    private readonly long _ttlMs;
    // ponytail: never trimmed; holds one small record per path probed (the recent list plus opened files).
    private readonly Dictionary<string, Probe> _probes =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <param name="read">The check itself (blocking); <see cref="Shared"/> uses the file system.</param>
    /// <param name="clockMs">Milliseconds from any fixed origin, to age results.</param>
    /// <param name="ttl">How long a finished result is reused.</param>
    internal FileProbe(Func<string, FileStatus> read, Func<long> clockMs, TimeSpan ttl)
    {
        _read = read;
        _clockMs = clockMs;
        _ttlMs = (long)ttl.TotalMilliseconds;
    }

    /// <summary>Status of <paramref name="path"/>: a recent result or a check already running is reused; with
    /// <paramref name="fresh"/> a finished result is not, and the new one replaces it.</summary>
    public Task<FileStatus> StatusAsync(string path, bool fresh = false)
    {
        lock (_probes)
        {
            _probes.TryGetValue(path, out var cached);
            if (cached is not null)
            {
                var done = Volatile.Read(ref cached.DoneAt);
                if (done == long.MaxValue || (!fresh && _clockMs() - done < _ttlMs)) return cached.Status;
            }
            Probe? probe = null;
            // A dedicated thread, not the pool: checks stuck on a dead share must not starve page rendering.
            var status = new Task<FileStatus>(() =>
            {
                var result = _read(path);
                Volatile.Write(ref probe!.DoneAt, _clockMs());
                return result;
            }, TaskCreationOptions.LongRunning);
            probe = new Probe(status, cached?.Last);
            _probes[path] = probe;
            status.Start(TaskScheduler.Default);
            return status;
        }
    }

    /// <summary>The last finished result for <paramref name="path"/>, however old (null when never checked or
    /// forgotten): something to show while a newer check is still running.</summary>
    public FileStatus? LastKnown(string path)
    {
        lock (_probes) return _probes.TryGetValue(path, out var cached) ? cached.Last : null;
    }

    /// <summary>Checks <paramref name="path"/> now (not from an earlier result), off the calling thread.</summary>
    public async Task<bool> ExistsAsync(string path) =>
        (await StatusAsync(path, fresh: true).ConfigureAwait(false)).Exists;

    /// <summary>Drops the stored result for <paramref name="path"/> (just opened or saved), so the next look re-reads it.</summary>
    public void Forget(string path)
    {
        lock (_probes) _probes.Remove(path);
    }

    internal static FileStatus ReadFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileStatus(true, info.Length, info.LastWriteTime) : default;
        }
        catch (Exception) { return default; } // malformed path, or gone between the checks: not found
    }
}
