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

    // Fit width / height / page stay in force (rotating the page, resizing the window, or another page in single-page
    // view re-fits) until the zoom is set another way. The last fit is kept in the settings for the next start.
    private PageFitMode _fitMode;

    private PageFitMode FitMode
    {
        get => _fitMode;
        set
        {
            if (_fitMode == value) return;
            _fitMode = value;
            _settings.Settings.FitMode = value.ToString();
            _settings.Save();
        }
    }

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
        FitMode = PageFitMode.Width;
        RefitIfSticky();
    }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private void FitHeight()
    {
        FitMode = PageFitMode.Height;
        RefitIfSticky();
    }

    /// <summary>The whole page (or spread) in view: the smaller of fit width and fit height.</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private void FitPage()
    {
        FitMode = PageFitMode.Page;
        RefitIfSticky();
    }

    /// <summary>Re-applies fit width / height / page to the page as shown now: a page turned sideways fits by its
    /// height across (it used to be fitted by its unrotated width, so a rotated page overflowed or fell short). In the
    /// two-page view the selected page's spread is fitted: both pages side by side, the gap between them unzoomed.</summary>
    private void RefitIfSticky()
    {
        if (_fitMode == PageFitMode.None) return;
        var zoom = ShowSpread && SpreadPagesOf(SelectedPage) is { Count: > 0 } spread
            ? PageFit.Zoom(_fitMode, SpreadGeometry(spread), PageGap, _viewportW, _viewportH, ViewportPadding)
            : PageFit.Zoom(_fitMode, NativeW, NativeH, PreviewRotationAngle, _viewportW, _viewportH, ViewportPadding);
        if (zoom is { } z) ZoomLevel = Math.Clamp(z, MinZoom, MaxZoom);
    }

    // ── Page navigation (view toolbar) ───────────────────────────────────────

    // In the two-page view previous / next move by spread.
    private int SelectedIndex => SelectedPage is null ? -1 : Pages.IndexOf(SelectedPage);
    private bool CanGoBack() => ShowSpread ? StepSpread(-1) >= 0 : SelectedIndex > 0;
    private bool CanGoForward() => ShowSpread ? StepSpread(+1) >= 0 : SelectedIndex >= 0 && SelectedIndex < Pages.Count - 1;

    [RelayCommand(CanExecute = nameof(CanGoBack))] private void FirstPage() => GoToPage(0);
    [RelayCommand(CanExecute = nameof(CanGoBack))] private void PreviousPage() => GoToPage(ShowSpread ? StepSpread(-1) : SelectedIndex - 1);
    [RelayCommand(CanExecute = nameof(CanGoForward))] private void NextPage() => GoToPage(ShowSpread ? StepSpread(+1) : SelectedIndex + 1);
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
        FitMode = PageFitMode.None; // a zoom of the user's own
        ZoomLevel = Math.Clamp(zoom, MinZoom, MaxZoom);
    }

    /// <summary>Pushed from the view: the preview scroll viewport size, used by fit width / height / page. A size that
    /// changed (window resized, full screen, a panel opened or closed) re-applies a fit in force, once the resize has
    /// settled (<see cref="RefitDelay"/> after the last step, latest size wins).</summary>
    public void UpdateViewportSize(double width, double height)
    {
        if (width <= 0 || height <= 0) return; // the hidden ones of the preview scrollers report 0
        var changed = Math.Abs(width - _viewportW) >= 1 || Math.Abs(height - _viewportH) >= 1;
        _viewportW = width;
        _viewportH = height;
        if (changed && _fitMode != PageFitMode.None) ScheduleRefit();
    }

    private static readonly TimeSpan RefitDelay = TimeSpan.FromMilliseconds(120);
    private Avalonia.Threading.DispatcherTimer? _refitTimer;
    private bool _refitDeferred;

    /// <summary>True while a zoom change comes from a re-fit that should keep the reading position (a resize, or a
    /// re-fit deferred by a pending annotation): the continuous view then keeps what is at the top of the viewport
    /// instead of jumping to the selected page. Read by the view from the <see cref="ZoomLevel"/> change.</summary>
    public bool ZoomKeepsPosition { get; private set; }

    private void ScheduleRefit()
    {
        _refitTimer ??= CreateRefitTimer();
        _refitTimer.Stop(); // restart: coalesce the steps of a resize
        _refitTimer.Start();
    }

    private Avalonia.Threading.DispatcherTimer CreateRefitTimer()
    {
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = RefitDelay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RefitKeepingPosition();
        };
        return timer;
    }

    /// <summary>A re-fit from a viewport change. Never while an annotation is pending (the zoom change would drop the
    /// box and its typed text): it waits until the box is committed or cancelled.</summary>
    private void RefitKeepingPosition()
    {
        if (_fitMode == PageFitMode.None) { _refitDeferred = false; return; }
        if (Pending is not null) { _refitDeferred = true; return; }
        _refitDeferred = false;
        ZoomKeepsPosition = true;
        try { RefitIfSticky(); }
        finally { ZoomKeepsPosition = false; }
    }

    /// <summary>A view-mode change (tool on / off, two-page, continuous, presentation) re-fits to what is shown now,
    /// e.g. a single page after a fitted spread; deferred like a resize while an annotation is pending.</summary>
    private void RefitForViewMode()
    {
        if (_fitMode == PageFitMode.None) return;
        if (Pending is not null) { _refitDeferred = true; return; }
        RefitIfSticky();
    }

    /// <summary>The pending annotation is gone (committed or cancelled): run the re-fit it held back.</summary>
    private void ResumeDeferredRefit()
    {
        if (_refitDeferred) ScheduleRefit();
    }
}
