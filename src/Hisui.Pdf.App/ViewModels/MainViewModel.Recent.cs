using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.App.Imaging;
using Hisui.Pdf.Core.IO;

namespace Hisui.Pdf.App.ViewModels;

public partial class MainViewModel
{
    /// <summary>Thumbnails by path and last write time, shared by every tab and window.
    /// ponytail: unbounded, but holds at most the recent list (30 + pinned) of small bitmaps.</summary>
    private static readonly Dictionary<(string Path, DateTime Written), Bitmap?> ThumbnailCache = [];

    private CancellationTokenSource? _thumbnailsCts;

    /// <summary>Pinned files (in pin order) followed by the most recent ones.</summary>
    public ObservableCollection<RecentFileEntry> RecentFiles { get; } = [];

    public IReadOnlyList<RecentFileEntry> AllRecentFiles => RecentFiles;
    public bool HasRecentFiles => RecentFiles.Count > 0;
    public bool HasUnpinnedRecentFiles => RecentFiles.Any(r => !r.IsPinned);

    /// <summary>Re-reads the list from the settings, which every tab and window shares (called when a view shows it).</summary>
    public void RefreshRecentFiles()
    {
        var settings = _settings.Settings;
        RecentFiles.Clear();
        foreach (var (path, pinned) in settings.PinnedFiles.Select(p => (p, true))
                     .Concat(settings.RecentFiles.Where(p => !settings.PinnedFiles.Contains(p)).Select(p => (p, false))))
        {
            DateTime? opened = settings.RecentOpened.TryGetValue(path, out var at) ? at : null;
            RecentFiles.Add(new RecentFileEntry(path, pinned, opened, OpenedText(opened), _loc["Recent.Missing"]));
        }
        OnPropertyChanged(nameof(AllRecentFiles));
        OnPropertyChanged(nameof(HasRecentFiles));
        OnPropertyChanged(nameof(HasUnpinnedRecentFiles));
        Hisui.Pdf.App.Services.WindowsJumpList.Update(RecentFiles.Select(r => r.FullPath), _loc["Menu.Recent"]);
        _ = LoadRecentDetailsAsync([.. RecentFiles]);
    }

    private string OpenedText(DateTime? opened) => opened switch
    {
        null => "",
        { } t when t.Date == DateTime.Today => _loc.Format("Recent.Today", t.ToString("HH:mm")),
        { } t when t.Date == DateTime.Today.AddDays(-1) => _loc.Format("Recent.Yesterday", t.ToString("HH:mm")),
        { } t => t.ToString("d"),
    };

    /// <summary>Checks every listed file at once, off the UI thread, then renders the first page of each one found,
    /// one at a time and in the order the checks finish (a dead share holds up only its own rows); a newer refresh
    /// cancels it.</summary>
    private async Task LoadRecentDetailsAsync(IReadOnlyList<RecentFileEntry> entries)
    {
        _thumbnailsCts?.Cancel();
        var cts = _thumbnailsCts = new CancellationTokenSource();
        var probes = entries.Select(e => e.ProbeAsync()).ToList();
        try
        {
            await foreach (var probed in Task.WhenEach(probes).WithCancellation(cts.Token))
            {
                var entry = await probed;
                if (cts.IsCancellationRequested) return;
                if (!entry.Exists) continue;
                var key = (entry.FullPath, entry.LastWriteTime);
                if (!ThumbnailCache.TryGetValue(key, out var bitmap))
                {
                    try
                    {
                        // Opening the file is synchronous I/O even in ReadAllBytesAsync: keep it off the UI thread.
                        var bytes = await Task.Run(() => File.ReadAllBytesAsync(entry.FullPath, cts.Token), cts.Token);
                        var page = await _renderer.RenderPageAsync(bytes, 0, 24, cts.Token);
                        bitmap = await Dispatcher.UIThread.InvokeAsync(() => BitmapConversions.ToFrozenBitmap(page));
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception) { bitmap = null; } // encrypted, damaged or locked: the icon stays
                    ThumbnailCache[key] = bitmap;
                }
                entry.Thumbnail = bitmap;
            }
        }
        catch (OperationCanceledException) { } // a newer refresh took over while checks were still running
    }

    /// <summary>Pins a file to the top of the list (like a favourite), or unpins it back among the recent ones.</summary>
    [RelayCommand]
    private void TogglePinRecent(string path)
    {
        _settings.SetPinned(path, !_settings.Settings.PinnedFiles.Contains(path));
        RefreshRecentFiles();
    }

    [RelayCommand]
    private void RemoveRecent(string path)
    {
        _settings.RemoveRecentFile(path);
        RefreshRecentFiles();
    }

    /// <summary>Empties the recent list after confirmation; pinned files stay.</summary>
    [RelayCommand]
    private async Task ClearRecentAsync()
    {
        if (ChooseAsync is not null && await ChooseAsync(_loc["Recent.ClearConfirm"], [_loc["Dialog.Cancel"], _loc["Recent.Clear"]]) != 1) return;
        _settings.ClearRecentFiles();
        RefreshRecentFiles();
    }

    [RelayCommand]
    private async Task OpenRecentAsync(string path)
    {
        // Checked off the UI thread: a dead share takes the SMB timeout to answer, so say something meanwhile.
        var status = StatusMessage;
        StatusMessage = _loc["Status.Opening"];
        var found = await FileProbe.Shared.ExistsAsync(path);
        StatusMessage = status;
        if (!found)
        {
            // A pinned file stays (its drive may just be offline); a recent one that is gone leaves the list.
            if (!_settings.Settings.PinnedFiles.Contains(path)) _settings.RemoveRecentFile(path);
            RefreshRecentFiles();
            StatusMessage = _loc["Status.FileNotFound"];
            return;
        }
        if (!_windows.ActivateExisting(path)) await OpenPathAsync(path);
    }
}
