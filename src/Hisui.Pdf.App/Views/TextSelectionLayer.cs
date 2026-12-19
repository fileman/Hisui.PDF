using System.ComponentModel;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// Selectable text over a page (normal viewing only): drag to select words in reading order, double-click picks a
/// word, Ctrl+C / right-click copies the selection.
/// </summary>
public sealed class TextSelectionLayer : Canvas
{
    public static readonly StyledProperty<PageItemViewModel?> PageProperty =
        AvaloniaProperty.Register<TextSelectionLayer, PageItemViewModel?>(nameof(Page));

    public PageItemViewModel? Page
    {
        get => GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    private static readonly IBrush SelectionFill = new SolidColorBrush(Color.FromArgb(0x55, 0x0F, 0x6E, 0x56));
    private MainViewModel? _vm;
    private PageItemViewModel? _subscribed;
    private int _anchor = -1, _caret = -1;
    private bool _dragging;

    public TextSelectionLayer()
    {
        Background = Brushes.Transparent;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        ContextMenu = new ContextMenu();
        ContextMenu.Opening += (_, _) => BuildMenu();
    }

    /// <summary>Right-click menu: copy / select all text, mark or look up the selection, capture an area, rotate. Built on open so it reflects the selection.</summary>
    private void BuildMenu()
    {
        if (ContextMenu is not { } menu) return;
        var loc = Localizer.Instance;
        menu.Items.Clear();

        var copy = new MenuItem
        {
            Header = loc["Text.Copy"], InputGesture = new KeyGesture(Key.C, KeyModifiers.Control),
            IsEnabled = SelectedText().Length > 0,
        };
        copy.Click += async (_, _) => await CopyAsync();
        var all = new MenuItem
        {
            Header = loc["Text.SelectAll"], InputGesture = new KeyGesture(Key.A, KeyModifiers.Control),
            IsEnabled = Words.Count > 0,
        };
        all.Click += (_, _) => SelectAll();
        menu.Items.Add(copy);
        menu.Items.Add(all);
        // A comment on the selected text (#85): a note beside the selection's first line, with the text quoted.
        var comment = new MenuItem
        {
            Header = loc["Text.AddComment"],
            IsEnabled = SelectedText().Length > 0 && _vm is not null && Page is not null && _vm.CanAddComment,
        };
        comment.Click += async (_, _) => await AddCommentAsync();
        menu.Items.Add(comment);

        // Mark the selection in one step, in the tool's current look, and look it up in the document.
        var hasSelection = SelectedText().Length > 0 && _vm is not null && Page is not null;
        menu.Items.Add(new Separator());
        foreach (var (key, tool) in new[] { ("Text.Highlight", AnnotationTool.Highlight), ("Text.Underline", AnnotationTool.Underline), ("Text.StrikeOut", AnnotationTool.StrikeOut) })
        {
            var mark = new MenuItem { Header = loc[key], IsEnabled = hasSelection };
            mark.Click += async (_, _) => await MarkAsync(tool);
            menu.Items.Add(mark);
        }
        var find = new MenuItem { Header = loc["Text.Find"], IsEnabled = hasSelection };
        find.Click += async (_, _) => { if (_vm is { } v) await v.FindTextAsync(SelectedText()); };
        menu.Items.Add(find);
        menu.Items.Add(new Separator());

        var capture = new MenuItem
        {
            Header = loc["Tool.CaptureArea"], InputGesture = new KeyGesture(Key.C, KeyModifiers.Control | KeyModifiers.Shift),
        };
        capture.Click += (_, _) => { if (_vm is not null) _vm.ActiveTool = AnnotationTool.CaptureArea; };
        menu.Items.Add(capture);

        if (_vm is { } vm)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = loc["Cmd.RotateRight"], Command = vm.RotateRightCommand, InputGesture = new KeyGesture(Key.R, KeyModifiers.Control) });
            menu.Items.Add(new MenuItem { Header = loc["Cmd.RotateLeft"], Command = vm.RotateLeftCommand, InputGesture = new KeyGesture(Key.R, KeyModifiers.Control | KeyModifiers.Shift) });
        }
    }

    private void SelectAll()
    {
        if (Words.Count == 0) return;
        (_anchor, _caret) = (0, Words.Count - 1);
        Redraw();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _vm = this.FindAncestorOfType<DocumentView>()?.DataContext as MainViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmChanged;
        Subscribe(Page);
        UpdateInteractive();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        Subscribe(null);
        _vm = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PageProperty) { Subscribe(Page); ClearSelection(); }
        else if (change.Property == BoundsProperty) Redraw();
    }

    private void Subscribe(PageItemViewModel? page)
    {
        if (_subscribed is not null) _subscribed.PropertyChanged -= OnPageChanged;
        _subscribed = page;
        if (page is not null) page.PropertyChanged += OnPageChanged;
    }

    private void OnPageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PageItemViewModel.Words)) ClearSelection();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsAnnotationActive) or nameof(MainViewModel.IsFormLayoutMode) or nameof(MainViewModel.IsCommentsPanel))
            UpdateInteractive();
    }

    private void UpdateInteractive()
    {
        IsHitTestVisible = _vm is { IsAnnotationActive: false, IsFormLayoutMode: false, IsCommentsPanel: false };
        if (!IsHitTestVisible) ClearSelection();
    }

    private IReadOnlyList<TextWord> Words => Page?.Words ?? [];

    private void ClearSelection()
    {
        _anchor = _caret = -1;
        _dragging = false;
        Redraw();
    }

    /// <summary>Index of the word under the point, or the nearest one (so dragging through gaps keeps selecting).</summary>
    private int WordAt(Point p)
    {
        var words = Words;
        if (words.Count == 0 || Bounds.Width <= 0 || Bounds.Height <= 0) return -1;
        var (nx, ny) = (p.X / Bounds.Width, p.Y / Bounds.Height);
        int best = -1;
        var bestDist = double.MaxValue;
        for (var i = 0; i < words.Count; i++)
        {
            var b = words[i].BoundingBox;
            var dx = nx < b.Left ? b.Left - nx : nx > b.Right ? nx - b.Right : 0;
            var dy = ny < b.Top ? b.Top - ny : ny > b.Bottom ? ny - b.Bottom : 0;
            // Vertical distance dominates so the pointer stays on its own line.
            var d = dy * 4 + dx;
            if (d < bestDist) { bestDist = d; best = i; }
        }
        return best;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var pt = e.GetCurrentPoint(this);
        if (!pt.Properties.IsLeftButtonPressed) return;
        var i = WordAt(pt.Position);
        _anchor = _caret = i;
        _dragging = i >= 0;
        if (e.ClickCount == 2 && i >= 0) _dragging = false; // double-click: just that word
        Redraw();
        if (_dragging) e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        var i = WordAt(e.GetPosition(this));
        if (i < 0 || i == _caret) return;
        _caret = i;
        Redraw();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.C && SelectedText().Length > 0)
        {
            e.Handled = true;
            await CopyAsync();
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.A && Words.Count > 0)
        {
            e.Handled = true;
            SelectAll();
        }
        else if (e.Key == Key.Escape) ClearSelection();
    }

    private async Task CopyAsync()
    {
        var text = SelectedText();
        if (text.Length > 0 && TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
    }

    private async Task MarkAsync(AnnotationTool tool)
    {
        if (_vm is not { } vm || Page is not { } page || Range() is not { } range) return;
        if (await vm.MarkSelectedTextAsync(page, tool, Words, range.From, range.To)) ClearSelection();
    }

    private async Task AddCommentAsync()
    {
        if (_vm is not { } vm || Page is not { } page || Range() is not { } range) return;
        // The note goes beside the whole line the selection starts on (the service puts it after the line's end, centred
        // on it): placed at the selection's own end it covered the rest of the line.
        if (await vm.AddCommentWithPromptAsync(page, LineOf(Words, range.From, Bounds.Width > 0 ? Bounds.Height / Bounds.Width : Math.Sqrt(2)), SelectedText())) ClearSelection();
    }

    /// <summary>The box of the text line word <paramref name="index"/> is on: the words before and after it in reading
    /// order while they stay on its line, stopping at a gap wider than a few letters (the next column).</summary>
    /// <param name="aspect">Page height over width: turns the line's normalised height into normalised width.</param>
    public static PdfRect LineOf(IReadOnlyList<TextWord> words, int index, double aspect)
    {
        var line = words[index].BoundingBox;
        var height = Math.Max(line.Height, 1e-6);
        var em = height * aspect;   // the line's height across the page
        var maxGap = em * 3;        // wider than this between words is a column gutter, not a space
        bool OnLine(PdfRect b) => Math.Abs((b.Top + b.Bottom) / 2 - (line.Top + line.Bottom) / 2) < height / 2;

        for (var i = index + 1; i < words.Count; i++)
        {
            var b = words[i].BoundingBox;
            if (!words[i].IsHorizontal || !OnLine(b) || b.Left < line.Right - em || b.Left - line.Right > maxGap) break;
            line = new PdfRect(line.Left, Math.Min(line.Top, b.Top), Math.Max(line.Right, b.Right), Math.Max(line.Bottom, b.Bottom));
        }
        for (var i = index - 1; i >= 0; i--)
        {
            var b = words[i].BoundingBox;
            if (!words[i].IsHorizontal || !OnLine(b) || b.Right > line.Left + em || line.Left - b.Right > maxGap) break;
            line = new PdfRect(Math.Min(line.Left, b.Left), Math.Min(line.Top, b.Top), line.Right, Math.Max(line.Bottom, b.Bottom));
        }
        return line;
    }

    private (int From, int To)? Range()
    {
        var count = Words.Count;
        if (_anchor < 0 || _caret < 0 || _anchor >= count || _caret >= count) return null;
        return (Math.Min(_anchor, _caret), Math.Max(_anchor, _caret));
    }

    private string SelectedText()
    {
        if (Range() is not { } range) return "";
        var (lo, hi) = range;
        var words = Words;
        var sb = new StringBuilder();
        for (var i = lo; i <= hi; i++)
        {
            if (i > lo)
            {
                var (prev, cur) = (words[i - 1].BoundingBox, words[i].BoundingBox);
                // New line when the word starts below the previous word's vertical middle band.
                sb.Append(cur.Top >= (prev.Top + prev.Bottom) / 2 && cur.Left < prev.Right ? '\n' : ' ');
            }
            sb.Append(words[i].Text);
        }
        return sb.ToString();
    }

    private void Redraw()
    {
        Children.Clear();
        if (Range() is not { } range) return;
        var (lo, hi) = range;
        var (w, h) = (Bounds.Width, Bounds.Height);
        if (w <= 0 || h <= 0) return;
        var words = Words;
        for (var i = lo; i <= hi; i++)
        {
            var b = words[i].BoundingBox;
            var rect = new Border
            {
                Background = SelectionFill,
                IsHitTestVisible = false,
                Width = Math.Max(1, b.Width * w),
                Height = Math.Max(1, b.Height * h),
            };
            SetLeft(rect, b.Left * w);
            SetTop(rect, b.Top * h);
            Children.Add(rect);
        }
    }
}
