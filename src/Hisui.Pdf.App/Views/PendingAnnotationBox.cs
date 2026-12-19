using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// An annotation placed on the page but not burned in yet: a box on the annotation canvas that is dragged to move,
/// dragged by its corner to resize and, for free text, typed into, with a small toolbar for the text settings
/// (size, character spacing for boxed forms such as IBAN fields, colour, background).
/// Enter or ✓ commits it through <see cref="MainViewModel.CommitPendingAsync"/>; Esc or ✕ cancels.
/// </summary>
public sealed class PendingAnnotationBox : Border
{
    private const double MinSize = 8, ToolbarGap = 6, ToolbarHeight = 40;
    private static readonly FontFamily TextFamily = new("Arial, Liberation Sans, Helvetica, sans-serif");
    private static readonly FontFamily CellFamily = new("Consolas, Liberation Mono, Courier New, monospace");

    private readonly MainViewModel _vm;
    private readonly Canvas _canvas;
    private readonly AnnotationInputModel _model;
    private readonly double _scale; // preview pixels per PDF point
    private readonly double _canvasW, _canvasH;
    private readonly PdfRect _shown; // the box as first placed (normalised), the frame the markup geometry moves with
    private readonly Border _toolbar;
    private TextBox? _editor;
    private NumericUpDown? _size, _pitch;
    private ToggleButton? _cells;
    // The pitch last used with cells on, so switching cells back on restores it instead of starting from 0.
    private static double s_lastPitch = 12;
    private TextBox? _color;
    private CheckBox? _background;
    private ToggleButton? _bold, _italic;
    private PitchOverlay? _overlay;
    private bool _done;

    public PendingAnnotationBox(MainViewModel vm, AnnotationInputModel model, Canvas canvas)
    {
        _vm = vm;
        _model = model;
        _canvas = canvas;
        _scale = vm.PixelsPerPoint;
        (_canvasW, _canvasH) = (canvas.Bounds.Width, canvas.Bounds.Height);

        // Markup geometry can be thinner than the box (a straight line, a dot): the box grows about it and keeps on the
        // page, and the geometry is carried from this first box (_shown), never stretched to fill it.
        var r = model.Tool.IsMarkupAnnotation() ? model.Rect.GrownTo(MinSize / _canvasW, MinSize / _canvasH) : model.Rect;
        Width = Math.Max(MinSize, r.Width * _canvasW);
        Height = Math.Max(MinSize, r.Height * _canvasH);
        Canvas.SetLeft(this, r.Left * _canvasW);
        Canvas.SetTop(this, r.Top * _canvasH);
        _shown = BoxRect();
        Background = Brushes.Transparent;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.SizeAll);

        var accent = Resource("RibbonAccentBrush") ?? Brushes.DodgerBlue;
        var panel = new Panel();
        panel.Children.Add(BuildContent(model));
        panel.Children.Add(new Border { BorderBrush = accent, BorderThickness = new Thickness(1.5), IsHitTestVisible = false });
        if (model.Tool != AnnotationTool.StickyNote) // the note has a fixed size
        {
            var grip = new Border
            {
                Width = 10, Height = 10, Background = accent,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Cursor = new Cursor(StandardCursorType.BottomRightCorner),
            };
            ToolTip.SetTip(grip, Localizer.Instance["Annotate.Pending.Resize"]);
            WireResize(grip);
            panel.Children.Add(grip);
        }
        Child = panel;
        WireMove(this);

        _toolbar = BuildToolbar(accent);
        KeyDown += (_, e) => HandleKey(e);
    }

    /// <summary>True when <paramref name="source"/> is this box, its toolbar or anything inside them.</summary>
    public bool Owns(object? source) =>
        source is Visual v && (ReferenceEquals(v, this) || ReferenceEquals(v, _toolbar)
                               || this.IsVisualAncestorOf(v) || _toolbar.IsVisualAncestorOf(v));

    public void Attach()
    {
        _canvas.Children.Add(this);
        _canvas.Children.Add(_toolbar);
        PlaceToolbar();
        // Focusing the editor would scroll the page to bring the whole (often wide) box into view: the user placed it
        // where they are looking, so leave the scroll position alone.
        AddHandler(RequestBringIntoViewEvent, (_, e) => e.Handled = true);
        Dispatcher.UIThread.Post(() => { if (_editor is not null) _editor.Focus(); else Focus(); }, DispatcherPriority.Loaded);
    }

    public void Detach()
    {
        _canvas.Children.Remove(this);
        _canvas.Children.Remove(_toolbar);
    }

    /// <summary>Burns the annotation in where the box now sits. Safe to call twice; errors go to the status bar.</summary>
    public async Task CommitAsync()
    {
        if (_done) return;
        _done = true;
        try
        {
            await _vm.CommitPendingAsync(Snapshot());
        }
        catch (Exception ex)
        {
            _vm.StatusMessage = Localizer.Instance.Format("Status.Error", ex.Message);
        }
    }

    public void Cancel()
    {
        if (_done) return;
        _done = true;
        _vm.CancelPending();
    }

    // ── Model ─────────────────────────────────────────────────────────────────

    /// <summary>The box's place on the page, normalised.</summary>
    private PdfRect BoxRect()
    {
        static double C(double v) => Math.Clamp(v, 0.0, 1.0);
        var (l, t) = (Canvas.GetLeft(this), Canvas.GetTop(this));
        return new PdfRect(C(l / _canvasW), C(t / _canvasH), C((l + Width) / _canvasW), C((t + Height) / _canvasH));
    }

    private AnnotationInputModel Snapshot()
    {
        var rect = BoxRect();
        // Markup geometry follows the box from where it was first shown (see the constructor).
        var m = _model.Tool.IsMarkupAnnotation() ? _model.MovedTo(rect, _shown) : _model.MovedTo(rect);
        if (_editor is null) return m;
        return m with
        {
            Text = _editor.Text ?? string.Empty,
            FontSizePoints = Number(_size, m.FontSizePoints),
            CharPitchPoints = CurrentPitch(m.CharPitchPoints),
            ColorHex = NormalizeHex(_color?.Text, m.ColorHex),
            Background = _background?.IsChecked == true,
            Bold = _bold?.IsChecked == true,
            Italic = _italic?.IsChecked == true,
        };
    }

    private static double Number(NumericUpDown? box, double fallback) => box is { Value: { } d } ? (double)d : fallback;

    /// <summary>Cell pitch in points, 0 when boxed text is switched off.</summary>
    private double CurrentPitch(double fallback) => _cells is null ? fallback : _cells.IsChecked == true ? Number(_pitch, fallback) : 0;

    private static string NormalizeHex(string? value, string fallback)
    {
        var s = value?.Trim();
        if (string.IsNullOrEmpty(s)) return fallback;
        if (!s.StartsWith('#')) s = "#" + s;
        return s.Length is 4 or 7 && Color.TryParse(s, out _) ? s : fallback;
    }

    // ── Content per tool ──────────────────────────────────────────────────────

    private Control BuildContent(AnnotationInputModel m) => m.Tool switch
    {
        AnnotationTool.Highlight => new Border { Background = new SolidColorBrush(Parse(m.ColorHex, Colors.Yellow)) { Opacity = m.Opacity } },
        AnnotationTool.Rectangle => new Border
        {
            BorderBrush = new SolidColorBrush(Parse(m.ColorHex, Colors.Red)),
            BorderThickness = new Thickness(Math.Max(1, m.LineWidth * _scale)),
            Background = m.FillHex is null ? null : new SolidColorBrush(Parse(m.FillHex, Colors.White)),
        },
        AnnotationTool.StickyNote => new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(210, 255, 255, 130)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(180, 160, 0)),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = m.Text, FontSize = Math.Max(6, 8 * _scale), FontFamily = TextFamily, Foreground = Brushes.Black,
                Margin = new Thickness(3 * _scale), TextWrapping = TextWrapping.Wrap,
            },
        },
        AnnotationTool.ImageOverlay or AnnotationTool.Signature when m.ImageBytes is not null =>
            new Image { Source = new Bitmap(new MemoryStream(m.ImageBytes)), Stretch = Stretch.Fill },
        AnnotationTool.FreeText => BuildEditor(m),
        _ when m.Tool.IsMarkupAnnotation() => new MarkupShape { Model = m, Frame = _shown, CanvasSize = new Size(_canvasW, _canvasH), PointScale = _scale },
        _ => new Panel(),
    };

    private Control BuildEditor(AnnotationInputModel m)
    {
        _editor = new TextBox
        {
            Text = m.Text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            BorderThickness = new Thickness(0),
            MinHeight = 0,
            MinWidth = 0,
            CornerRadius = new CornerRadius(0),
            VerticalContentAlignment = VerticalAlignment.Top,
            PlaceholderText = Localizer.Instance["Annotate.Pending.Placeholder"],
            Cursor = new Cursor(StandardCursorType.Ibeam),
        };
        // Enter commits (Shift+Enter for a new line), Esc cancels — before the TextBox sees the key.
        _editor.AddHandler(KeyDownEvent, (_, e) => HandleKey(e), RoutingStrategies.Tunnel);
        // The overlay paints the glyphs when a cell pitch is set; the TextBox underneath keeps caret and selection.
        _overlay = new PitchOverlay { IsHitTestVisible = false, IsVisible = false };
        _editor.TextChanged += (_, _) => { if (_overlay.IsVisible) _overlay.Text = _editor.Text ?? string.Empty; };
        return new Panel { Children = { _editor, _overlay } };
    }

    /// <summary>Keeps the editor looking like the burned-in text: same size, colour, background, weight and cell pitch.</summary>
    private void ApplyTextStyle()
    {
        if (_editor is null || _overlay is null) return;
        var fontPx = Math.Max(4, Number(_size, _model.FontSizePoints) * _scale);
        var pitchPx = CurrentPitch(_model.CharPitchPoints) * _scale;
        var pad = 3 * _scale;
        var weight = _bold?.IsChecked == true ? FontWeight.Bold : FontWeight.Normal;
        var style = _italic?.IsChecked == true ? FontStyle.Italic : FontStyle.Normal;
        var color = Parse(NormalizeHex(_color?.Text, _model.ColorHex), Colors.Black);
        var fg = new SolidColorBrush(color);
        var cells = pitchPx > 0;
        _editor.FontSize = fontPx;
        _editor.FontWeight = weight;
        _editor.FontStyle = style;
        IBrush bg = _background?.IsChecked == true ? new SolidColorBrush(Color.FromArgb(220, 255, 255, 240)) : Brushes.Transparent;
        // With cells the TextBox text is invisible (the overlay draws it) but the caret keeps the real colour.
        IBrush textBrush = cells ? Brushes.Transparent : fg;
        _editor.Foreground = textBrush;
        _editor.CaretBrush = fg;
        _editor.Background = bg;
        // The Fluent template swaps in its own (opaque, theme-coloured) brushes on hover and focus: pin them all.
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" })
            _editor.Resources[key] = bg;
        foreach (var key in new[] { "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused" })
            _editor.Resources[key] = textBrush;
        foreach (var key in new[] { "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            _editor.Resources[key] = Brushes.Transparent;
        _editor.Padding = new Thickness(pad, pad, 0, 0);
        if (cells)
        {
            // Invisible layer: monospace face spaced to exactly one cell per character, so caret and selection land on
            // the cell boundaries; the visible Arial glyphs are drawn centred in those cells by the overlay.
            _editor.FontFamily = CellFamily;
            var advance = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(CellFamily, style, weight), fontPx, Brushes.Black).WidthIncludingTrailingWhitespace;
            _editor.LetterSpacing = pitchPx - advance;
            _overlay.Configure(_editor.Text ?? string.Empty, fontPx, pitchPx, pad, weight, style, fg,
                new SolidColorBrush(Color.FromArgb(77, 0x0F, 0x6E, 0x56)));
            _overlay.IsVisible = true;
        }
        else
        {
            _editor.FontFamily = TextFamily;
            _editor.LetterSpacing = 0;
            _overlay.IsVisible = false;
        }
    }

    // ── Toolbar ───────────────────────────────────────────────────────────────

    private Border BuildToolbar(IBrush accent)
    {
        var loc = Localizer.Instance;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };

        var grip = new Border
        {
            Width = 16, Height = 30, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.SizeAll),
            Child = new TextBlock { Text = "⠿", FontSize = 14, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center },
        };
        ToolTip.SetTip(grip, loc["Annotate.Pending.Move"]);
        WireMove(grip);
        row.Children.Add(grip);

        if (_model.Tool == AnnotationTool.FreeText)
        {
            _size = new NumericUpDown { Minimum = 4, Maximum = 200, Increment = 1, Value = (decimal)_model.FontSizePoints, FormatString = "0", Width = 54, Height = 30, ShowButtonSpinner = false };
            ToolTip.SetTip(_size, loc["Annotate.Pending.FontSize"]);
            // Normal / boxed text is a switch; the pitch box only shows while boxed text is on.
            var boxed = _model.CharPitchPoints > 0;
            if (boxed) s_lastPitch = _model.CharPitchPoints;
            _cells = new ToggleButton { Content = new TextBlock { Text = "A|A", FontSize = 11 }, IsChecked = boxed, Width = 34, Height = 30 };
            _cells.Classes.Add("fw");
            ToolTip.SetTip(_cells, loc["Annotate.Pending.Cells"]);
            _pitch = new NumericUpDown { Minimum = 0.5m, Maximum = 100, Increment = 0.5m, Value = (decimal)(boxed ? _model.CharPitchPoints : s_lastPitch), FormatString = "0.0", Width = 60, Height = 30, ShowButtonSpinner = false, IsVisible = boxed };
            ToolTip.SetTip(_pitch, loc["Annotate.Pending.Spacing"]);
            _cells.IsCheckedChanged += (_, _) =>
            {
                _pitch.IsVisible = _cells.IsChecked == true;
                ApplyTextStyle();
                PlaceToolbar();
            };
            _bold = new ToggleButton { Content = new TextBlock { Text = "B", FontWeight = FontWeight.Bold }, IsChecked = _model.Bold, Width = 30, Height = 30 };
            _bold.Classes.Add("fw");
            ToolTip.SetTip(_bold, loc["Annotate.Pending.Bold"]);
            _italic = new ToggleButton { Content = new TextBlock { Text = "I", FontStyle = FontStyle.Italic }, IsChecked = _model.Italic, Width = 30, Height = 30 };
            _italic.Classes.Add("fw");
            ToolTip.SetTip(_italic, loc["Annotate.Pending.Italic"]);
            _color = new TextBox { Text = _model.ColorHex, Width = 84, Height = 30, PlaceholderText = "#RRGGBB" };
            ToolTip.SetTip(_color, loc["Annotate.Pending.Color"]);
            _background = new CheckBox { Content = loc["Annotate.Pending.Background"], IsChecked = _model.Background, VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(_background, loc["Annotate.Pending.Background.Tooltip"]);

            _size.ValueChanged += (_, _) => ApplyTextStyle();
            _pitch.ValueChanged += (_, _) => { if (_cells?.IsChecked == true) s_lastPitch = Number(_pitch, s_lastPitch); ApplyTextStyle(); };
            _color.TextChanged += (_, _) => ApplyTextStyle();
            _bold.IsCheckedChanged += (_, _) => ApplyTextStyle();
            _italic.IsCheckedChanged += (_, _) => ApplyTextStyle();
            _background.IsCheckedChanged += (_, _) => ApplyTextStyle();
            foreach (var c in new Control[] { _size, _pitch, _color })
                c.AddHandler(KeyDownEvent, (_, e) => { if (e.Key is Key.Escape) HandleKey(e); }, RoutingStrategies.Tunnel);
            row.Children.Add(Labelled("A↕", _size));
            row.Children.Add(_cells);
            row.Children.Add(_pitch);
            row.Children.Add(_bold);
            row.Children.Add(_italic);
            row.Children.Add(_color);
            row.Children.Add(_background);
            ApplyTextStyle();
        }

        if (_editor is not null && _vm.IsEditingExistingFreeText)
            row.Children.Add(Glyph("M3 5h10M6 5V3h4v2M5 5l.7 9h4.6L11 5", loc["Annotate.Pending.Delete"], () => { _editor.Text = string.Empty; _ = CommitAsync(); }, null));
        row.Children.Add(Glyph("M3 8l3.5 3.5L13 4", loc["Annotate.Pending.Apply"], () => _ = CommitAsync(), accent));
        row.Children.Add(Glyph("M4 4l8 8 M12 4l-8 8", loc["Annotate.Pending.Cancel"], Cancel, null));

        var bar = new Border { Padding = new Thickness(4), Child = row };
        bar.Classes.Add("floating");
        return bar;
    }

    /// <summary>A small muted caption in front of a field, so the bare numbers say what they are (tooltips stay).</summary>
    private static StackPanel Labelled(string caption, Control field)
    {
        var label = new TextBlock { Text = caption, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = Resource("RibbonCaptionBrush") ?? Brushes.Gray };
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { label, field } };
    }

    private static Button Glyph(string path, string tip, Action onClick, IBrush? stroke)
    {
        var icon = new Avalonia.Controls.Shapes.Path { Data = StreamGeometry.Parse(path), Width = 14, Height = 14, StrokeThickness = 1.8, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, Stretch = Stretch.Uniform };
        icon.Classes.Add("glyph");
        if (stroke is not null) icon.Stroke = stroke;
        var btn = new Button { Content = icon };
        btn.Classes.Add("fw");
        ToolTip.SetTip(btn, tip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    /// <summary>Toolbar above the box (below it when the box touches the top of the page), kept inside the page width.</summary>
    private void PlaceToolbar()
    {
        var (l, t) = (Canvas.GetLeft(this), Canvas.GetTop(this));
        var top = t - ToolbarHeight - ToolbarGap;
        if (top < 0) top = t + Height + ToolbarGap;
        _toolbar.Measure(Size.Infinity);
        var width = _toolbar.Bounds.Width > 0 ? _toolbar.Bounds.Width : _toolbar.DesiredSize.Width;
        Canvas.SetLeft(_toolbar, Math.Max(0, Math.Min(l, _canvasW - width)));
        Canvas.SetTop(_toolbar, top);
    }

    // ── Keys ──────────────────────────────────────────────────────────────────

    private void HandleKey(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Cancel();
                break;
            case Key.Enter or Key.Return when !e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                e.Handled = true;
                _ = CommitAsync();
                break;
        }
    }

    // ── Move / resize ─────────────────────────────────────────────────────────

    private void WireMove(Control handle)
    {
        Point start = default, origin = default;
        var dragging = false;
        handle.PointerPressed += (_, e) =>
        {
            if (e.Handled || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            if (_editor is null) Focus();
            dragging = true;
            start = e.GetPosition(_canvas);
            origin = new Point(Canvas.GetLeft(this), Canvas.GetTop(this));
            e.Pointer.Capture(handle);
        };
        handle.PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            var d = e.GetPosition(_canvas) - start;
            Canvas.SetLeft(this, Math.Clamp(origin.X + d.X, 0, Math.Max(0, _canvasW - Width)));
            Canvas.SetTop(this, Math.Clamp(origin.Y + d.Y, 0, Math.Max(0, _canvasH - Height)));
            PlaceToolbar();
            e.Handled = true;
        };
        handle.PointerReleased += (_, e) =>
        {
            if (!dragging) return;
            dragging = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        };
    }

    private void WireResize(Control grip)
    {
        Point start = default;
        Size origin = default;
        var dragging = false;
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            dragging = true;
            start = e.GetPosition(_canvas);
            origin = new Size(Width, Height);
            e.Pointer.Capture(grip);
        };
        grip.PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            var d = e.GetPosition(_canvas) - start;
            var (l, t) = (Canvas.GetLeft(this), Canvas.GetTop(this));
            Width = Math.Clamp(origin.Width + d.X, MinSize, Math.Max(MinSize, _canvasW - l));
            Height = Math.Clamp(origin.Height + d.Y, MinSize, Math.Max(MinSize, _canvasH - t));
            PlaceToolbar();
            e.Handled = true;
        };
        grip.PointerReleased += (_, e) =>
        {
            if (!dragging) return;
            dragging = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        };
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static Color Parse(string hex, Color fallback) => Color.TryParse(hex, out var c) ? c : fallback;

    private static IBrush? Resource(string key) =>
        Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) ? value as IBrush : null;

    /// <summary>
    /// Draws free text the way the PDF does with a cell pitch (Arial, 3 pt padding, each glyph centred in its own cell)
    /// plus a faint cell grid. Purely visual: the TextBox below handles the input.
    /// </summary>
    private sealed class PitchOverlay : Control
    {
        private string _text = string.Empty;
        private double _fontPx, _pitchPx, _pad;
        private FontWeight _weight;
        private FontStyle _style;
        private IBrush _fg = Brushes.Black, _grid = Brushes.Transparent;

        static PitchOverlay() => AffectsRender<PitchOverlay>(BoundsProperty);

        public string Text { get => _text; set { _text = value; InvalidateVisual(); } }

        public void Configure(string text, double fontPx, double pitchPx, double pad, FontWeight weight, FontStyle style, IBrush fg, IBrush grid)
        {
            (_text, _fontPx, _pitchPx, _pad, _weight, _style, _fg, _grid) = (text, fontPx, pitchPx, pad, weight, style, fg, grid);
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (_pitchPx <= 0) return;
            using var clip = context.PushClip(new Rect(Bounds.Size));
            var pen = new Pen(_grid, 1);
            for (var x = _pad; x <= Bounds.Width; x += _pitchPx)
                context.DrawLine(pen, new Point(x, 0), new Point(x, Bounds.Height));

            var face = new Typeface(TextFamily, _style, _weight);
            var y = _pad;
            foreach (var line in _text.Replace("\r\n", "\n").Split('\n'))
            {
                var x = _pad;
                // Every line advances by the font's line height (like the PDF's font.GetHeight()), empty ones too.
                var lineHeight = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, _fontPx, _fg).Height;
                foreach (var rune in line.EnumerateRunes())
                {
                    var ft = new FormattedText(rune.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, _fontPx, _fg);
                    context.DrawText(ft, new Point(x + (_pitchPx - ft.WidthIncludingTrailingWhitespace) / 2, y));
                    x += _pitchPx;
                    if (x > Bounds.Width) break;
                }
                y += lineHeight;
                if (y > Bounds.Height) break;
            }
        }
    }
}

/// <summary>
/// Draws a review-markup model the way the PDF will show it: inside the pending box (<see cref="Frame"/> = the box as
/// first placed, stretched with the box), or, as a thin accent-coloured sketch, over the whole page while it is being drawn
/// (<see cref="Frame"/> null = the whole page). Coordinates are normalised page coordinates mapped from <see cref="Frame"/>
/// onto the bounds; along an axis where the frame has no extent (a straight line) they map at the page's scale.
/// </summary>
public sealed class MarkupShape : Control
{
    public static readonly StyledProperty<AnnotationInputModel?> ModelProperty =
        AvaloniaProperty.Register<MarkupShape, AnnotationInputModel?>(nameof(Model));

    public AnnotationInputModel? Model
    {
        get => GetValue(ModelProperty);
        set => SetValue(ModelProperty, value);
    }

    /// <summary>The normalised page rect shown by the bounds; null = the whole page.</summary>
    public PdfRect? Frame { get; init; }
    /// <summary>The page's size on screen, for a frame with no width or height.</summary>
    public Size CanvasSize { get; init; }
    /// <summary>Screen pixels per PDF point (line widths); 0 = a sketch, drawn thin in the accent colour.</summary>
    public double PointScale { get; init; }

    static MarkupShape() => AffectsRender<MarkupShape>(ModelProperty, BoundsProperty);

    private bool IsSketch => PointScale <= 0;

    public override void Render(DrawingContext context)
    {
        if (Model is not { } m || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var frame = Frame ?? new PdfRect(0, 0, 1, 1);
        var canvas = Frame is null ? Bounds.Size : CanvasSize;
        double Axis(double v, double start, double size, double bounds, double page) => size > 1e-9 ? (v - start) / size * bounds : (v - start) * page;
        Point Map(PdfPoint p) => new(Axis(p.X, frame.Left, frame.Width, Bounds.Width, canvas.Width), Axis(p.Y, frame.Top, frame.Height, Bounds.Height, canvas.Height));
        Rect MapRect(PdfRect r) => new(Map(new PdfPoint(r.Left, r.Top)), Map(new PdfPoint(r.Right, r.Bottom)));

        var accent = Application.Current is { } app && app.TryGetResource("RibbonAccentBrush", app.ActualThemeVariant, out var res) && res is ISolidColorBrush b
            ? b.Color : Colors.DodgerBlue;
        var color = IsSketch ? accent : Color.TryParse(m.ColorHex, out var c) ? c : Colors.Red;
        var brush = new SolidColorBrush(color, IsSketch ? 1 : Math.Clamp(m.Opacity, 0.05, 1));
        var width = IsSketch ? 1.5 : Math.Max(1, m.LineWidth * PointScale);
        var pen = new Pen(brush, width, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        IBrush? fill = !IsSketch && m.FillHex is { } fh && Color.TryParse(fh, out var fc) ? new SolidColorBrush(fc, Math.Clamp(m.Opacity, 0.05, 1)) : null;
        var strokes = m.Strokes?.Strokes ?? [];

        var shape = m.Tool.Shape();
        switch (shape)
        {
            case var t when t.IsTextMarkup():
                foreach (var q in strokes.Where(q => q.Count == 4))
                {
                    var box = new Rect(Map(q[0]), Map(q[3])).Normalize();
                    if (IsSketch) { context.FillRectangle(new SolidColorBrush(accent, 0.25), box); continue; }
                    var lw = Math.Max(1, box.Height / 14);
                    var linePen = new Pen(brush, lw);
                    if (t == AnnotationTool.StrikeOut) context.DrawLine(linePen, new Point(box.Left, box.Center.Y), new Point(box.Right, box.Center.Y));
                    else if (t == AnnotationTool.Underline) context.DrawLine(linePen, new Point(box.Left, box.Bottom - lw / 2), new Point(box.Right, box.Bottom - lw / 2));
                    else
                    {
                        var amp = Math.Max(1, box.Height / 10);
                        var zig = new StreamGeometry();
                        using (var g = zig.Open())
                        {
                            g.BeginFigure(new Point(box.Left, box.Bottom - lw / 2), false);
                            var up = true;
                            for (var x = box.Left + amp * 1.5; x < box.Right + amp * 0.75; x += amp * 1.5, up = !up)
                                g.LineTo(new Point(Math.Min(x, box.Right), box.Bottom - lw / 2 - (up ? amp : 0)));
                            g.EndFigure(false);
                        }
                        context.DrawGeometry(null, linePen, zig);
                    }
                }
                break;
            case AnnotationTool.Line or AnnotationTool.Arrow when strokes.Count > 0 && strokes[0].Count >= 2:
            {
                var (from, to) = (Map(strokes[0][0]), Map(strokes[0][^1]));
                context.DrawLine(pen, from, to);
                if (m.Tool == AnnotationTool.Arrow)
                {
                    var len = IsSketch ? 10 : Math.Max(8, m.LineWidth * 4) * PointScale;
                    var angle = Math.Atan2(to.Y - from.Y, to.X - from.X);
                    foreach (var side in new[] { -1, 1 })
                        context.DrawLine(pen, to, new Point(to.X - len * Math.Cos(angle + side * Math.PI / 6), to.Y - len * Math.Sin(angle + side * Math.PI / 6)));
                }
                if (m.Tool.IsMeasure()) // the end ticks of a dimension line
                {
                    var tick = IsSketch ? 8 : Math.Max(6, m.LineWidth * 4) * PointScale;
                    var length = Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2));
                    if (length > 0)
                    {
                        var n = new Vector(-(to.Y - from.Y), to.X - from.X) / length * tick / 2;
                        context.DrawLine(pen, from - n, from + n);
                        context.DrawLine(pen, to - n, to + n);
                    }
                }
                break;
            }
            case AnnotationTool.Polygon or AnnotationTool.Polyline or AnnotationTool.Ink:
                foreach (var stroke in strokes)
                {
                    var path = new StreamGeometry();
                    using (var g = path.Open())
                    {
                        var closed = shape == AnnotationTool.Polygon && stroke.Count > 2;
                        g.BeginFigure(Map(stroke[0]), closed && fill is not null);
                        foreach (var p in stroke.Skip(1)) g.LineTo(Map(p));
                        if (stroke.Count == 1) g.LineTo(Map(stroke[0])); // a dot
                        g.EndFigure(closed);
                    }
                    context.DrawGeometry(fill, pen, path);
                }
                break;
            case AnnotationTool.Ellipse:
            {
                var box = MapRect(m.Rect).Normalize().Deflate(IsSketch ? 0 : width / 2);
                context.DrawEllipse(fill, pen, box.Center, Math.Max(0, box.Width / 2), Math.Max(0, box.Height / 2));
                break;
            }
            case AnnotationTool.Stamp:
                DrawStamp(context, MapRect(m.Rect).Normalize(), m, brush);
                break;
        }

        if (m.Tool.IsMeasure() && strokes.Count > 0 && strokes[0].Count >= 2)
        {
            // The measured value beside the shape, as the PDF will show it. While drawing it comes with the sketch; in
            // the pending box it follows the box as it is resized (the scale is in PDF points, the drawing in pixels).
            var px = strokes[0].Select(p => { var at = Map(p); return (at.X, at.Y); }).ToList();
            var label = IsSketch || m.Measure is null
                ? m.Text
                : m.Measure.Describe(m.Tool, px.Select(p => (p.X / PointScale, p.Y / PointScale)).ToList());
            if (label.Length > 0)
            {
                var size = IsSketch ? 13 : Math.Max(8, 9 * PointScale);
                var text = new FormattedText(label, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface(StampFamily, FontStyle.Normal, FontWeight.Bold), size, brush);
                var (cx, cy) = MeasureGeometry.LabelCentre(shape == AnnotationTool.Polygon, px, text.Width, size, width / 2 + 2 * Math.Max(1, PointScale));
                context.DrawText(text, new Point(cx - text.Width / 2, cy - text.Height / 2));
            }
        }
    }

    private static readonly FontFamily StampFamily = new("Arial, Liberation Sans, Helvetica, sans-serif");

    /// <summary>Rounded frame, label and optional second line, laid out like the PDF appearance.</summary>
    private static void DrawStamp(DrawingContext context, Rect box, AnnotationInputModel m, IBrush brush)
    {
        if (box.Width <= 2 || box.Height <= 2) return;
        var border = Math.Clamp(Math.Min(box.Width, box.Height) * 0.06, 1, 4);
        var radius = Math.Min(box.Width, box.Height) * 0.18;
        context.DrawRectangle(null, new Pen(brush, border), box.Deflate(border / 2), radius, radius);
        var face = new Typeface(StampFamily, FontStyle.Normal, FontWeight.Bold);
        FormattedText Text(string s, double size) => new(s, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, Math.Max(1, size), brush);
        double innerW = Math.Max(1, box.Width - 2 * (border + box.Height * 0.2)), innerH = Math.Max(1, box.Height - 2 * (border + box.Height * 0.08));
        var main = Text(m.Text, 100);
        var hasSub = !string.IsNullOrWhiteSpace(m.Subtitle);
        var s1 = Math.Min(innerH * (hasSub ? 0.55 : 0.9) / 0.72, innerW / Math.Max(0.01, main.WidthIncludingTrailingWhitespace / 100));
        var first = Text(m.Text, s1);
        if (!hasSub)
        {
            context.DrawText(first, new Point(box.Center.X - first.WidthIncludingTrailingWhitespace / 2, box.Center.Y - first.Height / 2));
            return;
        }
        var sub = Text(m.Subtitle!, 100);
        var s2 = Math.Min(Math.Min(innerH * 0.30 / 0.72, innerW / Math.Max(0.01, sub.WidthIncludingTrailingWhitespace / 100)), s1 * 0.6);
        var second = Text(m.Subtitle!, s2);
        var top = box.Center.Y - (first.Height + second.Height) / 2;
        context.DrawText(first, new Point(box.Center.X - first.WidthIncludingTrailingWhitespace / 2, top));
        context.DrawText(second, new Point(box.Center.X - second.WidthIncludingTrailingWhitespace / 2, top + first.Height));
    }
}
