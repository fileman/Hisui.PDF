using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Hisui.Pdf.App.Localization;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// The pages-and-zoom bar sits docked under the page, in a strip of its own, so it never covers the text. It can be
/// dragged by its grip anywhere over the page, where it floats (double-click the grip: back to its dock), and
/// collapsed to page navigation only. Both are remembered and shared by every tab and window.
/// </summary>
public partial class DocumentView
{
    /// <summary>The bar's place or collapsed state changed (in any tab): every bar follows.</summary>
    private static event Action? ViewBarLayoutChanged;

    private static readonly Thickness DefaultViewBarMargin = new(0, 0, 0, 18);

    private Point? _gripStart;   // pointer position in the page area when the drag began; null: no drag
    private Point _barStart;     // the bar's top-left then

    private Control? ViewBarHost => ViewBar.Parent as Control;

    private void InitViewBar()
    {
        ViewBarGrip.PointerPressed += OnViewBarGripPressed;
        ViewBarGrip.PointerMoved += OnViewBarGripMoved;
        ViewBarGrip.PointerReleased += OnViewBarGripReleased;
        ViewBarGrip.PointerCaptureLost += (_, _) => _gripStart = null;
        ViewBarGrip.DoubleTapped += (_, e) =>
        {
            _settings.Settings.ViewBarX = null;
            _settings.Settings.ViewBarY = null;
            _settings.Save();
            ViewBarLayoutChanged?.Invoke();
            e.Handled = true;
        };
        ViewBar.SizeChanged += (_, _) => PlaceViewBar(); // collapsing, a language with longer labels
        if (ViewBarHost is { } host) host.SizeChanged += (_, _) => PlaceViewBar();

        Action changed = ApplyViewBarLayout;
        AttachedToVisualTree += (_, _) => { ViewBarLayoutChanged += changed; ApplyViewBarLayout(); };
        DetachedFromVisualTree += (_, _) => ViewBarLayoutChanged -= changed;
    }

    private void ApplyViewBarLayout()
    {
        var collapsed = _settings.Settings.ViewBarCollapsed;
        ViewBar.Classes.Set("collapsed", collapsed);
        var tip = Localizer.Instance[collapsed ? "ViewBar.Expand" : "ViewBar.Collapse"];
        ToolTip.SetTip(ViewBarCollapseButton, tip);
        AutomationProperties.SetName(ViewBarCollapseButton, tip);
        if (this.TryFindResource(collapsed ? "IconChevronRight" : "IconChevronLeft", ActualThemeVariant, out var glyph) && glyph is Geometry g)
            ViewBarCollapseGlyph.Data = g;
        PlaceViewBar();
    }

    private void OnViewBarCollapseClick(object? sender, RoutedEventArgs e)
    {
        _settings.Settings.ViewBarCollapsed = !_settings.Settings.ViewBarCollapsed;
        _settings.Save();
        ViewBarLayoutChanged?.Invoke();
    }

    /// <summary>Puts the bar where the settings say, kept inside the page area.</summary>
    private void PlaceViewBar()
    {
        if (_gripStart is not null) return; // being dragged: the pointer places it
        if (_settings.Settings is not { ViewBarX: { } x, ViewBarY: { } y } || ViewBarHost is not { } host)
        {
            ViewBar.HorizontalAlignment = HorizontalAlignment.Center;
            ViewBar.VerticalAlignment = VerticalAlignment.Bottom;
            ViewBar.Margin = ReserveViewBarStrip(docked: true) ? DockedViewBarMargin : DefaultViewBarMargin;
            ViewBar.RenderTransform = null;
            _barMoved = false;
            return;
        }
        ReserveViewBarStrip(docked: false);
        SetViewBarTopLeft(ViewBarPlacement.TopLeft(new Point(x, y), host.Bounds.Size, ViewBar.Bounds.Size));
    }

    private const double DockGap = 6;
    private static readonly Thickness DockedViewBarMargin = new(0, 0, 0, DockGap);

    /// <summary>Docked, the bar gets a strip under the page scrollers (they end above it); moved, in full screen or
    /// while presenting it floats over the page and they take the whole area. True when the strip is there.</summary>
    private bool ReserveViewBarStrip(bool docked)
    {
        var strip = docked && ViewBar.IsVisible && ViewBar.Bounds.Height > 0
            && DataContext is ViewModels.MainViewModel { IsFullScreen: false, IsPresenting: false }
            ? ViewBar.Bounds.Height + 2 * DockGap : 0;
        var margin = new Thickness(0, 0, 0, strip);
        foreach (var scroller in new[] { ContinuousScroll, PreviewScroll, SpreadScroll })
            if (scroller.Margin != margin) scroller.Margin = margin;
        return strip > 0;
    }

    // A moved bar is laid out at the area's top-left and translated when drawn: a margin would shrink the room it is
    // measured in, and near the right edge an expanding bar would be cut off instead of pushed back inside.
    private bool _barMoved;
    private Point _barTopLeft;

    /// <summary>The bar's top-left in the page area, wherever it is laid out.</summary>
    private Point ViewBarTopLeft => _barMoved ? _barTopLeft : ViewBar.Bounds.Position;

    private void SetViewBarTopLeft(Point topLeft)
    {
        ViewBar.HorizontalAlignment = HorizontalAlignment.Left;
        ViewBar.VerticalAlignment = VerticalAlignment.Top;
        ViewBar.Margin = default;
        ViewBar.RenderTransform = new TranslateTransform(topLeft.X, topLeft.Y);
        _barTopLeft = topLeft;
        _barMoved = true;
    }

    private void OnViewBarGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewBarHost is not { } host || !e.GetCurrentPoint(ViewBarGrip).Properties.IsLeftButtonPressed || e.ClickCount > 1) return;
        _gripStart = e.GetPosition(host);
        _barStart = ViewBarTopLeft;
        e.Pointer.Capture(ViewBarGrip);
        e.Handled = true;
    }

    private void OnViewBarGripMoved(object? sender, PointerEventArgs e)
    {
        if (_gripStart is not { } start || ViewBarHost is not { } host) return;
        var wanted = _barStart + (e.GetPosition(host) - start);
        SetViewBarTopLeft(ViewBarPlacement.Clamp(wanted, host.Bounds.Size, ViewBar.Bounds.Size));
        e.Handled = true;
    }

    private void OnViewBarGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_gripStart is null || ViewBarHost is not { } host) return;
        _gripStart = null;
        e.Pointer.Capture(null);
        var centre = ViewBarPlacement.CentreFraction(ViewBarTopLeft, host.Bounds.Size, ViewBar.Bounds.Size);
        _settings.Settings.ViewBarX = centre.X;
        _settings.Settings.ViewBarY = centre.Y;
        _settings.Save();
        ViewBarLayoutChanged?.Invoke();
        e.Handled = true;
    }
}

/// <summary>Placement maths of the movable view bar: its centre is stored as a fraction of the page area, so it keeps
/// its relative place when the window is resized, and is always kept inside the area.</summary>
public static class ViewBarPlacement
{
    /// <summary>Distance kept from the page area's edges.</summary>
    public const double Inset = 4;

    public static Point Clamp(Point topLeft, Size area, Size bar) => new(
        Math.Clamp(topLeft.X, Inset, Math.Max(Inset, area.Width - bar.Width - Inset)),
        Math.Clamp(topLeft.Y, Inset, Math.Max(Inset, area.Height - bar.Height - Inset)));

    public static Point TopLeft(Point centreFraction, Size area, Size bar) =>
        Clamp(new Point(centreFraction.X * area.Width - bar.Width / 2, centreFraction.Y * area.Height - bar.Height / 2), area, bar);

    public static Point CentreFraction(Point topLeft, Size area, Size bar) => new(
        area.Width > 0 ? Math.Clamp((topLeft.X + bar.Width / 2) / area.Width, 0, 1) : 0.5,
        area.Height > 0 ? Math.Clamp((topLeft.Y + bar.Height / 2) / area.Height, 0, 1) : 1);
}
