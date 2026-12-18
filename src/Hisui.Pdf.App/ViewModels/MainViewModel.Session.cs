using Hisui.Pdf.App.Services;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>
/// Reading position: where a file was left (page and zoom). Kept per recent file, so opening it again returns there,
/// and per open tab for the session the next start restores (MainWindow). Only the path, the page index and the zoom
/// are stored: never a password, and a file that needed one to open is left out of the session.
/// </summary>
public partial class MainViewModel
{
    private ReadingPosition? _openingPosition; // where the file being opened will be shown
    private bool _noPasswordPrompt;            // the open in progress leaves a password-protected file closed

    private ReadingPosition? CurrentPosition() =>
        HasDocument && SelectedIndex >= 0 ? new ReadingPosition(SelectedIndex, ZoomLevel) : null;

    /// <summary>Where <paramref name="path"/> was left when it was last open here; null when not known.</summary>
    private ReadingPosition? RememberedPosition(string path) =>
        _settings.Settings.RecentPositions.TryGetValue(path, out var position) ? position : null;

    /// <summary>Notes where the open file is now, for the next time it is opened. Only for a file in the recent or
    /// pinned list (one removed from it is forgotten); written with the next settings save.</summary>
    internal void RememberPosition()
    {
        if (_currentPath is not { } path || CurrentPosition() is not { } position) return;
        var settings = _settings.Settings;
        if (!settings.RecentFiles.Contains(path) && !settings.PinnedFiles.Contains(path)) return;
        settings.RecentPositions[path] = position;
    }

    /// <summary>
    /// This tab as the next start would reopen it: its file and where it is now (also noted for the recent list). Null
    /// for an empty tab, a document with no file (new, combined, recovered and not saved yet) and one that came from a
    /// password-protected file. A file still loading counts, at the position it is being opened at.
    /// </summary>
    internal SessionTab? CaptureSessionTab()
    {
        if (_closed) return null;
        if (OpeningPath is { } opening)
            return new SessionTab(opening, _openingPosition?.Page ?? 0, _openingPosition?.Zoom ?? ZoomLevel);
        RememberPosition();
        if (_currentPath is not { } path || _openedFromEncrypted || CurrentPosition() is not { } position) return null;
        return new SessionTab(path, position.Page, position.Zoom);
    }

    /// <summary>Shows the page a file was left at (the first one with no position, the last one when the file has
    /// fewer pages now) at the zoom it had. A fit in force (width, height, page) decides the zoom instead.</summary>
    private void ApplyPosition(ReadingPosition? position)
    {
        if (Pages.Count == 0)
        {
            SelectedPage = null;
            return;
        }
        if (position is { Zoom: > 0 } && double.IsFinite(position.Zoom) && _fitMode == PageFitMode.None)
            ZoomLevel = Math.Clamp(position.Zoom, MinZoom, MaxZoom);
        SelectedPage = Pages[Math.Clamp(position?.Page ?? 0, 0, Pages.Count - 1)];
    }
}
