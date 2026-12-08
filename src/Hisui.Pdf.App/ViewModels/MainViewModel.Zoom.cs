using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>
/// Preview zoom: in / out, actual size (100%), fit-width and fit-height. The displayed image is scaled
/// by <see cref="ZoomLevel"/> via its Width/Height; the annotation and search overlays follow automatically
/// because they bind to the image's bounds, so their coordinate mapping stays correct at any zoom.
/// </summary>
public partial class MainViewModel
{
    private const double MinZoom = 0.1, MaxZoom = 8.0, ZoomStep = 1.2;
    private double _viewportW, _viewportH;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewDisplayWidth))]
    [NotifyPropertyChangedFor(nameof(PreviewDisplayHeight))]
    [NotifyPropertyChangedFor(nameof(ZoomLabel))]
    private double _zoomLevel = 1.0;

    public double PreviewDisplayWidth => NativeW * ZoomLevel;
    public double PreviewDisplayHeight => NativeH * ZoomLevel;
    public string ZoomLabel => $"{ZoomLevel * 100:0}%";

    /// <summary>Preview pixels per PDF point at the current zoom (the preview is rendered at the settings' DPI).</summary>
    public double PixelsPerPoint => ZoomLevel * _settings.Settings.PreviewDpi / 72.0;

    // While a thumbnail stands in for the render, the page is laid out at the render's size.
    private Avalonia.Size NativeSize =>
        _placeholder is { } p && ReferenceEquals(p.Image, PreviewImage) ? p.Size : PreviewImage?.Size ?? default;
    private double NativeW => NativeSize.Width;
    private double NativeH => NativeSize.Height;

    // Fit width / fit height stay in force (rotating the page, or another page in single-page view, re-fits) until the
    // zoom is set another way.
    private PageFitMode _fitMode;

    partial void OnZoomLevelChanged(double value)
    {
        Pending = null; // the pending box is laid out in preview pixels of the previous zoom
        foreach (var page in Pages) page.SetZoom(value);
    }

    partial void OnPreviewImageChanged(IImage? value)
    {
        OnPropertyChanged(nameof(PreviewDisplayWidth));
        OnPropertyChanged(nameof(PreviewDisplayHeight));
    }

    [RelayCommand(CanExecute = nameof(HasDocument))] private void ZoomIn() => SetZoom(ZoomLevel * ZoomStep);
    [RelayCommand(CanExecute = nameof(HasDocument))] private void ZoomOut() => SetZoom(ZoomLevel / ZoomStep);
    [RelayCommand(CanExecute = nameof(HasDocument))] private void ZoomActual() => SetZoom(1.0);

    /// <summary>Jumps to a preset zoom percentage (from the status-bar zoom dropdown).</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private void SetZoomPercent(string? percent)
    {
        if (double.TryParse(percent, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var p) && p > 0)
            SetZoom(p / 100.0);
    }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private void FitWidth()
    {
        _fitMode = PageFitMode.Width;
        RefitIfSticky();
    }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private void FitHeight()
    {
        _fitMode = PageFitMode.Height;
        RefitIfSticky();
    }

    /// <summary>Re-applies fit width / fit height to the page as shown now: a page turned sideways fits by its
    /// height across (it used to be fitted by its unrotated width, so a rotated page overflowed or fell short).</summary>
    private void RefitIfSticky()
    {
        if (PageFit.Zoom(_fitMode, NativeW, NativeH, PreviewRotationAngle, _viewportW, _viewportH, ViewportPadding) is { } zoom)
            ZoomLevel = Math.Clamp(zoom, MinZoom, MaxZoom);
    }

    // ── Page navigation (view toolbar) ───────────────────────────────────────

    private int SelectedIndex => SelectedPage is null ? -1 : Pages.IndexOf(SelectedPage);
    private bool CanGoBack() => SelectedIndex > 0;
    private bool CanGoForward() => SelectedIndex >= 0 && SelectedIndex < Pages.Count - 1;

    [RelayCommand(CanExecute = nameof(CanGoBack))] private void FirstPage() => GoToPage(0);
    [RelayCommand(CanExecute = nameof(CanGoBack))] private void PreviousPage() => GoToPage(SelectedIndex - 1);
    [RelayCommand(CanExecute = nameof(CanGoForward))] private void NextPage() => GoToPage(SelectedIndex + 1);
    [RelayCommand(CanExecute = nameof(CanGoForward))] private void LastPage() => GoToPage(Pages.Count - 1);

    private void GoToPage(int index)
    {
        if ((uint)index < (uint)Pages.Count) SelectedPage = Pages[index];
    }

    private bool HasPageLabels => _session is { PageLabels.Count: > 0 };

    /// <summary>The page in the view toolbar's box: its label when the document has page labels, else its 1-based
    /// number. Typing a label or a number (then Enter) jumps there; a label wins over a number.</summary>
    public string PageNumberText
    {
        get => SelectedIndex < 0 ? string.Empty
            : HasPageLabels ? Pages[SelectedIndex].Label
            : (SelectedIndex + 1).ToString(System.Globalization.CultureInfo.CurrentCulture);
        set
        {
            var text = value?.Trim() ?? string.Empty;
            var byLabel = !HasPageLabels || text.Length == 0 ? null
                : Pages.FirstOrDefault(p => p.Label == text) ?? Pages.FirstOrDefault(p => string.Equals(p.Label, text, StringComparison.OrdinalIgnoreCase));
            if (byLabel is not null) SelectedPage = byLabel;
            else if (int.TryParse(text, out var n)) GoToPage(Math.Clamp(n, 1, Math.Max(1, Pages.Count)) - 1);
            OnPropertyChanged(); // snap the box back to the real page when the input was out of range or invalid
        }
    }

    /// <summary>"/ 12" next to the page number box; "(3 / 12)" when the box shows page labels.</summary>
    public string PageTotalText => Pages.Count == 0 ? string.Empty
        : HasPageLabels && SelectedIndex >= 0 ? $"({SelectedIndex + 1} / {Pages.Count})"
        : $"/ {Pages.Count}";

    private void RaisePageNavigationChanged()
    {
        OnPropertyChanged(nameof(PageNumberText));
        OnPropertyChanged(nameof(PageTotalText));
        FirstPageCommand.NotifyCanExecuteChanged();
        PreviousPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
        LastPageCommand.NotifyCanExecuteChanged();
    }

    // The preview sits inside a 16px margin; leave room so the fitted page doesn't trip a scrollbar.
    private const double ViewportPadding = 36;

    private void SetZoom(double zoom)
    {
        _fitMode = PageFitMode.None; // a zoom of the user's own
        ZoomLevel = Math.Clamp(zoom, MinZoom, MaxZoom);
    }

    /// <summary>Pushed from the view: the preview scroll viewport size, used by fit-width / fit-height.</summary>
    public void UpdateViewportSize(double width, double height)
    {
        if (width <= 0 || height <= 0) return; // the hidden one of the two preview scrollers reports 0
        _viewportW = width;
        _viewportH = height;
    }
}
