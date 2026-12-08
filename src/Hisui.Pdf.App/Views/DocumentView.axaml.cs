using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Reactive;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Shapes = Avalonia.Controls.Shapes;

namespace Hisui.Pdf.App.Views;

public partial class DocumentView : UserControl
{
    private Canvas? _annotCanvas;
    private PendingAnnotationBox? _pendingBox;
    private readonly ISignatureService _signatures;
    private readonly IPrintService _print;
    private readonly IPdfRenderer _renderer;
    private readonly IUpdateService _updates;
    private readonly ISettingsService _settings;

    public DocumentView(MainViewModel viewModel, ISignatureService signatures, IPrintService print, IPdfRenderer renderer,
        IUpdateService updates, ISettingsService settings)
    {
        InitializeComponent();
        DataContext = viewModel;
        _signatures = signatures;
        _print = print;
        _renderer = renderer;
        _updates = updates;
        _settings = settings;

        // Lets the view model prompt for a password when opening an encrypted PDF.
        viewModel.RequestPasswordAsync = async () =>
        {
            var dialog = new PasswordDialog("Password.EnterPrompt");
            return await dialog.ShowDialog<bool>(Owner) ? dialog.Password : null;
        };

        viewModel.ShowFieldPropertiesDialog = (props, count) => FieldPropertiesDialog.ShowAsync(Owner, props, count);
        viewModel.PromptTextAsync = async (title, initial, multiline) =>
        {
            var dialog = new FormDialog(title);
            var box = dialog.Add(null, multiline
                ? new TextBox { Text = initial, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Height = 120 }
                : new TextBox { Text = initial });
            if (!multiline) box.SelectAll();
            dialog.Opened += (_, _) => box.Focus();
            return await dialog.ShowAsync(Owner) ? box.Text ?? "" : null;
        };
        viewModel.PromptLinkAsync = () => NavigationDialogs.PromptLinkAsync(Owner);
        viewModel.PromptHeaderFooterAsync = () => NavigationDialogs.PromptHeaderFooterAsync(Owner);
        viewModel.ShowReportAsync = (title, text) => NavigationDialogs.ShowReportAsync(Owner, title, text);
        viewModel.PromptRedactionPatternsAsync = () => NavigationDialogs.PromptRedactionPatternsAsync(Owner);
        viewModel.PromptProfileAsync = (initial, title, check) => ConformanceDialog.ShowAsync(Owner, initial, title, check);
        viewModel.PromptSignatureAsync = invisible => ToolDialogs.PromptSignatureAsync(Owner, _signatures, invisible);
        viewModel.PromptOcrLanguagesAsync = (store, current) => ToolDialogs.PromptOcrLanguagesAsync(Owner, store, current);
        viewModel.PromptBatchAsync = () => ToolDialogs.PromptBatchAsync(Owner);
        viewModel.ChooseAsync = (message, choices) => FormDialog.ChooseAsync(Owner, "Hisui PDF", message, choices);
        viewModel.PromptCropAsync = prompt => PageToolDialogs.CropAsync(Owner, prompt);
        viewModel.PromptPageLabelsAsync = prompt => PageToolDialogs.PageLabelsAsync(Owner, prompt);
        viewModel.PromptPagePositionAsync = prompt => PageToolDialogs.PagePositionAsync(Owner, prompt);
        viewModel.PromptReplaceAsync = prompt => PageToolDialogs.ReplaceAsync(Owner, prompt);
        viewModel.PickSignatureImageAsync = async () =>
        {
            var picker = new SignatureManagerDialog(_signatures);
            return await picker.ShowDialog<bool>(Owner) ? picker.SelectedImage : null;
        };

        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
        DragDrop.SetAllowDrop(this, true);

        // Keyboard shortcuts that target the view (not a VM command): print dialog, find, match nav, clear.
        KeyDown += OnWindowKeyDown;

        // Collapse/restore the side-panel columns with the VM flags.
        viewModel.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.IsToolPanelOpen) or nameof(MainViewModel.IsThumbnailPanelOpen):
                    ApplyPanelLayout();
                    break;
                case nameof(MainViewModel.SelectedPage) when !_followingScroll:
                    ScrollToSelectedPage();
                    break;
                case nameof(MainViewModel.ShowContinuousPages) or nameof(MainViewModel.ZoomLevel):
                    Avalonia.Threading.Dispatcher.UIThread.Post(ScrollToSelectedPage, Avalonia.Threading.DispatcherPriority.Loaded);
                    break;
                case nameof(MainViewModel.PreviewImage): // a cache invalidation re-rendered the page: refresh the stack too
                    QueueContinuousUpdate(select: false);
                    break;
                case nameof(MainViewModel.PreviewDisplayHeight):
                    ApplyPendingEdge();
                    break;
            }
        };
        ApplyPanelLayout();

        // The recent list is shared by every tab and window: re-read it whenever this tab comes into view.
        AttachedToVisualTree += (_, _) => viewModel.RefreshRecentFiles();

        // Wire annotation canvas pointer events after layout is complete.
        Loaded += OnLoaded;
    }

    private Window Owner => (Window)TopLevel.GetTopLevel(this)!;

    // Item height: 130 thumbnail + 6 gap + ~16 label + 10 padding + 4 selection border.
    private const double ThumbItemHeight = 166;

    private void UpdateThumbLayout()
    {
        if (DataContext is not MainViewModel vm || this.FindControl<ListBox>("ThumbList") is not { } list) return;
        if (list.ItemsPanelRoot is not WrapPanel wrap || list.Bounds.Width <= 0) return;

        var fits = vm.Pages.Count * ThumbItemHeight <= list.Bounds.Height;
        wrap.ItemWidth = Math.Floor(list.Bounds.Width / (fits ? 1 : 2));
    }

    // BodyGrid columns: 0 rail | 1 tool panel | 2 thumbnails | 3 splitter | 4 preview.
    private void ApplyPanelLayout()
    {
        if (DataContext is not MainViewModel vm) return;
        var cols = BodyGrid.ColumnDefinitions;
        cols[1].Width = new GridLength(vm.IsToolPanelOpen ? 220 : 0);
        cols[2].MinWidth = vm.IsThumbnailPanelOpen ? 200 : 0;
        cols[2].Width = new GridLength(vm.IsThumbnailPanelOpen ? 266 : 0);
        cols[3].Width = new GridLength(vm.IsThumbnailPanelOpen ? 5 : 0);
    }

    private bool _wired;

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // Loaded fires again each time the tab is re-attached; wire up only once.
        if (_wired) return;
        _wired = true;

        // Push the preview image's size to the VM so it can place search highlights in pixel space.
        if (this.FindControl<Image>("PreviewImageControl") is { } preview)
            preview.GetObservable(Visual.BoundsProperty).Subscribe(new AnonymousObserver<Rect>(b =>
            {
                if (DataContext is MainViewModel vm) vm.UpdateSearchOverlaySize(b.Width, b.Height);
            }));

        // Thumbnail strip: stack vertically while everything fits, switch to two columns when it would scroll.
        if (this.FindControl<ListBox>("ThumbList") is { } thumbs)
        {
            thumbs.GetObservable(Visual.BoundsProperty).Subscribe(new AnonymousObserver<Rect>(_ => UpdateThumbLayout()));
            if (DataContext is MainViewModel tvm)
            {
                tvm.Pages.CollectionChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateThumbLayout);
                // The page commands act on the whole selection; edits that rebuild or move the pages select them again.
                thumbs.SelectionChanged += (_, _) => tvm.SetPageSelection(thumbs.SelectedItems?.OfType<PageItemViewModel>() ?? []);
                tvm.PageSelectionRequested += pages => SelectThumbs(thumbs, pages);
            }
            WireThumbDrag(thumbs);
        }

        // Track the scroll viewport (for fit-width/height) and handle the wheel (Ctrl = zoom, edge = page flip).
        foreach (var scroll in new[] { PreviewScroll, ContinuousScroll })
        {
            scroll.GetObservable(Visual.BoundsProperty).Subscribe(new AnonymousObserver<Rect>(b =>
            {
                if (DataContext is MainViewModel vm) vm.UpdateViewportSize(b.Width, b.Height);
            }));
            scroll.AddHandler(PointerWheelChangedEvent, OnPreviewWheel, RoutingStrategies.Tunnel);
        }
        PreviewScroll.ScrollChanged += (_, _) => _lastScrollTick = Environment.TickCount64;
        ContinuousScroll.ScrollChanged += (_, e) => QueueContinuousUpdate(select: e.OffsetDelta.Y != 0 && !_suppressSelect);
        // Pages realized without a scroll (first show, zoom, resize) need their previews too.
        ContinuousItems.ContainerPrepared += (_, _) => QueueContinuousUpdate(select: false);

        _annotCanvas = this.FindControl<Canvas>("AnnotationCanvas");
        if (_annotCanvas is null) return;

        _annotCanvas.AddHandler(PointerPressedEvent,  OnAnnotationPressed,  RoutingStrategies.Tunnel);
        _annotCanvas.AddHandler(PointerMovedEvent,    OnAnnotationMoved,    RoutingStrategies.Tunnel);
        _annotCanvas.AddHandler(PointerReleasedEvent, OnAnnotationReleased, RoutingStrategies.Tunnel);
        // Enter / Esc for a polygon or ink in progress, before a focused tool button takes Enter as a click.
        AddHandler(KeyDownEvent, (_, e) => HandleSketchKey(e), RoutingStrategies.Tunnel);

        // A placed-but-not-yet-applied annotation shows as a movable box over the page.
        if (DataContext is not MainViewModel viewModel) return;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MainViewModel.Pending)) return;
            _pendingBox?.Detach();
            _pendingBox = null;
            if (viewModel.Pending is { } pending && _annotCanvas is not null)
            {
                _pendingBox = new PendingAnnotationBox(viewModel, pending, _annotCanvas);
                _pendingBox.Attach();
            }
        };
    }

    // ── File backstage menu ───────────────────────────────────────────────────

    // Built programmatically so command bindings and the (dynamic) recent-files list resolve
    // reliably — a declarative MenuFlyout would live in a popup namescope that complicates both.
    private void OnFileBackstageClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control anchor) return;

        var loc = Localizer.Instance;
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };

        // Laid out like Acrobat's File menu: open · save/export · print · protect/properties ·
        // preferences/help · exit. Page and document tools live in the Tools panel, not here;
        // variants (save as other, export formats, security) are submenus so the top level stays short.
        flyout.Items.Add(MakeItem(loc["Menu.Open"], vm.OpenCommand, "IconOpen", new KeyGesture(Key.O, KeyModifiers.Control)));
        vm.RefreshRecentFiles(); // another tab or window may have changed the shared list
        var recent = new MenuItem { Header = loc["Menu.OpenRecent"], IsEnabled = vm.HasRecentFiles };
        foreach (var entry in vm.AllRecentFiles.Take(15)) // the full list is in the empty state
        {
            var item = new MenuItem
            {
                Header = entry.DisplayName,
                Command = vm.OpenRecentCommand,
                CommandParameter = entry.FullPath,
                // A leading star marks the pinned files.
                Icon = entry.IsPinned ? new TextBlock { Text = "★" } : null,
            };
            ToolTip.SetTip(item, entry.FullPath);
            recent.Items.Add(item);
        }
        if (vm.HasUnpinnedRecentFiles)
        {
            recent.Items.Add(new Separator());
            recent.Items.Add(MakeItem(loc["Recent.Clear"], vm.ClearRecentCommand));
        }
        flyout.Items.Add(recent);
        flyout.Items.Add(MakeItem(loc["Menu.OpenInNewWindow"], vm.OpenInNewWindowCommand));
        flyout.Items.Add(MakeItem(loc["Menu.NewWindow"], vm.NewWindowCommand));
        flyout.Items.Add(new Separator());

        flyout.Items.Add(MakeItem(loc["Menu.Save"], vm.SaveCommand, "IconSave", new KeyGesture(Key.S, KeyModifiers.Control)));
        flyout.Items.Add(MakeItem(loc["Menu.SaveAs"], vm.SaveAsCommand, gesture: new KeyGesture(Key.S, KeyModifiers.Control | KeyModifiers.Shift)));
        var saveOther = new MenuItem { Header = loc["Menu.SaveAsOther"], IsEnabled = vm.IsDocumentLoaded };
        saveOther.Items.Add(MakeItem(loc["Menu.SaveAsProfile"], vm.SaveAsProfileCommand));
        saveOther.Items.Add(MakeItem(loc["Menu.ReducedSize"], vm.CompressCommand));
        flyout.Items.Add(saveOther);
        var convert = new MenuItem { Header = loc["Menu.Convert"], IsEnabled = vm.IsDocumentLoaded, Icon = Glyph("IconExport") };
        foreach (var (key, format) in new[] { ("Menu.ConvertWord", "docx"), ("Menu.ConvertExcel", "xlsx"), ("Menu.ConvertPowerPoint", "pptx"), ("Menu.ConvertText", "txt"), ("Menu.ConvertImages", "png") })
            convert.Items.Add(new MenuItem { Header = loc[key], Command = vm.ConvertCommand, CommandParameter = format });
        convert.Items.Add(new Separator());
        convert.Items.Add(MakeItem(loc["Menu.ExtractImages"], vm.ExtractImagesCommand));
        flyout.Items.Add(convert);
        flyout.Items.Add(new Separator());

        var print = new MenuItem { Header = loc["Menu.Print"], IsEnabled = vm.IsDocumentLoaded, Icon = Glyph("IconPrint"), InputGesture = new KeyGesture(Key.P, KeyModifiers.Control) };
        print.Click += OnPrintClick;
        flyout.Items.Add(print);
        flyout.Items.Add(new Separator());

        var security = new MenuItem { Header = loc["Menu.Security"], Icon = Glyph("IconLock") };
        var protectItem = new MenuItem { Header = loc["Menu.Protect"], IsEnabled = vm.IsDocumentLoaded };
        protectItem.Click += OnProtectClick;
        security.Items.Add(protectItem);
        security.Items.Add(MakeItem(loc["Menu.RemovePassword"], vm.RemovePasswordCommand));
        security.Items.Add(new Separator());
        security.Items.Add(MakeItem(loc["Menu.SignInvisible"], vm.SignInvisibleCommand));
        security.Items.Add(MakeItem(loc["Menu.VerifySignatures"], vm.VerifySignaturesCommand));
        flyout.Items.Add(security);
        var propsItem = new MenuItem { Header = loc["Menu.DocumentProperties"], IsEnabled = vm.IsDocumentLoaded, Icon = Glyph("IconInfo") };
        propsItem.Click += OnDocumentPropertiesClick;
        flyout.Items.Add(propsItem);
        flyout.Items.Add(new Separator());

        var preferences = new MenuItem { Header = loc["Menu.Preferences"], Icon = Glyph("IconProperties") };
        var language = new MenuItem { Header = loc["Menu.Language"] };
        foreach (var option in vm.Languages)
        {
            var item = new MenuItem
            {
                Header = option.DisplayName,
                Command = vm.SetLanguageCommand,
                CommandParameter = option.Code,
                // A leading check marks the active language.
                Icon = option.Code == vm.CurrentLanguage ? new TextBlock { Text = "✓" } : null,
            };
            language.Items.Add(item);
        }
        preferences.Items.Add(language);

        var theme = new MenuItem { Header = loc["Menu.Theme"] };
        foreach (var option in vm.Themes)
        {
            var item = new MenuItem
            {
                Header = loc[option.DisplayNameKey],
                Command = vm.SetThemeCommand,
                CommandParameter = option.Code,
                // A leading check marks the active theme.
                Icon = option.Code == vm.CurrentTheme ? new TextBlock { Text = "✓" } : null,
            };
            theme.Items.Add(item);
        }
        preferences.Items.Add(theme);
        preferences.Items.Add(MakeItem(loc["Menu.OcrLanguages"], vm.ChooseOcrLanguagesCommand));

        // Re-enables the prompt a "Don't ask again" turned off.
        var confirmClose = new MenuItem
        {
            Header = loc["Menu.ConfirmCloseLastTab"],
            Icon = _settings.Settings.ConfirmCloseLastTab ? new TextBlock { Text = "✓" } : null,
        };
        confirmClose.Click += (_, _) =>
        {
            _settings.Settings.ConfirmCloseLastTab = !_settings.Settings.ConfirmCloseLastTab;
            _settings.Save();
        };
        preferences.Items.Add(confirmClose);

        // Crash-recovery copies: how often, or off; the note says which documents are never copied.
        var autoSave = new MenuItem { Header = loc["Menu.AutoSave"] };
        foreach (var minutes in new[] { 0, 1, 2, 5, 10 })
        {
            var item = new MenuItem
            {
                Header = minutes == 0 ? loc["Menu.AutoSaveOff"] : loc.Format("Menu.AutoSaveEvery", minutes),
                Icon = _settings.Settings.AutoSaveMinutes == minutes ? new TextBlock { Text = "✓" } : null,
            };
            item.Click += (_, _) =>
            {
                _settings.Settings.AutoSaveMinutes = minutes;
                _settings.Save();
                MainViewModel.SetRecoveryInterval(minutes);
            };
            autoSave.Items.Add(item);
        }
        autoSave.Items.Add(new Separator());
        autoSave.Items.Add(new MenuItem
        {
            Header = new TextBlock { Text = loc["Menu.AutoSaveHelp"], TextWrapping = TextWrapping.Wrap, MaxWidth = 320 },
            IsEnabled = false,
        });
        ToolTip.SetTip(autoSave, loc["Menu.AutoSaveHelp"]);
        preferences.Items.Add(autoSave);
        flyout.Items.Add(preferences);

        var help = new MenuItem { Header = loc["Menu.Help"] };
        foreach (var item in BuildHelpItems()) help.Items.Add(item);
        flyout.Items.Add(help);
        flyout.Items.Add(new Separator());

        flyout.Items.Add(MakeItem(loc["Menu.Exit"], vm.ExitCommand));

        flyout.ShowAt(anchor);

        MenuItem MakeItem(string header, ICommand command, string? icon = null, KeyGesture? gesture = null) =>
            new() { Header = header, Command = command, Icon = icon is null ? null : Glyph(icon), InputGesture = gesture };
    }

    // A ribbon glyph sized for a menu row; its stroke follows the item's foreground (dims when disabled).
    private Control? Glyph(string resourceKey) =>
        this.TryFindResource(resourceKey, out var res) && res is Geometry geometry
            ? new Shapes.Path
            {
                Data = geometry,
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform,
                StrokeThickness = 1.3,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                [!Shapes.Shape.StrokeProperty] = new Binding(nameof(MenuItem.Foreground))
                {
                    RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor) { AncestorType = typeof(MenuItem) },
                },
            }
            : null;

    // ── Keyboard shortcuts (view-targeted) ────────────────────────────────────

    /// <summary>Runs this view's shortcuts for a key that never bubbled through it: the <see cref="KeyBindings"/>
    /// gestures first (same contract as Avalonia's own handling: a matching gesture is consumed even when the command
    /// can't run), then the view-targeted keys. The window calls this when focus is null (an overlay box rebuilt after
    /// an edit, a deleted item) or sits outside any document (a tab header). True when the key was consumed.</summary>
    internal bool HandleShortcut(KeyEventArgs e)
    {
        foreach (var binding in KeyBindings)
        {
            binding.TryHandle(e);
            if (e.Handled) return true;
        }
        OnWindowKeyDown(this, e);
        return e.Handled;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (HandleSketchKey(e)) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        switch (e.Key)
        {
            case Key.P when ctrl:
                OnPrintClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.F when ctrl && vm.IsDocumentLoaded:
                ShowFind(vm, replace: false);
                e.Handled = true;
                break;
            case Key.H when ctrl && vm.IsDocumentLoaded:
                ShowFind(vm, replace: true);
                e.Handled = true;
                break;
            case Key.C when ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && vm.IsDocumentLoaded:
                vm.ActiveTool = vm.ActiveTool == AnnotationTool.CaptureArea ? AnnotationTool.None : AnnotationTool.CaptureArea;
                e.Handled = true;
                break;
            case Key.G when ctrl && vm.IsDocumentLoaded:
                // Go to page: focus the page-number box.
                if (this.FindControl<TextBox>("PageNumberBox") is { } pageBox) { pageBox.Focus(); pageBox.SelectAll(); }
                e.Handled = true;
                break;
            case Key.Escape when vm.Pending is not null:
                vm.CancelPending();
                e.Handled = true;
                break;
            case Key.Escape when vm.IsAnnotationActive:
                vm.ActiveTool = AnnotationTool.None;
                e.Handled = true;
                break;
            case Key.PageDown or Key.PageUp or Key.Home or Key.End when !vm.IsAnnotationActive && e.Source is not TextBox && !ctrl:
                // Page navigation; in continuous view the scroll viewer already pages itself.
                if (vm.ShowContinuousPages) break;
                var nav = e.Key switch
                {
                    Key.PageDown => vm.NextPageCommand,
                    Key.PageUp => vm.PreviousPageCommand,
                    Key.Home => vm.FirstPageCommand,
                    _ => vm.LastPageCommand,
                };
                if (nav.CanExecute(null)) nav.Execute(null);
                e.Handled = true;
                break;
            case Key.F3:
                var prev = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                var cmd = prev ? vm.PrevMatchCommand : vm.NextMatchCommand;
                if (cmd.CanExecute(null)) cmd.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape when vm.IsFindVisible:
                vm.CloseFindCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnFindClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) ShowFind(vm, replace: false);
    }

    /// <summary>Opens the find widget (with the replace row for Ctrl+H) and focuses the field to type in.</summary>
    private void ShowFind(MainViewModel vm, bool replace)
    {
        vm.IsFindVisible = true;
        if (replace) vm.IsReplaceVisible = true;
        var name = replace && !string.IsNullOrWhiteSpace(vm.SearchQuery) ? "ReplaceBox" : "SearchBox";
        // The widget is only focusable once the layout has made it visible.
        Dispatcher.UIThread.Post(() =>
        {
            if (this.FindControl<TextBox>(name) is not { } box) return;
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Enter in the page-number box jumps to that page; Esc puts the current number back.</summary>
    private void OnPageNumberKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || DataContext is not MainViewModel vm) return;
        if (e.Key == Key.Enter) vm.PageNumberText = box.Text ?? string.Empty;
        else if (e.Key == Key.Escape) box.Text = vm.PageNumberText;
        else return;
        box.SelectAll();
        e.Handled = true;
    }

    // ── Zoom ──────────────────────────────────────────────────────────────────

    private void OnPreviewWheel(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            // Plain wheel scrolls as usual; in single-page view it also flips pages at the scroll edges.
            if (ReferenceEquals(sender, PreviewScroll)) FlipPageAtEdge(vm, e);
            return;
        }
        if (e.Delta.Y > 0) vm.ZoomInCommand.Execute(null);
        else if (e.Delta.Y < 0) vm.ZoomOutCommand.Execute(null);
        e.Handled = true;
    }

    // ── Wheel paging (single-page view) ───────────────────────────────────────

    private enum Edge { None, Top, Bottom }

    private long _lastScrollTick;
    private Edge _pendingEdge;

    private void FlipPageAtEdge(MainViewModel vm, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0 || vm.SelectedPage is null) return;
        var down = e.Delta.Y < 0;
        var atEdge = down
            ? PreviewScroll.Offset.Y + PreviewScroll.Viewport.Height >= PreviewScroll.Extent.Height - 1
            : PreviewScroll.Offset.Y <= 1;
        // The notch must arrive already at the edge, and not right after the scroll that got there.
        if (!atEdge || Environment.TickCount64 - _lastScrollTick < 250) return;

        var index = vm.Pages.IndexOf(vm.SelectedPage) + (down ? 1 : -1);
        if (index < 0 || index >= vm.Pages.Count) return;
        _pendingEdge = down ? Edge.Top : Edge.Bottom;
        _lastScrollTick = Environment.TickCount64;
        vm.SelectedPage = vm.Pages[index];
        e.Handled = true;
    }

    // Once the new page's preview has laid out, show its top (flipped forward) or bottom (flipped back).
    private void ApplyPendingEdge()
    {
        var edge = _pendingEdge;
        if (edge == Edge.None) return;
        _pendingEdge = Edge.None;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (edge == Edge.Top) PreviewScroll.ScrollToHome();
            else PreviewScroll.ScrollToEnd();
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    // ── Continuous view ───────────────────────────────────────────────────────

    private const double ContinuousMargin = 16, PageGap = 12;

    private bool _followingScroll, _suppressSelect;

    // Rotation is a layout transform, so a sideways page takes its width as slot height.
    private static double SlotHeight(PageItemViewModel p) =>
        (Math.Abs(p.RotationAngle) % 180 > 1 ? p.DisplayWidth : p.DisplayHeight) + PageGap;

    /// <summary>Scrolls the stack so the selected page is at the top (thumbnail click, mode/zoom change).</summary>
    private void ScrollToSelectedPage()
    {
        if (DataContext is not MainViewModel { ShowContinuousPages: true, SelectedPage: { } selected } vm) return;
        var y = ContinuousMargin;
        foreach (var page in vm.Pages)
        {
            if (ReferenceEquals(page, selected)) break;
            y += SlotHeight(page);
        }
        _suppressSelect = true;
        ContinuousScroll.Offset = new Vector(ContinuousScroll.Offset.X, y);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            // The virtualizing panel only estimates pages it has not laid out: with mixed page sizes the computed
            // offset can miss, so align on the selected page's real container once it is realized.
            var index = vm.Pages.IndexOf(selected);
            if (index >= 0 && ReferenceEquals(vm.SelectedPage, selected))
            {
                if (ContinuousItems.ContainerFromIndex(index) is null) ContinuousItems.ScrollIntoView(index);
                if (ContinuousItems.ContainerFromIndex(index)?.TranslatePoint(default, ContinuousScroll) is { } p && Math.Abs(p.Y) > 1)
                    ContinuousScroll.Offset = new Vector(ContinuousScroll.Offset.X, ContinuousScroll.Offset.Y + p.Y);
            }
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _suppressSelect = false;
                UpdateContinuousPages(select: false);
            }, Avalonia.Threading.DispatcherPriority.Background);
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private bool _continuousUpdateQueued, _continuousUpdateSelects;

    /// <summary>
    /// Runs <see cref="UpdateContinuousPages"/> once after the current burst of events. Scrolling, and resizing the
    /// window (which moves the viewport), raise ScrollChanged many times per frame; doing the page work on each one
    /// flooded the app with redundant loads.
    /// </summary>
    private void QueueContinuousUpdate(bool select)
    {
        _continuousUpdateSelects |= select;
        if (_continuousUpdateQueued) return;
        _continuousUpdateQueued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var selects = _continuousUpdateSelects;
            _continuousUpdateQueued = _continuousUpdateSelects = false;
            UpdateContinuousPages(selects);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Loads previews for the pages on screen plus one screenful each way and, when scrolled, selects the
    /// most visible page. Positions come from the realized (virtualized) containers, so they are exact whatever the
    /// page sizes.</summary>
    private void UpdateContinuousPages(bool select)
    {
        if (DataContext is not MainViewModel { ShowContinuousPages: true } vm) return;
        var viewport = ContinuousScroll.Viewport.Height;
        if (viewport <= 0 || ContinuousItems.ItemsPanelRoot is not { } panel) return; // not laid out yet (or collapsed)
        PageItemViewModel? best = null;
        var bestVisible = 0.0;
        int first = int.MaxValue, last = -1;
        foreach (var child in panel.Children)
        {
            if (!child.IsVisible || child.DataContext is not PageItemViewModel page) continue;
            if (child.TranslatePoint(default, ContinuousScroll) is not { } p) continue;
            var visible = Math.Min(p.Y + child.Bounds.Height - PageGap, viewport) - Math.Max(p.Y, 0);
            if (visible <= 0) continue;
            var index = ContinuousItems.IndexFromContainer(child);
            if (index < 0) continue;
            first = Math.Min(first, index);
            last = Math.Max(last, index);
            if (visible > bestVisible) { bestVisible = visible; best = page; }
        }
        if (last < 0) return;

        // On screen first, then the next screenful (the usual scroll direction), then the previous one.
        var ahead = last - first + 1;
        var near = new List<PageItemViewModel>();
        for (var i = first; i <= Math.Min(last + ahead, vm.Pages.Count - 1); i++) near.Add(vm.Pages[i]);
        for (var i = first - 1; i >= Math.Max(0, first - ahead); i--) near.Add(vm.Pages[i]);
        vm.TrimPagePreviews(near); // before rendering: renders queued for pages no longer near are skipped
        foreach (var page in near) vm.EnsurePagePreview(page);

        if (!select || best is null || ReferenceEquals(best, vm.SelectedPage)) return;
        _followingScroll = true;
        vm.SelectedPage = best;
        _followingScroll = false;
        ThumbList.ScrollIntoView(best);
    }

    // ── Annotation pointer handlers ───────────────────────────────────────────

    private async void OnAnnotationPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || _annotCanvas is null) return;
        if (!vm.IsAnnotationActive) return;
        if (_pendingBox is { } box)
        {
            // Inside the box (or its toolbar): the box handles it. Anywhere else on the page: that confirms the box.
            if (box.Owns(e.Source)) return;
            e.Handled = true;
            _ = box.CommitAsync();
            return;
        }
        if (vm.IsMarkupToolActive)
        {
            e.Handled = true;
            if (!e.GetCurrentPoint(_annotCanvas).Properties.IsLeftButtonPressed) return;
            var pos = e.GetPosition(_annotCanvas);
            if (vm.SketchPressed(pos, _annotCanvas.Bounds.Size, e.ClickCount)) await FinishSketchAsync(vm, pos); // double-click
            else e.Pointer.Capture(_annotCanvas);
            return;
        }
        e.Pointer.Capture(_annotCanvas);
        vm.OnPointerPressed(e.GetPosition(_annotCanvas));
        e.Handled = true;
    }

    private void OnAnnotationMoved(object? sender, PointerEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (vm.IsMarkupToolActive && _pendingBox is null)
        {
            vm.SketchMoved(e.GetPosition(_annotCanvas)); // a polygon follows the pointer without a button down
            return;
        }
        if (!vm.IsDragging) return;
        vm.OnPointerMoved(e.GetPosition(_annotCanvas));
        e.Handled = true;
    }

    /// <summary>Enter finishes a polygon, polyline or ink in progress; Esc drops it (the tool stays armed). True when handled.</summary>
    private bool HandleSketchKey(KeyEventArgs e)
    {
        if (e.Handled || DataContext is not MainViewModel { HasOpenSketch: true } vm) return false;
        switch (e.Key)
        {
            case Key.Escape:
                vm.CancelSketch();
                break;
            case Key.Enter or Key.Return:
                _ = FinishSketchAsync(vm, default);
                break;
            default:
                return false;
        }
        e.Handled = true;
        return true;
    }

    private async Task FinishSketchAsync(MainViewModel vm, Point pos)
    {
        try { await vm.FinishSketchAsync(pos, GetAnnotationInputAsync); }
        catch (Exception ex) { vm.StatusMessage = Localizer.Instance.Format("Status.Error", ex.Message); }
    }

    private async void OnAnnotationReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || _annotCanvas is null) return;
        if (vm.IsMarkupToolActive && _pendingBox is null)
        {
            e.Pointer.Capture(null);
            var at = e.GetPosition(_annotCanvas);
            if (vm.SketchReleased(at))
            {
                e.Handled = true;
                await FinishSketchAsync(vm, at);
            }
            return;
        }
        if (!vm.IsAnnotationActive || !vm.IsDragging) return; // no drag of ours in progress (e.g. the pending box's own)

        e.Pointer.Capture(null);
        var pos = e.GetPosition(_annotCanvas);
        var canvasSize = _annotCanvas.Bounds.Size;
        e.Handled = true;

        try
        {
            if (vm.ActiveTool == AnnotationTool.TextEdit)
            {
                await vm.OnTextEditClickAsync(pos, canvasSize, async original =>
                {
                    var dialog = new AnnotationInputDialog(AnnotationTool.TextEdit, initialText: original);
                    var ok = await dialog.ShowDialog<bool>(Owner);
                    return ok ? dialog.InputText : null;
                });
                return;
            }

            await vm.OnPointerReleasedAsync(pos, canvasSize, GetAnnotationInputAsync);
        }
        catch (Exception ex)
        {
            vm.StatusMessage = Localizer.Instance.Format("Status.Error", ex.Message);
        }
    }

    /// <summary>The options of a tool after its drag: the annotation dialog, or the signature library for the signature.</summary>
    private async Task<AnnotationInputModel?> GetAnnotationInputAsync(AnnotationTool tool)
    {
        // The Signature tool picks a reusable PNG from the library instead of the param dialog.
        if (tool == AnnotationTool.Signature)
        {
            var picker = new SignatureManagerDialog(_signatures);
            var picked = await picker.ShowDialog<bool>(Owner);
            if (!picked || picker.SelectedImage is null) return null;
            return new AnnotationInputModel
            {
                Tool = AnnotationTool.Signature,
                ImageBytes = picker.SelectedImage,
            };
        }

        var dialog = new AnnotationInputDialog(tool);
        var ok = await dialog.ShowDialog<bool>(Owner);
        return ok ? dialog.Result : null;
    }

    // ── Print ─────────────────────────────────────────────────────────────────

    private async void OnPrintClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.IsDocumentLoaded) return;
        try
        {
            // No in-app print stack on this platform — hand off to the OS print path.
            if (!_print.SupportsSystemDialog)
            {
                if (vm.PrintCommand.CanExecute(null)) vm.PrintCommand.Execute(null);
                return;
            }

            var pdf = await vm.BuildCurrentDocumentAsync();
            if (pdf is null) return;

            var dialog = new PrintDialog(_print, _renderer, pdf, vm.Pages.Count, vm.CurrentPageIndex);
            if (await dialog.ShowDialog<bool>(Owner) && dialog.Result is not null)
                await vm.RunPrintJobAsync(pdf, dialog.Result);
        }
        catch (Exception ex)
        {
            vm.StatusMessage = Localizer.Instance.Format("Status.Error", ex.Message);
        }
    }

    // ── Document tools ────────────────────────────────────────────────────────

    private async void OnDocumentPropertiesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        try
        {
            var metadata = await vm.ReadMetadataAsync();
            if (metadata is null) return;
            var dialog = new MetadataDialog(metadata);
            if (await dialog.ShowDialog<bool>(Owner) && dialog.Result is not null)
                await vm.ApplyMetadataAsync(dialog.Result);
        }
        catch (Exception ex)
        {
            vm.StatusMessage = Localizer.Instance.Format("Status.Error", ex.Message);
        }
    }

    private async void OnProtectClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        try
        {
            var dialog = new PasswordDialog("Password.SetPrompt");
            if (await dialog.ShowDialog<bool>(Owner) && !string.IsNullOrEmpty(dialog.Password))
                await vm.ProtectAsync(dialog.Password);
        }
        catch (Exception ex)
        {
            vm.StatusMessage = Localizer.Instance.Format("Status.Error", ex.Message);
        }
    }

    // ── Updates ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Asks GitHub for the latest release and, if it is newer, offers to open its download page.
    /// A startup check stays silent unless there is something new; a manual check always reports.
    /// </summary>
    public async Task CheckForUpdatesAsync(bool manual)
    {
        try
        {
            if (DataContext is not MainViewModel vm) return;

            var update = await _updates.CheckForUpdateAsync();
            if (update is null)
            {
                if (manual) await new UpToDateDialog(_updates.CurrentVersion).ShowDialog(Owner);
                return;
            }

            var settings = _settings;
            if (!manual && settings.Settings.SkippedUpdateTag == update.Tag) return;

            var choice = await new UpdateDialog(update, _updates.CurrentVersion).ShowDialog<UpdateChoice>(Owner);
            switch (choice)
            {
                case UpdateChoice.Download:
                    // Windows: fetch the MSI and hand it to Windows Installer (MajorUpgrade replaces this build).
                    if (OperatingSystem.IsWindows() && update.MsiUrl is not null
                        && await _updates.DownloadInstallerAsync(update) is { } msi)
                    {
                        // Elevate up front: AppLocker's default MSI rules allow unsigned packages only for Administrators,
                        // and the per-machine install needs elevation anyway. UAC cancel throws, so we stay open.
                        Process.Start(new ProcessStartInfo("msiexec.exe") { ArgumentList = { "/i", msi }, UseShellExecute = true, Verb = "runas" });
                        Owner.Close();
                    }
                    else
                        Process.Start(new ProcessStartInfo(update.Url) { UseShellExecute = true });
                    break;
                case UpdateChoice.Skip:
                    settings.Settings.SkippedUpdateTag = update.Tag;
                    settings.Save();
                    break;
            }
        }
        catch (Exception ex)
        {
            if (manual && DataContext is MainViewModel vm) vm.StatusMessage = Localizer.Instance.Format("Status.Error", ex.Message);
        }
    }

    // ── Help menu ────────────────────────────────────────────────────────────

    private const string RepoUrl = "https://github.com/fileman/Hisui.PDF";

    // Same items behind the visible Help button and under File > Help.
    private void OnHelpClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor) return;
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var item in BuildHelpItems()) flyout.Items.Add(item);
        flyout.ShowAt(anchor);
    }

    private List<Control> BuildHelpItems()
    {
        var loc = Localizer.Instance;
        var version = _updates.CurrentVersion.ToString(3);

        // GitHub's new-issue form; the label sorts bugs from requests, the body carries what a triager needs first.
        var report = new MenuItem { Header = loc["Menu.ReportProblem"] };
        report.Click += (_, _) => OpenUrl($"{RepoUrl}/issues/new?labels=bug&body="
            + Uri.EscapeDataString($"Version: {version}\nOS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription}\n\n"));

        var feature = new MenuItem { Header = loc["Menu.RequestFeature"] };
        feature.Click += (_, _) => OpenUrl($"{RepoUrl}/issues/new?labels=enhancement");

        var share = new MenuItem { Header = loc["Menu.Share"] };
        share.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } cb) return;
            await cb.SetTextAsync(loc.Format("Share.Text", $"{RepoUrl}/releases/latest"));
            if (DataContext is MainViewModel vm) vm.StatusMessage = loc["Status.ShareCopied"];
        };

        var updates = new MenuItem { Header = loc["Menu.CheckUpdates"] };
        updates.Click += async (_, _) => await CheckForUpdatesAsync(manual: true);

        var log = new MenuItem { Header = loc["Menu.ViewLog"] };
        log.Click += async (_, _) => await new LogViewerDialog().ShowDialog(Owner);

        var info = new MenuItem { Header = loc["Menu.About"] };
        info.Click += OnAboutClick;

        return [report, feature, share, new Separator(), updates, log, info];
    }

    private void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            if (DataContext is MainViewModel vm) vm.StatusMessage = Localizer.Instance.Format("Status.Error", ex.Message);
        }
    }

    // ── About dialog ─────────────────────────────────────────────────────────

    private async void OnAboutClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await new AboutDialog().ShowDialog(Owner);
        }
        catch (Exception ex)
        {
            if (DataContext is MainViewModel vm) vm.StatusMessage = Localizer.Instance.Format("Status.Error", ex.Message);
        }
    }

    // ── Thumbnail selection and drag-reorder ─────────────────────────────────

    /// <summary>Makes <paramref name="pages"/> the thumbnail selection (the first one current) and shows the first.</summary>
    private static void SelectThumbs(ListBox list, IReadOnlyList<PageItemViewModel> pages)
    {
        if (list.DataContext is not MainViewModel vm || list.Selection is not { } selection) return;
        selection.BeginBatchUpdate();
        try
        {
            selection.Clear();
            foreach (var page in pages)
                if (vm.Pages.IndexOf(page) is var index and >= 0) selection.Select(index);
        }
        finally
        {
            selection.EndBatchUpdate();
        }
        if (pages.Count > 0) list.ScrollIntoView(pages[0]);
    }

    // The drag is the list's own (pointer capture, no system drag-and-drop): nothing of it reaches the window's file drop
    // handlers, so dropping files from Explorer works as before.
    private const double ThumbDragThreshold = 6, ThumbAutoScrollEdge = 28, ThumbAutoScrollStep = 14;
    private PageItemViewModel? _thumbPressed;
    private Point _thumbPressPoint;
    private bool _thumbDragging, _thumbSelectOnRelease;
    private IReadOnlyList<PageItemViewModel> _thumbDragPages = [];
    private int _thumbDropIndex = -1;

    private void WireThumbDrag(ListBox list)
    {
        list.AddHandler(PointerPressedEvent, OnThumbPressed, RoutingStrategies.Tunnel);
        list.AddHandler(PointerMovedEvent, OnThumbMoved, RoutingStrategies.Tunnel);
        list.AddHandler(PointerReleasedEvent, OnThumbReleased, RoutingStrategies.Tunnel);
        list.AddHandler(PointerCaptureLostEvent, (_, e) =>
        {
            if (ReferenceEquals(e.Source, list)) EndThumbDrag(); // the list's own capture (the drag), not an item's
        });
        list.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!_thumbDragging || e.Key != Key.Escape) return;
            EndThumbDrag(); // Esc drops the drag where it started
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private void OnThumbPressed(object? sender, PointerPressedEventArgs e)
    {
        _thumbPressed = null;
        _thumbSelectOnRelease = false;
        if (sender is not ListBox list || !e.GetCurrentPoint(list).Properties.IsLeftButtonPressed) return;
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not PageItemViewModel page) return;
        _thumbPressed = page;
        _thumbPressPoint = e.GetPosition(list);
        // A plain press on a page of a multiple selection keeps the selection, which the drag may move; released
        // without a drag it selects that page alone, as a click does.
        if (e.KeyModifiers == KeyModifiers.None && list.SelectedItems is { Count: > 1 } selected && selected.Contains(page))
        {
            _thumbSelectOnRelease = true;
            list.Focus();
            e.Handled = true;
        }
    }

    private void OnThumbMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not ListBox list || _thumbPressed is null) return;
        if (!e.GetCurrentPoint(list).Properties.IsLeftButtonPressed)
        {
            EndThumbDrag();
            return;
        }
        var pos = e.GetPosition(list);
        if (!_thumbDragging)
        {
            if (Math.Abs(pos.X - _thumbPressPoint.X) < ThumbDragThreshold && Math.Abs(pos.Y - _thumbPressPoint.Y) < ThumbDragThreshold) return;
            var selected = list.SelectedItems?.OfType<PageItemViewModel>().ToList() ?? [];
            _thumbDragPages = selected.Contains(_thumbPressed) ? selected : [_thumbPressed];
            _thumbDragging = true;
            _thumbSelectOnRelease = false;
            e.Pointer.Capture(list);
        }
        if (list.FindDescendantOfType<ScrollViewer>() is { } scroll)
        {
            if (pos.Y < ThumbAutoScrollEdge) scroll.Offset = scroll.Offset.WithY(Math.Max(0, scroll.Offset.Y - ThumbAutoScrollStep));
            else if (pos.Y > list.Bounds.Height - ThumbAutoScrollEdge) scroll.Offset = scroll.Offset.WithY(scroll.Offset.Y + ThumbAutoScrollStep);
        }
        ShowDropMarker(list, e);
        e.Handled = true;
    }

    private void OnThumbReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not ListBox list || DataContext is not MainViewModel vm) return;
        if (_thumbDragging)
        {
            var (pages, drop) = (_thumbDragPages, _thumbDropIndex);
            EndThumbDrag();
            e.Pointer.Capture(null);
            e.Handled = true;
            if (drop >= 0) vm.MovePages(pages, drop); // one undo step; the moved pages stay selected
            return;
        }
        if (_thumbSelectOnRelease && _thumbPressed is { } page)
        {
            SelectThumbs(list, [page]);
            e.Handled = true;
        }
        _thumbPressed = null;
        _thumbSelectOnRelease = false;
    }

    /// <summary>Places the insertion marker at the gap nearest the pointer and records the drop index (the index of the
    /// page the dragged pages will go before).</summary>
    private void ShowDropMarker(ListBox list, PointerEventArgs e)
    {
        if (DataContext is not MainViewModel vm || list.ItemsPanelRoot is not Panel panel) return;
        var pos = e.GetPosition(panel);
        Control? nearest = null;
        var best = double.MaxValue;
        foreach (var child in panel.Children)
        {
            if (!child.IsVisible || child.DataContext is not PageItemViewModel) continue;
            var b = child.Bounds;
            var dx = Math.Max(0, Math.Max(b.Left - pos.X, pos.X - b.Right));
            var dy = Math.Max(0, Math.Max(b.Top - pos.Y, pos.Y - b.Bottom));
            if (dx * dx + dy * dy < best) { best = dx * dx + dy * dy; nearest = child; }
        }
        if (nearest?.DataContext is not PageItemViewModel target || vm.Pages.IndexOf(target) is not (var index and >= 0) ||
            nearest.TranslatePoint(default, ThumbDropLayer) is not { } origin)
        {
            ThumbDropMarker.IsVisible = false;
            _thumbDropIndex = -1;
            return;
        }
        var bounds = nearest.Bounds;
        // Two thumbnails a row: the gap is beside a page; one a row: above or below it.
        var sideBySide = panel.Children.Where(c => c.IsVisible).GroupBy(c => Math.Round(c.Bounds.Top)).Any(row => row.Count() > 1);
        var after = sideBySide ? pos.X > bounds.Center.X : pos.Y > bounds.Center.Y;
        _thumbDropIndex = index + (after ? 1 : 0);
        const double thickness = 3;
        if (sideBySide)
        {
            Canvas.SetLeft(ThumbDropMarker, origin.X + (after ? bounds.Width : 0) - thickness / 2);
            Canvas.SetTop(ThumbDropMarker, origin.Y + 4);
            ThumbDropMarker.Width = thickness;
            ThumbDropMarker.Height = Math.Max(0, bounds.Height - 8);
        }
        else
        {
            Canvas.SetLeft(ThumbDropMarker, origin.X + 6);
            Canvas.SetTop(ThumbDropMarker, origin.Y + (after ? bounds.Height : 0) - thickness / 2);
            ThumbDropMarker.Width = Math.Max(0, bounds.Width - 12);
            ThumbDropMarker.Height = thickness;
        }
        ThumbDropMarker.IsVisible = true;
    }

    private void EndThumbDrag()
    {
        _thumbDragging = false;
        _thumbPressed = null;
        _thumbSelectOnRelease = false;
        _thumbDragPages = [];
        _thumbDropIndex = -1;
        ThumbDropMarker.IsVisible = false;
    }

    // ── Drag-drop ────────────────────────────────────────────────────────────

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        var hasFiles = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
        if (hasFiles && DataContext is MainViewModel vm) vm.IsDragOver = true;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.IsDragOver = false;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is MainViewModel dropVm) dropVm.IsDragOver = false;
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        if (DataContext is not MainViewModel vm) return;

        var files = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>() ?? [];
        var pdfs = files
            .Select(f => f.TryGetLocalPath())
            .Where(p => p is not null &&
                        Path.GetExtension(p).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            .Cast<string>()
            .ToArray();

        if (pdfs.Length == 0) return;

        try
        {
            await vm.DropFilesAsync(pdfs);
        }
        catch (Exception ex)
        {
            vm.StatusMessage = Localizer.Instance.Format("Status.Error", ex.Message);
        }
    }
}
