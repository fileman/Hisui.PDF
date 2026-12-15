using System.IO;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Hisui.Pdf.Core.IO;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>A row of the recent-files list: name, folder, when it was last opened, size and a first-page thumbnail.
/// Nothing here touches the disk: existence, size and write time arrive from <see cref="ProbeAsync"/>.</summary>
public sealed partial class RecentFileEntry(string fullPath, bool isPinned = false, DateTime? opened = null, string openedText = "", string missingText = "")
    : ObservableObject
{
    private long? _length;

    public string FullPath { get; } = fullPath;
    public bool IsPinned { get; } = isPinned;
    public DateTime? Opened { get; } = opened;
    /// <summary>"Today, 17:46", "Yesterday, 22:54" or the date; empty when unknown.</summary>
    public string OpenedText { get; } = openedText;
    public string DisplayName => Path.GetFileName(FullPath);
    public string Folder => Path.GetDirectoryName(FullPath) ?? "";

    /// <summary>False once a check found the file gone; true until checked, so a slow share is not shown as missing.</summary>
    [ObservableProperty] private bool _exists = true;

    /// <summary>Last write time found by the check (default until then).</summary>
    public DateTime LastWriteTime { get; private set; }

    /// <summary>Size in bytes found by the check; null until then or when the file is gone.</summary>
    public long? Length => _length;

    /// <summary>Size, <c>missingText</c> ("Not found") when the file is gone, empty until checked.</summary>
    public string SizeText => !Exists ? missingText : _length is { } bytes ? FormatSize(bytes) : "";

    /// <summary>First page, small; null until rendered (or when the file cannot be rendered): the view shows an icon.</summary>
    [ObservableProperty] private Bitmap? _thumbnail;

    /// <summary>Checks the file off the UI thread (or takes a recent result) and shows what it found; while an expired
    /// result is being re-checked, shows the old one. Call it on the UI thread: results are applied there.</summary>
    public async Task<RecentFileEntry> ProbeAsync()
    {
        var pending = FileProbe.Shared.StatusAsync(FullPath);
        if (!pending.IsCompleted && FileProbe.Shared.LastKnown(FullPath) is { } last) Show(last);
        Show(await pending);
        return this;
    }

    private void Show(FileProbe.FileStatus status)
    {
        LastWriteTime = status.LastWriteTime;
        _length = status.Exists ? status.Length : null;
        Exists = status.Exists;
        OnPropertyChanged(nameof(LastWriteTime));
        OnPropertyChanged(nameof(SizeText));
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{Math.Max(1, bytes / 1024)} KB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MB",
    };
}
