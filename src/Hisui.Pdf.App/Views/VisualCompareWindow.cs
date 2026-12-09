using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Hisui.Pdf.App.Imaging;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// A comparison result: the list of differences (changed, inserted, deleted, size changed) with previous/next (also F3 /
/// Shift+F3), the older and newer page side by side with the changed areas outlined (toggle), one zoom and one scroll
/// position for both, the word changes of the selected page, and "save report". Pages render off the UI thread; only the
/// selected pair's images are kept.
/// </summary>
internal sealed class VisualCompareWindow : Window
{
    private const double DipsPerPoint = 96.0 / 72.0;
    private static readonly IBrush RegionFill = new SolidColorBrush(Color.FromArgb(60, 230, 30, 30));
    private static readonly IBrush RegionStroke = new SolidColorBrush(Color.FromArgb(230, 210, 20, 20));

    private readonly VisualComparisonViewModel _model;
    private readonly ListBox _list;
    private readonly Side _olderSide;
    private readonly Side _newerSide;
    private readonly TextBox _details;
    private readonly TextBlock _status;
    private readonly TextBlock _zoomLabel;
    private readonly CheckBox _highlights;
    private readonly Button _save;
    private readonly Button _cancelSave;

    private PageComparison? _shown;
    private CancellationTokenSource? _renderCts;
    private CancellationTokenSource? _saveCts;

    /// <summary>Renders and report saves started here that may still read the compared documents.</summary>
    private readonly List<Task> _inFlight = [];
    private double _zoom = 1; // of DipsPerPoint
    private bool _fit = true;
    private bool _syncing;

    public VisualCompareWindow(VisualComparisonViewModel model)
    {
        _model = model;
        var loc = Localizer.Instance;
        Title = model.Title;
        Width = 1280;
        Height = 840;
        MinWidth = 720;
        MinHeight = 480;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, $Default");
        this.Bind(BackgroundProperty, this.GetResourceObservable("RibbonBarBrush"));

        _list = new ListBox
        {
            ItemsSource = model.Differences.Select(model.Caption).ToList(), MinWidth = 260,
            // A caption longer than the column is cut: the tooltip carries the full text.
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((caption, _) =>
            {
                var text = new TextBlock { Text = caption, TextTrimming = TextTrimming.CharacterEllipsis };
                ToolTip.SetTip(text, caption);
                return text;
            }),
        };
        _list.SelectionChanged += (_, _) => ShowSelected();

        _olderSide = new Side(model.OlderLabel + " — " + model.OlderName, model.NotInOlder);
        _newerSide = new Side(model.NewerLabel + " — " + model.NewerName, model.NotInNewer);
        _olderSide.Scroll.ScrollChanged += (_, _) => SyncScroll(_olderSide, _newerSide);
        _newerSide.Scroll.ScrollChanged += (_, _) => SyncScroll(_newerSide, _olderSide);
        _olderSide.Scroll.SizeChanged += (_, _) => { if (_fit) Relayout(); };

        _details = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 92, FontSize = 12,
            Margin = new Thickness(0, 8, 0, 0),
        };
        _status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(8, 0) };
        _zoomLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MinWidth = 44, TextAlignment = TextAlignment.Center };
        _highlights = new CheckBox { Content = loc["Compare.Highlights"], IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
        _highlights.IsCheckedChanged += (_, _) => { _olderSide.Overlay.IsVisible = _newerSide.Overlay.IsVisible = _highlights.IsChecked == true; };

        var previous = ToolButton(loc["Compare.Previous"], () => Move(-1));
        var next = ToolButton(loc["Compare.Next"], () => Move(1));
        var zoomOut = ToolButton("−", () => Zoom(1 / 1.25));
        var zoomIn = ToolButton("+", () => Zoom(1.25));
        var fit = ToolButton(loc["Compare.Fit"], () => { _fit = true; Relayout(); });
        _save = ToolButton(loc["Compare.SaveReport"], () => _ = SaveReportAsync());
        _cancelSave = ToolButton(loc["Dialog.Cancel"], () => _saveCts?.Cancel());
        _cancelSave.IsVisible = false;
        var close = ToolButton(loc["Dialog.Close"], Close);

        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = true };
        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { previous, next, Gap(), _highlights, Gap(), zoomOut, _zoomLabel, zoomIn, fit, Gap(), _save, _cancelSave },
        };
        DockPanel.SetDock(left, Dock.Left);
        DockPanel.SetDock(close, Dock.Right);
        toolbar.Children.Add(left);
        toolbar.Children.Add(close);
        toolbar.Children.Add(_status);

        var summary = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 8) };
        foreach (var line in model.SummaryLines) summary.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap });

        var pages = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*") };
        pages.Children.Add(_olderSide.Root);
        Grid.SetColumn(_newerSide.Root, 2);
        pages.Children.Add(_newerSide.Root);

        var right = new DockPanel();
        DockPanel.SetDock(_details, Dock.Bottom);
        right.Children.Add(_details);
        right.Children.Add(pages);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("300,8,*") };
        body.Children.Add(_list);
        Grid.SetColumn(right, 2);
        body.Children.Add(right);

        DockPanel.SetDock(summary, Dock.Top);
        DockPanel.SetDock(toolbar, Dock.Top);
        Content = new DockPanel { Margin = new Thickness(16), Children = { summary, toolbar, body } };

        KeyDown += OnKeyDown;
        Opened += (_, _) => { if (model.Differences.Count > 0) _list.SelectedIndex = 0; };
        Closing += (_, _) =>
        {
            _renderCts?.Cancel();
            _saveCts?.Cancel();
        };
        Closed += (_, _) =>
        {
            _olderSide.SetImage(null);
            _newerSide.SetImage(null);
        };
        UpdateZoomLabel();
    }

    private static Control Gap() => new Border { Width = 10 };

    private static Button ToolButton(string text, Action click)
    {
        var button = new Button { Content = text, Padding = new Thickness(10, 4), VerticalAlignment = VerticalAlignment.Center };
        button.Click += (_, _) => click();
        return button;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.F3:
                Move(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
                e.Handled = true;
                break;
            case Key.Escape when _saveCts is null:
                Close();
                e.Handled = true;
                break;
        }
    }

    private void Move(int step)
    {
        var count = _model.Differences.Count;
        if (count == 0) return;
        _list.SelectedIndex = Math.Clamp((_list.SelectedIndex < 0 ? (step > 0 ? -1 : count) : _list.SelectedIndex) + step, 0, count - 1);
        _list.ScrollIntoView(_list.SelectedIndex);
    }

    private void Zoom(double factor)
    {
        _fit = false;
        _zoom = Math.Clamp(_zoom * factor, 0.2, 5);
        Relayout();
    }

    private void UpdateZoomLabel() => _zoomLabel.Text = $"{Math.Round(_zoom * 100)}%";

    private void SyncScroll(Side from, Side to)
    {
        if (_syncing) return;
        _syncing = true;
        try { to.Scroll.Offset = from.Scroll.Offset; }
        finally { _syncing = false; }
    }

    /// <summary>Shows the selected difference: details at once, the two page images when rendered (a newer selection
    /// cancels an older render).</summary>
    private async void ShowSelected()
    {
        if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _model.Differences.Count) return;
        var d = _model.Differences[_list.SelectedIndex];
        _shown = d;
        _details.Text = string.Join(Environment.NewLine, _model.Details(d));
        _olderSide.SetPage(d.OlderSize, d.OlderIndex is null);
        _newerSide.SetPage(d.NewerSize, d.NewerIndex is null);
        _olderSide.SetRegions(d.OlderIndex is null ? [] : d.Regions);
        _newerSide.SetRegions(d.NewerIndex is null ? [] : d.Regions);
        Relayout();

        _renderCts?.Cancel();
        var cts = _renderCts = new CancellationTokenSource();
        try
        {
            var (older, newer) = await Track(_model.RenderAsync(d, cts.Token));
            var (olderBitmap, newerBitmap) = await Task.Run(() =>
                (older is null ? null : BitmapConversions.ToFrozenBitmap(older), newer is null ? null : BitmapConversions.ToFrozenBitmap(newer)), cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_shown, d))
            {
                olderBitmap?.Dispose();
                newerBitmap?.Dispose();
                return;
            }
            _olderSide.SetImage(olderBitmap);
            _newerSide.SetImage(newerBitmap);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _status.Text = Localizer.Instance.Format("Status.Error", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_renderCts, cts)) _renderCts = null;
            cts.Dispose();
        }
    }

    private T Track<T>(T task) where T : Task
    {
        _inFlight.RemoveAll(t => t.IsCompleted);
        _inFlight.Add(task);
        return task;
    }

    /// <summary>Completes once no render or save started by this window is still running (closing cancels them). The caller
    /// awaits it before releasing the compared documents, so a cancelled call can't open (and pin) a released buffer
    /// again.</summary>
    public async Task WhenIdleAsync()
    {
        try
        {
            await Task.WhenAll(_inFlight);
        }
        catch (Exception)
        {
            // Cancelled or failed: already shown (or moot) when it happened; only the end matters here.
        }
    }

    /// <summary>Sizes both sides on the pair's union box at the current zoom (or the zoom that fits the width).</summary>
    private void Relayout()
    {
        if (_shown is not { } d) { UpdateZoomLabel(); return; }
        var unionW = Math.Max(d.OlderSize?.Width ?? 0, d.NewerSize?.Width ?? 0);
        var unionH = Math.Max(d.OlderSize?.Height ?? 0, d.NewerSize?.Height ?? 0);
        if (!(unionW > 0 && unionH > 0)) (unionW, unionH) = (595, 842);
        if (_fit && _olderSide.Scroll.Bounds.Width > 40)
            _zoom = Math.Clamp((_olderSide.Scroll.Bounds.Width - 24) / (unionW * DipsPerPoint), 0.2, 5);
        var scale = _zoom * DipsPerPoint;
        _olderSide.Arrange(unionW, unionH, scale);
        _newerSide.Arrange(unionW, unionH, scale);
        UpdateZoomLabel();
    }

    private async Task SaveReportAsync()
    {
        if (_saveCts is not null) return;
        var loc = Localizer.Instance;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = loc["Compare.SaveReport"],
            SuggestedFileName = _model.ReportFileName,
            DefaultExtension = "pdf",
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(loc["Picker.PdfType"]) { Patterns = ["*.pdf"] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;

        using var cts = _saveCts = new CancellationTokenSource();
        _save.IsEnabled = false;
        _cancelSave.IsVisible = true;
        var total = _model.ReportPages;
        _status.Text = loc.Format("Compare.Report.Saving", 0, total);
        var progress = new Progress<int>(done => { if (_saveCts is not null) _status.Text = loc.Format("Compare.Report.Saving", done, total); });
        try
        {
            await Track(_model.SaveReportAsync(path, progress, cts.Token));
            _status.Text = loc.Format("Compare.Report.Saved", System.IO.Path.GetFileName(path));
        }
        catch (OperationCanceledException)
        {
            _status.Text = loc["Status.Canceled"];
        }
        catch (Exception ex)
        {
            _status.Text = loc.Format("Status.Error", ex.Message);
        }
        finally
        {
            _saveCts = null;
            _save.IsEnabled = true;
            _cancelSave.IsVisible = false;
        }
    }

    /// <summary>One page of the pair: caption, scrollable canvas with the page image on the union box, outlines over it.</summary>
    private sealed class Side
    {
        private readonly Canvas _canvas = new() { ClipToBounds = true };
        private readonly Image _image = new() { Stretch = Stretch.Fill };
        private readonly Border _paper = new() { Background = Brushes.White, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(0.5) };
        private readonly TextBlock _missing;
        private IReadOnlyList<DiffRegion> _regions = [];
        private PdfPageSize? _size;
        private Bitmap? _bitmap;

        public Side(string caption, string missing)
        {
            _missing = new TextBlock { Text = missing, Foreground = Brushes.Gray, IsVisible = false };
            _canvas.Children.Add(_paper);
            _canvas.Children.Add(_image);
            _canvas.Children.Add(Overlay);
            _canvas.Children.Add(_missing);
            Scroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = new Border { Padding = new Thickness(8), Child = _canvas },
            };
            var header = new TextBlock { Text = caption, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4), TextTrimming = TextTrimming.CharacterEllipsis };
            DockPanel.SetDock(header, Dock.Top);
            Root = new DockPanel { Children = { header, Scroll } };
        }

        public DockPanel Root { get; }
        public ScrollViewer Scroll { get; }
        public Canvas Overlay { get; } = new();

        public void SetPage(PdfPageSize? size, bool missing)
        {
            _size = missing ? null : size;
            _missing.IsVisible = missing;
            _paper.IsVisible = !missing;
            SetImage(null);
        }

        public void SetRegions(IReadOnlyList<DiffRegion> regions) => _regions = regions;

        public void SetImage(Bitmap? bitmap)
        {
            var old = _bitmap;
            _bitmap = bitmap;
            _image.Source = bitmap;
            old?.Dispose();
        }

        public void Arrange(double unionW, double unionH, double scale)
        {
            _canvas.Width = unionW * scale;
            _canvas.Height = unionH * scale;
            var (w, h) = _size is { } s ? (s.Width * scale, s.Height * scale) : (0.0, 0.0);
            _paper.Width = _image.Width = w;
            _paper.Height = _image.Height = h;
            Canvas.SetLeft(_missing, 12);
            Canvas.SetTop(_missing, 12);

            Overlay.Children.Clear();
            foreach (var r in _regions)
            {
                var box = new Rectangle
                {
                    Width = Math.Max(2, r.Width * scale), Height = Math.Max(2, r.Height * scale),
                    Fill = RegionFill, Stroke = RegionStroke, StrokeThickness = 1.5,
                };
                Canvas.SetLeft(box, r.Left * scale);
                Canvas.SetTop(box, r.Top * scale);
                Overlay.Children.Add(box);
            }
        }
    }
}
