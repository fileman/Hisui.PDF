using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Model;
using static Hisui.Pdf.App.Views.ObjectEditGeometry;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// "Edit objects" overlay for the selected page, sized to the page image like the other layers (so the zoom is its size
/// and the session rotation its parent's layout transform; object bounds come normalised with the page's own /Rotate and
/// crop box applied). Draws an outline per listed object (at most <see cref="MainViewModel.MaxDrawnObjectOutlines"/>),
/// greyed and dashed when the object takes no edit. Click selects the topmost object under the pointer, a click on the
/// selected object selects the one under it (cycling); dragging moves an image or form, its corner handles resize it
/// keeping its proportions (Shift frees them); Del deletes; Esc leaves the mode; the context menu replaces an image or
/// deletes. Hit-testing and handle maths are in <see cref="ObjectEditGeometry"/>.
/// </summary>
public sealed class ObjectEditLayer : Control
{
    public static readonly StyledProperty<PageItemViewModel?> PageProperty =
        AvaloniaProperty.Register<ObjectEditLayer, PageItemViewModel?>(nameof(Page));

    public PageItemViewModel? Page
    {
        get => GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    private const double HandleSize = 8, HandleReach = 6, PickTolerance = 3, MinVisiblePx = 3, MinBoxPx = 6, KeepOnPagePx = 8,
        DragThreshold = 3;

    private static readonly Color AccentColor = Color.FromRgb(0x00, 0x5F, 0xB8);
    private static readonly IPen EditablePen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0xA0, 0x00, 0x5F, 0xB8)), 1);
    private static readonly IPen LockedPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0x99, 0x80, 0x80, 0x80)), 1, new ImmutableDashStyle([2, 2], 0));
    private static readonly IPen HoverPen = new ImmutablePen(new ImmutableSolidColorBrush(AccentColor), 1.5);
    private static readonly IPen LockedHoverPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x70, 0x70, 0x70)), 1.5, new ImmutableDashStyle([2, 2], 0));
    private static readonly IBrush HoverFill = new ImmutableSolidColorBrush(Color.FromArgb(0x1C, 0x00, 0x5F, 0xB8));
    private static readonly IPen SelectedPen = new ImmutablePen(new ImmutableSolidColorBrush(AccentColor), 2);
    private static readonly IPen LockedSelectedPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x60, 0x60, 0x60)), 2, new ImmutableDashStyle([2, 2], 0));
    private static readonly IBrush SelectedFill = new ImmutableSolidColorBrush(Color.FromArgb(0x2C, 0x00, 0x5F, 0xB8));
    private static readonly IBrush LockedSelectedFill = new ImmutableSolidColorBrush(Color.FromArgb(0x22, 0x80, 0x80, 0x80));
    private static readonly IPen ClipPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xE8, 0x6A, 0x00)), 1.2, new ImmutableDashStyle([4, 3], 0));
    private static readonly IPen GhostPen = new ImmutablePen(new ImmutableSolidColorBrush(AccentColor), 1.5, new ImmutableDashStyle([4, 3], 0));
    private static readonly IBrush GhostFill = new ImmutableSolidColorBrush(Color.FromArgb(0x24, 0x00, 0x5F, 0xB8));
    private static readonly IPen HandlePen = new ImmutablePen(new ImmutableSolidColorBrush(AccentColor), 1);

    private enum DragKind { None, Pending, Move, Resize }

    private MainViewModel? _vm;
    private PdfPageObjects? _listing;
    private PdfRect[] _bounds = [];
    private int[] _drawn = [];
    private int? _hover;

    private DragKind _drag;
    private Point _start;
    private Box _origin;
    private Corner _corner;
    private Box? _ghost;
    private PdfPageObject? _dragObject;
    private List<int> _pressHits = [];
    private bool _cycleOnRelease;
    private bool _committing;
    private bool _explained;

    private readonly ContextMenu _menu = new();
    private readonly MenuItem _replaceItem = new();
    private readonly MenuItem _deleteItem = new();
    private Cursor? _moveCursor;
    private readonly Cursor?[] _cornerCursors = new Cursor?[4]; // by Corner, made on first use

    public ObjectEditLayer()
    {
        _menu.Items.Add(_replaceItem);
        _menu.Items.Add(_deleteItem);
        _menu.Opening += (_, _) =>
        {
            // Headers resolved on opening: the language may have changed since the layer was built.
            _replaceItem.Header = Localizer.Instance["ObjectEdit.ReplaceImage"];
            _deleteItem.Header = Localizer.Instance["ObjectEdit.Delete"];
        };
        ClipToBounds = true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _vm = this.FindAncestorOfType<DocumentView>()?.DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmChanged;
            _replaceItem.Command = _vm.ReplaceSelectedImageCommand;
            _deleteItem.Command = _vm.DeleteSelectedObjectCommand;
        }
        Sync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = null;
        Sync();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PageProperty) Sync();
        else if (change.Property == BoundsProperty) InvalidateVisual();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsObjectEditMode) or nameof(MainViewModel.ObjectListing) or nameof(MainViewModel.SelectedPage):
                Sync();
                break;
            case nameof(MainViewModel.SelectedObject):
                InvalidateVisual();
                break;
        }
    }

    /// <summary>The mode is on and this layer shows the selected page.</summary>
    private bool IsActive => _vm is { IsObjectEditMode: true } vm && Page is { } page && ReferenceEquals(page, vm.SelectedPage);

    /// <summary>Follows the view model: takes the pointer while the mode is on (links, fields and text selection underneath
    /// stay out of the way) and picks up the listing of this page.</summary>
    private void Sync()
    {
        var active = IsActive;
        IsHitTestVisible = active;
        Focusable = active;
        ContextMenu = active ? _menu : null;
        var listing = active && ReferenceEquals(_vm!.ObjectListingPage, Page) && _vm.ObjectListing is { Status: PdfObjectEditStatus.Ok } l ? l : null;
        if (!ReferenceEquals(listing, _listing))
        {
            _listing = listing;
            _bounds = listing?.Objects.Select(o => o.Bounds).ToArray() ?? [];
            _drawn = listing is null ? [] : OutlinesToDraw(listing.Objects.Select(o => o.Edits != PdfObjectEdits.None).ToList(), MainViewModel.MaxDrawnObjectOutlines);
            _hover = null;
            ToolTip.SetTip(this, null);
            if (!_committing) CancelDrag();
        }
        if (!active) Cursor = null;
        InvalidateVisual();
    }

    private void CancelDrag()
    {
        _drag = DragKind.None;
        _ghost = null;
        _dragObject = null;
        _cycleOnRelease = false;
    }

    /// <summary>The selected object's index in this layer's listing (null when none, or it is not of this listing).</summary>
    private int? SelectedIndex =>
        _vm?.SelectedObject is { } s && _listing is { } l && (uint)s.Index < (uint)l.Objects.Count && l.Objects[s.Index].Fingerprint == s.Fingerprint
            ? s.Index : null;

    private static bool CanMove(PdfPageObject o) => o.Edits.HasFlag(PdfObjectEdits.Transform);

    /// <summary>Corner handles: images and forms that take a transform (text has no resize).</summary>
    private static bool CanResize(PdfPageObject o) =>
        CanMove(o) && o.Kind is PdfPageObjectKind.Image or PdfPageObjectKind.Form;

    private Box Shown(int index) => AtLeast(ToPixels(_bounds[index], Bounds.Width, Bounds.Height), MinVisiblePx);

    private static Rect ToRect(Box b) => new(b.Left, b.Top, Math.Max(0, b.Width), Math.Max(0, b.Height));

    // ── Drawing ───────────────────────────────────────────────────────────────

    public override void Render(DrawingContext context)
    {
        if (!IsActive) return;
        var (w, h) = (Bounds.Width, Bounds.Height);
        if (w <= 0 || h <= 0) return;
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, w, h)); // the whole page takes the pointer
        if (_listing is not { } listing) return;
        var objects = listing.Objects;
        var selected = SelectedIndex;

        foreach (var i in _drawn)
        {
            if (i == selected || i == _hover) continue;
            context.DrawRectangle(null, objects[i].Edits != PdfObjectEdits.None ? EditablePen : LockedPen, ToRect(Shown(i)));
        }
        if (_hover is { } hover && hover != selected)
            context.DrawRectangle(HoverFill, objects[hover].Edits != PdfObjectEdits.None ? HoverPen : LockedHoverPen, ToRect(Shown(hover)));
        if (selected is { } s)
        {
            var o = objects[s];
            var editable = o.Edits != PdfObjectEdits.None;
            context.DrawRectangle(editable ? SelectedFill : LockedSelectedFill, editable ? SelectedPen : LockedSelectedPen, ToRect(Shown(s)));
            if (o.IsClipped && o.ClipBounds is { } clip) context.DrawRectangle(null, ClipPen, ToRect(ToPixels(clip, w, h)));
            if (CanResize(o))
            {
                var box = _ghost is { } g && _dragObject?.Index == s ? g : ToPixels(_bounds[s], w, h);
                foreach (var corner in (ReadOnlySpan<Corner>)[Corner.TopLeft, Corner.TopRight, Corner.BottomRight, Corner.BottomLeft])
                {
                    var (cx, cy) = CornerPoint(box, corner);
                    context.DrawRectangle(Brushes.White, HandlePen, new Rect(cx - HandleSize / 2, cy - HandleSize / 2, HandleSize, HandleSize));
                }
            }
        }
        if (_ghost is { } ghost) context.DrawRectangle(GhostFill, GhostPen, ToRect(ghost));
    }

    // ── Pointer ───────────────────────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsActive || _vm is not { } vm || vm.IsBusy || _committing) return;
        var point = e.GetCurrentPoint(this);
        Focus();
        if (_listing is not { } listing)
        {
            e.Handled = point.Properties.IsLeftButtonPressed; // still reading the page: nothing underneath reacts either
            return;
        }
        var objects = listing.Objects;
        var p = point.Position;
        var selected = SelectedIndex;
        var hits = HitsAt(_bounds, Bounds.Width, Bounds.Height, p.X, p.Y, PickTolerance);

        if (point.Properties.IsRightButtonPressed)
        {
            // The context menu acts on what is under the pointer: select it first (keep the selection when it is there).
            if (hits.Count == 0) vm.SelectObject(null);
            else if (selected is not { } current || !hits.Contains(current)) vm.SelectObject(objects[hits[0]]);
            return; // not handled: the context menu opens on release
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        _explained = false;

        if (selected is { } sel && CanResize(objects[sel])
            && CornerAt(ToPixels(_bounds[sel], Bounds.Width, Bounds.Height), p.X, p.Y, HandleReach) is { } corner)
        {
            BeginDrag(DragKind.Resize, objects[sel], p, e);
            _corner = corner;
            return;
        }

        _cycleOnRelease = false;
        int? target;
        if (selected is { } cur && hits.Contains(cur))
        {
            // A press on the selected object: a drag moves it, a plain click selects the one under it.
            target = cur;
            _cycleOnRelease = hits.Count > 1;
            _pressHits = hits;
        }
        else
        {
            target = Pick(hits, null);
            vm.SelectObject(target is { } t ? objects[t] : null);
        }
        if (target is { } index) BeginDrag(DragKind.Pending, objects[index], p, e);
        InvalidateVisual();
    }

    private void BeginDrag(DragKind kind, PdfPageObject obj, Point p, PointerPressedEventArgs e)
    {
        _drag = kind;
        _dragObject = obj;
        _start = p;
        _origin = ToPixels(_bounds[obj.Index], Bounds.Width, Bounds.Height);
        _ghost = null;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!IsActive || _vm is not { } vm) return;
        var p = e.GetPosition(this);
        var (dx, dy) = (p.X - _start.X, p.Y - _start.Y);
        switch (_drag)
        {
            case DragKind.None:
                UpdateHover(p);
                return;
            case DragKind.Pending:
                if (Math.Abs(dx) < DragThreshold && Math.Abs(dy) < DragThreshold) return;
                _cycleOnRelease = false;
                if (_dragObject is not { } obj || !CanMove(obj))
                {
                    // Text, paths and locked objects don't move: say why once, rather than dragging nothing.
                    if (!_explained && _dragObject is { } locked) vm.ExplainNotMovable(locked);
                    _explained = true;
                    return;
                }
                _drag = DragKind.Move;
                goto case DragKind.Move;
            case DragKind.Move:
                _ghost = Moved(_origin, dx, dy, Bounds.Width, Bounds.Height, KeepOnPagePx);
                break;
            case DragKind.Resize:
                _ghost = ResizedByCorner(_origin, _corner, dx, dy, keepAspect: !e.KeyModifiers.HasFlag(KeyModifiers.Shift), MinBoxPx);
                break;
        }
        e.Handled = true;
        InvalidateVisual();
    }

    private void UpdateHover(Point p)
    {
        if (_listing is not { } listing) return;
        var hits = HitsAt(_bounds, Bounds.Width, Bounds.Height, p.X, p.Y, PickTolerance);
        int? top = hits.Count > 0 ? hits[0] : null;
        if (top != _hover)
        {
            _hover = top;
            ToolTip.SetTip(this, top is { } t && _vm is { } vm ? vm.DescribeObject(listing.Objects[t]) : null);
            InvalidateVisual();
        }
        var selected = SelectedIndex;
        Cursor = selected is { } s && CanResize(listing.Objects[s])
                 && CornerAt(ToPixels(_bounds[s], Bounds.Width, Bounds.Height), p.X, p.Y, HandleReach) is { } corner
            ? _cornerCursors[(int)corner] ??= new Cursor(corner switch
            {
                Corner.TopLeft => StandardCursorType.TopLeftCorner,
                Corner.TopRight => StandardCursorType.TopRightCorner,
                Corner.BottomRight => StandardCursorType.BottomRightCorner,
                _ => StandardCursorType.BottomLeftCorner,
            })
            : top is { } over && CanMove(listing.Objects[over]) ? _moveCursor ??= new Cursor(StandardCursorType.SizeAll) : null;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag == DragKind.None) return;
        var drag = _drag;
        var obj = _dragObject;
        var ghost = _ghost;
        var origin = _origin;
        var cycle = _cycleOnRelease;
        _drag = DragKind.None;
        _dragObject = null;
        _cycleOnRelease = false;
        e.Pointer.Capture(null);
        e.Handled = true;

        if (drag == DragKind.Pending)
        {
            _ghost = null;
            if (cycle && _vm is { } vm && _listing is { } listing && Pick(_pressHits, SelectedIndex) is { } next)
                vm.SelectObject(listing.Objects[next]);
            InvalidateVisual();
            return;
        }
        var unchanged = ghost is not { } g || Math.Abs(g.Left - origin.Left) < 0.5 && Math.Abs(g.Top - origin.Top) < 0.5
            && Math.Abs(g.Width - origin.Width) < 0.5 && Math.Abs(g.Height - origin.Height) < 0.5;
        if (unchanged || obj is null || Page is not { } page || _vm is null)
        {
            _ghost = null;
            InvalidateVisual();
            return;
        }
        _ = CommitAsync(_vm, page, obj, ToNormalized(ghost!.Value, Bounds.Width, Bounds.Height));
    }

    /// <summary>Writes the moved / resized box; the ghost stays where it was dropped until the page shows the result (or the
    /// refusal leaves the object where it was).</summary>
    private async Task CommitAsync(MainViewModel vm, PageItemViewModel page, PdfPageObject obj, PdfRect bounds)
    {
        _committing = true;
        try { await vm.TransformObjectAsync(page, obj, bounds); }
        finally
        {
            _committing = false;
            _ghost = null;
            InvalidateVisual();
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_drag == DragKind.None) return;
        CancelDrag();
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hover is null || _drag != DragKind.None) return;
        _hover = null;
        ToolTip.SetTip(this, null);
        InvalidateVisual();
    }

    // ── Keyboard ──────────────────────────────────────────────────────────────

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !IsActive || _vm is not { } vm) return;
        switch (e.Key)
        {
            case Key.Delete or Key.Back:
                e.Handled = true;
                if (vm.DeleteSelectedObjectCommand.CanExecute(null)) _ = vm.DeleteSelectedObjectCommand.ExecuteAsync(null);
                else if (vm.SelectedObject is { } o && !vm.IsBusy) vm.ExplainNotDeletable(o);
                break;
            case Key.Escape:
                e.Handled = true;
                if (_drag != DragKind.None)
                {
                    CancelDrag();
                    InvalidateVisual();
                }
                else vm.IsObjectEditMode = false;
                break;
        }
    }
}
