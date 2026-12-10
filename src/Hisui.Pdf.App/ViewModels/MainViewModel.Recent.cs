using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.App.Imaging;
using Hisui.Pdf.Core.IO;
using Hisui.Pdf.Core.Services;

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

    /// <summary>Checks every listed file at once, off the UI thread, then gives each one found its first page, in the
    /// order the checks finish (a dead share holds up only its own rows): a thumbnail already made at once, a new one
    /// queued behind the others (<see cref="LoadRecentThumbnailAsync"/>). A tab showing a document only takes thumbnails
    /// already made: its list is not on screen. A newer refresh, or closing the tab, cancels it.</summary>
    private async Task LoadRecentDetailsAsync(IReadOnlyList<RecentFileEntry> entries)
    {
        _thumbnailsCts?.Cancel();
        var cts = _thumbnailsCts = new CancellationTokenSource();
        var probes = entries.Select(e => e.ProbeAsync()).ToList();
        var queue = Task.CompletedTask;
        try
        {
            await foreach (var probed in Task.WhenEach(probes).WithCancellation(cts.Token))
            {
                var entry = await probed;
                if (cts.IsCancellationRequested || _closed) return;
                if (!entry.Exists) continue;
                if (ThumbnailCache.TryGetValue((entry.FullPath, entry.LastWriteTime), out var bitmap)) entry.Thumbnail = bitmap;
                else if (!HasDocument) queue = ShowThumbnailAfterAsync(queue, entry, cts.Token);
            }
            await queue;
        }
        catch (OperationCanceledException) { } // a newer refresh took over, or the tab closed
    }

    private async Task ShowThumbnailAfterAsync(Task previous, RecentFileEntry entry, CancellationToken ct)
    {
        await previous;
        if (_closed || HasDocument) return;
        entry.Thumbnail = await LoadRecentThumbnailAsync(entry, ct);
    }

    /// <summary>Recent files larger than this keep the icon: a thumbnail is not worth reading them in full.</summary>
    private const long MaxRecentThumbnailSourceBytes = 64L * 1024 * 1024;

    private const int RecentThumbnailDpi = 24;

    // Completed once the first window has drawn its first frame (App): no recent thumbnail is made before it.
    private static readonly TaskCompletionSource FirstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // One recent thumbnail at a time in the whole process, however many tabs and windows show the list.
    private static readonly SemaphoreSlim RecentThumbnailTurn = new(1, 1);

    private IDisposable? _busyScope;

    /// <summary>The first frame is on screen (called once by App; later calls do nothing).</summary>
    public static void OnFirstFrameShown() => FirstFrame.TrySetResult();

    // Whatever this tab is busy with (an open above all) goes ahead of the start-screen thumbnails of every tab.
    partial void OnIsBusyChanged(bool value)
    {
        if (value) _busyScope ??= ForegroundWork.Shared.Enter();
        else
        {
            _busyScope?.Dispose();
            _busyScope = null;
        }
    }

    /// <summary>
    /// The first page of <paramref name="entry"/>, small, from <see cref="ThumbnailCache"/> or made and kept there; null
    /// (the icon stays) when the file is larger than <see cref="MaxRecentThumbnailSourceBytes"/>, is not on a local fixed
    /// disk (network share, mapped network drive, removable or optical drive: never read for this), or is encrypted,
    /// damaged or locked. Made one at a time in the process, after the first frame, at idle priority and only while no
    /// foreground work runs (<see cref="ForegroundWork"/>): foreground work starting meanwhile interrupts it, and it starts
    /// over once that is done. Throws only <see cref="OperationCanceledException"/>, when <paramref name="ct"/> is cancelled.
    /// </summary>
    private async Task<Bitmap?> LoadRecentThumbnailAsync(RecentFileEntry entry, CancellationToken ct)
    {
        var key = (entry.FullPath, entry.LastWriteTime);
        await RecentThumbnailTurn.WaitAsync(ct);
        try
        {
            // Another tab or window may have made it while this one waited for its turn.
            if (!ThumbnailCache.TryGetValue(key, out var bitmap)) ThumbnailCache[key] = bitmap = await MakeRecentThumbnailAsync(entry, ct);
            return bitmap;
        }
        finally
        {
            RecentThumbnailTurn.Release();
        }
    }

    private async Task<Bitmap?> MakeRecentThumbnailAsync(RecentFileEntry entry, CancellationToken ct)
    {
        if (entry.Length is not { } length || length > MaxRecentThumbnailSourceBytes) return null;
        if (!await PathLocality.Shared.IsLocalAsync(entry.FullPath).WaitAsync(ct)) return null;
        for (var attempt = 0; attempt < 3; attempt++) // interrupted three times: the icon stays
        {
            await FirstFrame.Task.WaitAsync(ct);
            var idle = await ForegroundWork.Shared.WhenIdleAsync(ct);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle, ct);
            using var run = CancellationTokenSource.CreateLinkedTokenSource(ct, idle);
            byte[]? bytes = null;
            try
            {
                run.Token.ThrowIfCancellationRequested(); // foreground work began while waiting for the idle UI
                // Opening the file is synchronous I/O even in an async read: keep it off the UI thread.
                bytes = await Task.Run(() => ReadRecentFileAsync(entry.FullPath, run.Token), run.Token);
                if (bytes is null) return null;
                var page = await _renderer.RenderPageAsync(bytes, 0, RecentThumbnailDpi, run.Token);
                return BitmapConversions.ToFrozenBitmap(page);
            }
            catch (OperationCanceledException) when (idle.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Interrupted by foreground work before PDFium started on it: the same file again once that is done.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null; // encrypted, damaged, locked or gone: the icon stays
            }
            finally
            {
                // The bytes go at once: not kept among the renderer's open documents (those are the user's) nor pinned
                // there. Off the UI thread: foreground work may hold the renderer's gate.
                if (bytes is { } read) _ = Task.Run(() => _renderer.Release(read));
            }
        }
        return null;
    }

    /// <summary>The whole file, or null when it grew past <see cref="MaxRecentThumbnailSourceBytes"/> since the check.</summary>
    private static async Task<byte[]?> ReadRecentFileAsync(string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length > MaxRecentThumbnailSourceBytes) return null;
        var bytes = new byte[file.Length];
        await file.ReadExactlyAsync(bytes, ct);
        return bytes;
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
        using var foreground = ForegroundWork.Shared.Enter(); // from the click on: start-screen thumbnails wait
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
        await OpenHereOrInNewTabAsync(path);
    }
}
