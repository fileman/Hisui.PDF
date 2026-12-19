using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App.Services;

internal sealed class SettingsService(ILogger<SettingsService> log) : ISettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly ILogger _log = log;
    private readonly object _gate = new();
    private string? _pending;  // newest snapshot not yet written
    private bool _writing;     // a background writer is running
    private Task _writer = Task.CompletedTask;

    public AppSettings Settings { get; } = Load();

    public void AddRecentFile(string path)
    {
        Settings.RecentFiles.Remove(path);
        if (!Settings.PinnedFiles.Contains(path)) Settings.RecentFiles.Insert(0, path);
        Settings.RecentOpened[path] = DateTime.Now;
        TrimRecentFiles();
        Save();
    }

    public void RemoveRecentFile(string path)
    {
        Settings.RecentFiles.Remove(path);
        Settings.PinnedFiles.Remove(path);
        Settings.RecentOpened.Remove(path);
        Settings.RecentPositions.Remove(path);
        Save();
    }

    public void SetPinned(string path, bool pinned)
    {
        Settings.RecentFiles.Remove(path);
        Settings.PinnedFiles.Remove(path);
        if (pinned) Settings.PinnedFiles.Add(path);
        else Settings.RecentFiles.Insert(0, path);
        TrimRecentFiles();
        Save();
    }

    public void ClearRecentFiles()
    {
        Settings.RecentFiles.Clear();
        TrimRecentFiles();
        Save();
    }

    private void TrimRecentFiles()
    {
        while (Settings.RecentFiles.Count > Math.Max(1, Settings.MaxRecentFiles))
            Settings.RecentFiles.RemoveAt(Settings.RecentFiles.Count - 1);
        foreach (var gone in Settings.RecentOpened.Keys.Where(p => !Settings.RecentFiles.Contains(p) && !Settings.PinnedFiles.Contains(p)).ToList())
            Settings.RecentOpened.Remove(gone);
        foreach (var gone in Settings.RecentPositions.Keys.Where(p => !Settings.RecentFiles.Contains(p) && !Settings.PinnedFiles.Contains(p)).ToList())
            Settings.RecentPositions.Remove(gone);
    }

    /// <summary>
    /// Snapshots the settings on the caller's thread and writes them on a background thread. Writes are coalesced and
    /// ordered: one writer at a time, always writing the newest snapshot, so the last Save wins. A failed write is
    /// logged, never thrown. <see cref="Flush"/> waits for the pending write (call it on exit).
    /// </summary>
    public void Save()
    {
        string json;
        try
        {
            json = JsonSerializer.Serialize(Settings, JsonOptions);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not serialise the settings");
            return;
        }

        lock (_gate)
        {
            _pending = json;
            if (_writing) return; // the running writer picks the newest snapshot up before it stops
            _writing = true;
            _writer = Task.Run(WritePending);
        }
    }

    /// <summary>Waits (bounded) until every snapshot taken by <see cref="Save"/> so far is on disk.</summary>
    public void Flush(TimeSpan? timeout = null)
    {
        Task writer;
        lock (_gate) writer = _writer;
        try
        {
            if (!writer.Wait(timeout ?? TimeSpan.FromSeconds(5)))
                _log.LogWarning("Settings write still running at exit; the last change may be lost");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Settings writer failed");
        }
    }

    private void WritePending()
    {
        while (true)
        {
            string json;
            lock (_gate)
            {
                if (_pending is null)
                {
                    _writing = false;
                    return;
                }
                json = _pending;
                _pending = null;
            }
            Write(json);
        }
    }

    // Temp file + move: a crash or a full disk mid-write leaves the previous settings intact instead of a truncated file.
    private void Write(string json)
    {
        var temp = AppDataPaths.SettingsFile + ".tmp";
        try
        {
            Directory.CreateDirectory(AppDataPaths.BaseDir);
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, AppDataPaths.SettingsFile, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not save the settings to {Path}", AppDataPaths.SettingsFile);
        }
    }

    private static AppSettings Load()
    {
        try
        {
            if (!File.Exists(AppDataPaths.SettingsFile)) return new AppSettings();
            return JsonSerializer.Deserialize<AppSettings>(
                File.ReadAllText(AppDataPaths.SettingsFile)) ?? new AppSettings();
        }
        catch { return new AppSettings(); }
    }
}
