using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>
/// The sizes the Pages panel's thumbnails can take, as a scale of the standard 96×130 box, and the geometry that
/// follows from a size: the box, the room a column and a row take, the panel's width and the render resolution.
/// </summary>
public static class ThumbnailSizes
{
    public const double Min = 0.75, Max = 2, Step = 0.25, Default = 1;

    /// <summary><paramref name="size"/> brought to the nearest step between <see cref="Min"/> and <see cref="Max"/>
    /// (<see cref="Default"/> when it is not a number: a damaged settings file).</summary>
    public static double Snap(double size) =>
        double.IsFinite(size) ? Math.Clamp(Math.Round(size / Step) * Step, Min, Max) : Default;

    // The box holds the page fitted into the slot, plus its 1 px border on each side.
    private const double BaseSlotWidth = 94, BaseSlotHeight = 128;
    public const double Border = 2;

    public static double SlotWidth(double size) => Math.Round(BaseSlotWidth * size);
    public static double SlotHeight(double size) => Math.Round(BaseSlotHeight * size);

    /// <summary>The least width a thumbnail column takes: the box plus the item's padding and selection border.</summary>
    public static double ColumnWidth(double size) => SlotWidth(size) + Border + 16;

    /// <summary>A full-height item: the box, the 6 px gap, the ~16 px label, the padding and the selection border.</summary>
    public static double ItemHeight(double size) => SlotHeight(size) + Border + 36;

    /// <summary>The panel's own width for one column (never under the 152 px of the standard size) and the least the
    /// splitter may leave it, so that a column is never cut.</summary>
    public static double PanelWidth(double size) => Math.Max(152, ColumnWidth(size) + 40);
    public static double PanelMinWidth(double size) => Math.Max(140, ColumnWidth(size) + 28);

    /// <summary>
    /// Render resolution for a size. 32 DPI is an A4 page 265 px wide: sharp in the standard 94 px slot up to ~280%
    /// display scaling. Larger boxes get 24 DPI per unit of size, i.e. at least two image pixels per slot pixel (sharp
    /// up to 200% display scaling) without the memory of the same oversampling at every size.
    /// </summary>
    public static int DpiFor(double size) => Math.Max(32, (int)Math.Ceiling(24 * size));
}

public partial class MainViewModel
{
    /// <summary>Thumbnail size (<see cref="ThumbnailSizes"/>), saved in the settings and the same in every tab.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LargerThumbnailsCommand))]
    [NotifyCanExecuteChangedFor(nameof(SmallerThumbnailsCommand))]
    private double _thumbnailSize = ThumbnailSizes.Default;

    // Resolution of every bitmap in _thumbCache.
    private int _thumbCacheDpi = ThumbnailSizes.DpiFor(ThumbnailSizes.Default);

    private int ThumbnailDpi => ThumbnailSizes.DpiFor(ThumbnailSize);

    private void LoadThumbnailSize()
    {
#pragma warning disable MVVMTK0034 // the constructor sets the field: nobody listens yet, and nothing is saved back
        _thumbnailSize = ThumbnailSizes.Snap(_settings.Settings.ThumbnailSize);
#pragma warning restore MVVMTK0034
        _thumbCacheDpi = ThumbnailDpi;
    }

    partial void OnThumbnailSizeChanged(double value)
    {
        var size = ThumbnailSizes.Snap(value);
        if (size != value)
        {
            ThumbnailSize = size;
            return;
        }

        if (_settings.Settings.ThumbnailSize != size)
        {
            _settings.Settings.ThumbnailSize = size;
            _settings.Save();
            // Every other tab (of any window) on the same settings follows.
            foreach (var other in LiveTabs())
                if (!ReferenceEquals(other, this) && ReferenceEquals(other._settings, _settings)) other.ThumbnailSize = size;
        }

        foreach (var page in Pages) page.ThumbScale = size;

        // A box that outgrew its bitmap is drawn again at the new resolution, not stretched: the pages keep the
        // thumbnail they have until the sharper one arrives.
        var dpi = ThumbnailDpi;
        if (dpi == _thumbCacheDpi) return;
        _thumbCacheDpi = dpi;
        _thumbCache.Clear();
        if (_session is not null && !_closed) _ = RenderThumbnailsAsync();
    }

    private bool CanEnlargeThumbnails() => ThumbnailSize < ThumbnailSizes.Max;

    private bool CanReduceThumbnails() => ThumbnailSize > ThumbnailSizes.Min;

    [RelayCommand(CanExecute = nameof(CanEnlargeThumbnails))]
    private void LargerThumbnails() => ThumbnailSize = ThumbnailSizes.Snap(ThumbnailSize + ThumbnailSizes.Step);

    [RelayCommand(CanExecute = nameof(CanReduceThumbnails))]
    private void SmallerThumbnails() => ThumbnailSize = ThumbnailSizes.Snap(ThumbnailSize - ThumbnailSizes.Step);
}
