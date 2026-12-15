namespace Hisui.Pdf.Core.IO;

/// <summary>
/// Whether a file sits on a local fixed disk, so reading it in full for something optional (a recent file's thumbnail)
/// costs no network I/O and no wait on a slow device. UNC paths are never local, without asking the system. Otherwise
/// the drive (Windows: "C:\") or the mount holding the folder (macOS, Linux) is asked once, on its own thread and with a
/// time limit (a mapped drive or an NFS mount whose server is gone can block the query), and the answer is kept for the
/// process (<see cref="Shared"/>). Anything unclear is not local: a relative path, a drive that does not answer in time,
/// a failing query.
/// </summary>
public sealed class PathLocality
{
    /// <summary>The instance the app uses: one answer per drive or folder for every tab and window.</summary>
    public static PathLocality Shared { get; } = new(OperatingSystem.IsWindows(), ReadDriveType, TimeSpan.FromSeconds(2));

    private readonly bool _windows;
    private readonly Func<string, DriveType> _driveType;
    private readonly TimeSpan _timeout;
    // ponytail: never trimmed; one entry per drive (Windows) or folder (elsewhere) of the recent list.
    private readonly Dictionary<string, Task<bool>> _known;

    /// <param name="windows">Windows path rules (drive letters, UNC) rather than Unix ones.</param>
    /// <param name="driveType">The query (blocking), given a <see cref="Key"/>; <see cref="Shared"/> asks the system.</param>
    /// <param name="timeout">How long a query may take before the drive counts as not local.</param>
    internal PathLocality(bool windows, Func<string, DriveType> driveType, TimeSpan timeout)
    {
        _windows = windows;
        _driveType = driveType;
        _timeout = timeout;
        _known = new(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    /// <summary>True when <paramref name="path"/> is on a fixed or RAM disk. Returns at once; never throws.</summary>
    public Task<bool> IsLocalAsync(string path)
    {
        if (Key(path, _windows) is not { } key) return Task.FromResult(false);
        lock (_known)
        {
            if (!_known.TryGetValue(key, out var known)) _known[key] = known = QueryAsync(key);
            return known;
        }
    }

    private async Task<bool> QueryAsync(string key)
    {
        // A dedicated thread, not the pool: a query stuck on a dead server must not starve other work.
        var query = new Task<DriveType>(() =>
        {
            try { return _driveType(key); }
            catch (Exception) { return DriveType.Unknown; }
        }, TaskCreationOptions.LongRunning);
        query.Start(TaskScheduler.Default);
        try
        {
            return await query.WaitAsync(_timeout).ConfigureAwait(false) is DriveType.Fixed or DriveType.Ram;
        }
        catch (TimeoutException) { return false; }
    }

    /// <summary>What a path's answer is kept under, or null when it is not local whatever the system says. Windows: the
    /// drive root ("C:\"), null for UNC (\\server\share, //server/share, \\?\UNC\…), device and relative paths. Elsewhere:
    /// the folder, null for a relative path.</summary>
    internal static string? Key(string path, bool windows)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (windows)
        {
            var p = path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path[4..] : path;
            return p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] is '\\' or '/'
                ? char.ToUpperInvariant(p[0]) + @":\"
                : null;
        }
        if (path[0] != '/') return null;
        var slash = path.LastIndexOf('/');
        return slash == 0 ? "/" : path[..slash];
    }

    private static DriveType ReadDriveType(string key)
    {
        if (OperatingSystem.IsWindows()) return new DriveInfo(key).DriveType;
        var drives = DriveInfo.GetDrives();
        if (MountOf(key, drives.Select(d => d.Name)) is not { } mount) return DriveType.Unknown;
        if (IsRemovableMount(mount)) return DriveType.Removable;
        return drives.First(d => d.Name == mount).DriveType;
    }

    /// <summary>The mount point holding <paramref name="folder"/>: the longest of <paramref name="mounts"/> it is in.</summary>
    internal static string? MountOf(string folder, IEnumerable<string> mounts) =>
        mounts.Where(m => IsUnder(folder, m)).MaxBy(m => m.TrimEnd('/').Length);

    private static bool IsUnder(string folder, string mount)
    {
        var root = mount.TrimEnd('/');
        return root.Length == 0 || folder == root || folder.StartsWith(root + "/", StringComparison.Ordinal);
    }

    /// <summary>Where desktops mount USB sticks and other removable media (Linux udisks, macOS); the file system type alone
    /// reads as a fixed disk there.</summary>
    internal static bool IsRemovableMount(string mount) =>
        mount.StartsWith("/media/", StringComparison.Ordinal) || mount.StartsWith("/run/media/", StringComparison.Ordinal) ||
        mount.StartsWith("/Volumes/", StringComparison.Ordinal);
}
