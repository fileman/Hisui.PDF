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
        StartupMarks.Mark("dv.ctor"); // its view model and services are built
        InitializeComponent();
        StartupMarks.Mark("dv.xaml");
        DataContext = viewModel;
        _signatures = signatures;
        _print = print;
        _renderer = renderer;
        _updates = updates;
        _settings = settings;
        InitViewBar(); // movable, collapsible pages-and-zoom bar

        // Lets the view model prompt for a password when opening an encrypted PDF.
        viewModel.RequestPasswordAsync = async () =>
        {
            var dialog = new PasswordDialog("Password.EnterPrompt");
            return await dialog.ShowDialog<bool>(Owner) ? dialog.Password : null;
        };

        viewModel.ShowFieldPropertiesDialog = (props, count, operands) => FieldPropertiesDialog.ShowAsync(Owner, props, count, operands);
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
        viewModel.PromptMeasureScaleAsync = (current, calibrated) => MeasureDialogs.PromptScaleAsync(Owner, current, calibrated);
        viewModel.PromptHeaderFooterAsync = () => NavigationDialogs.PromptHeaderFooterAsync(Owner);
        viewModel.ShowReportAsync = (title, text) => NavigationDialogs.ShowReportAsync(Owner, title, text);
        viewModel.ShowReportWithActionAsync = (title, text, notice, action) => NavigationDialogs.ShowReportWithActionAsync(Owner, title, text, notice, action);
        viewModel.PromptCompareAsync = prompt => CompareDialogs.SetupAsync(Owner, prompt);
        viewModel.ShowVisualComparisonAsync = async model =>
        {
            var window = new VisualCompareWindow(model);
            await window.ShowDialog(Owner);
            await window.WhenIdleAsync(); // before the compared documents are released
        };
        viewModel.PromptRedactionPatternsAsync = () => NavigationDialogs.PromptRedactionPatternsAsync(Owner);
        viewModel.PromptProfileAsync = (initial, title, check) => ConformanceDialog.ShowAsync(Owner, initial, title, check);
        viewModel.PromptSignatureAsync = (invisible, certifyRefusal) => ToolDialogs.PromptSignatureAsync(Owner, _signatures, invisible, certifyRefusal);
        viewModel.PromptOcrLanguagesAsync = (store, current) => ToolDialogs.PromptOcrLanguagesAsync(Owner, store, current);
        viewModel.PromptBatchAsync = () => ToolDialogs.PromptBatchAsync(Owner);
        viewModel.PromptProtectAsync = () => SecurityDialogs.PromptProtectAsync(Owner);
        viewModel.ShowSecurityAsync = summary => SecurityDialogs.ShowSecurityAsync(Owner, summary);
        viewModel.PromptSanitizeAsync = (report, encrypted) => SecurityDialogs.PromptSanitizeAsync(Owner, report, encrypted);
        viewModel.ShowSanitizeResultAsync = result => SecurityDialogs.ShowSanitizeResultAsync(Owner, result);
        viewModel.ChooseAsync = (message, choices) => FormDialog.ChooseAsync(Owner, "Hisui PDF", message, choices);
        viewModel.PromptCropAsync = prompt => PageToolDialogs.CropAsync(Owner, prompt);
        viewModel.PromptPageLabelsAsync = prompt => PageToolDialogs.PageLabelsAsync(Owner, prompt);
        viewModel.PromptPagePositionAsync = prompt => PageToolDialogs.PagePositionAsync(Owner, prompt);
        viewModel.PromptReplaceAsync = prompt => PageToolDialogs.ReplaceAsync(Owner, prompt);
        viewModel.PromptSplitAsync = prompt => PageToolDialogs.SplitAsync(Owner, prompt);
        viewModel.PromptImageImportAsync = title => CreateExportDialogs.ImageImportAsync(Owner, title);
        viewModel.PromptScanAsync = (scanner, prompt) => ScanDialog.ShowAsync(Owner, scanner, prompt);
        viewModel.PromptPageImageExportAsync = prompt => CreateExportDialogs.PageImageExportAsync(Owner, prompt);
        viewModel.PromptPageColorsAsync = (paper, ink) => PromptPageColorsAsync(Owner, paper, ink);
        viewModel.FullScreenToggleRequested += () => (TopLevel.GetTopLevel(this) as MainWindow)?.ToggleFullScreen();
        viewModel.PickSignatureImageAsync = async () =>
        {
            var picker = new SignatureManagerDialog(_signatures);
            return await picker.ShowDialog<bool>(Owner) ? picker.SelectedImage : null;
        };

        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
        DragDrop.SetAllowDrop(this, true);

        // Keyboard shortcuts that target the view (not a VM command): print dialog, find, match nav, clear.
        KeyDown += OnWindowKeyDown;
        // Presentation takes every key first (no editing shortcut may run behind the black screen).
        AddHandler(KeyDownEvent, OnPresentationKey, RoutingStrategies.Tunnel);
        // Full screen: the page bar shows while the pointer moves; presentation: the cursor shows while it moves.
        AddHandler(PointerMovedEvent, (_, _) => OnPointerActivity(), RoutingStrategies.Tunnel, handledEventsToo: true);

        _shownZoom = viewModel.ZoomLevel;
        // Collapse/restore the side-panel columns with the VM flags.
        viewModel.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.IsToolPanelOpen) or nameof(MainViewModel.IsThumbnailPanelOpen):
                    ApplyPanelLayout();
                    break;
                case nameof(MainViewModel.ThumbnailSize):
                    ApplyThumbnailSize(viewModel);
                    break;
                case nameof(MainViewModel.IsFullScreen):
                    ApplyPanelLayout();
                    UpdateIdleTimer();
                    break;
                case nameof(MainViewModel.IsPresenting):
                    OnPresentingChanged(viewModel);
                    break;
                case nameof(MainViewModel.SelectedPage) when !_followingScroll:
                    ScrollToSelectedPage();
                    break;
                case nameof(MainViewModel.ZoomLevel):
                    OnStackZoomChanged(viewModel);
                    break;
                case nameof(MainViewModel.ShowContinuousPages) or nameof(MainViewModel.StackItems):
                    Avalonia.Threading.Dispatcher.UIThread.Post(ScrollToSelectedPage, Avalonia.Threading.DispatcherPriority.Loaded);
                    break;
                case nameof(MainViewModel.PreviewImage): // a cache invalidation re-rendered the page: refresh the stack too
                    if (viewModel.PreviewImage is not null && StartupMarks.IsActive) MarkFirstPage();
                    QueueContinuousUpdate(select: false);
                    viewModel.RefreshSpreadPreviews();
                    break;
                case nameof(MainViewModel.PreviewDisplayHeight) or nameof(MainViewModel.CurrentSpreadPages):
                    ApplyPendingEdge();
                    break;
            }
        };
        ApplyPanelLayout();

        // The recent list is shared by every tab and window: re-read it whenever this tab comes into view.
        AttachedToVisualTree += (_, _) =>
        {
            StartupMarks.Mark("dv.attached");
            viewModel.RefreshRecentFiles();
        };

        // Wire annotation canvas pointer events after layout is complete.
        Loaded += OnLoaded;
        StartupMarks.Mark("dv.end");
    }

    private Window Owner => (Window)TopLevel.GetTopLevel(this)!;

    // Startup with a file: when its first page is drawn, log how long each step took (see StartupMarks).
    private void MarkFirstPage()
    {
        if (Program.Startup.ElapsedMilliseconds > 60_000) { StartupMarks.Stop(); return; } // the startup file never opened
        StartupMarks.Mark("page.image");
        StartupMarks.MarkWhenRendered("page", this, StartupMarks.PageRendered);
    }

    // The thumbnail size the panel's column was last laid out for.
    private double _thumbSizeApplied = ThumbnailSizes.Default;

    /// <summary>The thumbnail size changed (here or in another tab): the panel keeps room for one whole column. A panel
    /// still at its own width follows the size both ways; one the splitter widened only grows when it must.</summary>
    private void ApplyThumbnailSize(MainViewModel vm)
    {
        var (old, size) = (_thumbSizeApplied, vm.ThumbnailSize);
        _thumbSizeApplied = size;
        var column = BodyGrid.ColumnDefinitions[2];
        if (vm.ShowChrome && vm.IsThumbnailPanelOpen)
        {
            var current = column.Width.Value;
            var followed = Math.Abs(current - ThumbnailSizes.PanelWidth(old)) < 0.5;
            column.MinWidth = ThumbnailSizes.PanelMinWidth(size);
            column.Width = new GridLength(followed ? ThumbnailSizes.PanelWidth(size) : Math.Max(current, column.MinWidth));
        }
        UpdateThumbLayout();
        // The rows moved under the viewport: keep the current page in sight.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (vm.SelectedPage is { } page && vm.Pages.Contains(page)) ThumbList.ScrollIntoView(page);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    // Ctrl+wheel over the thumbnails changes their size (as it zooms the page over the page).
    private void OnThumbWheel(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        var command = e.Delta.Y > 0 ? vm.LargerThumbnailsCommand : e.Delta.Y < 0 ? vm.SmallerThumbnailsCommand : null;
        if (command?.CanExecute(null) == true) command.Execute(null);
        e.Handled = true; // never scroll the list with Ctrl held, at the size limits either
    }

    private void UpdateThumbLayout()
    {
        if (DataContext is not MainViewModel vm || this.FindControl<ListBox>("ThumbList") is not { } list) return;
        if (list.ItemsPanelRoot is not VirtualizingWrapPanel wrap) return;
        // A thumbnail item is its box plus a fixed label and padding: rows are exact without a container per page.
        wrap.ItemHeightHintPropertyName ??= nameof(PageItemViewModel.ThumbHeight);
        wrap.ItemHeightHint ??= static item => item is PageItemViewModel page ? page.ThumbHeight : double.NaN;
        if (list.Bounds.Width <= 0) return;

        // One column at the panel's own width, so the document keeps the room; more once the splitter makes space
        // for them at the size the user chose. A short document that fits in one column stays in one at any width.
        var fits = vm.Pages.Count * ThumbnailSizes.ItemHeight(vm.ThumbnailSize) <= list.Bounds.Height;
        var columns = fits ? 1 : Math.Max(1, (int)(list.Bounds.Width / ThumbnailSizes.ColumnWidth(vm.ThumbnailSize)));
        wrap.ItemWidth = Math.Floor(list.Bounds.Width / columns);
    }

    // BodyGrid columns: 0 rail | 1 tool panel | 2 thumbnails | 3 splitter | 4 preview. Full screen hides all but the preview.
    private void ApplyPanelLayout()
    {
        if (DataContext is not MainViewModel vm) return;
        var cols = BodyGrid.ColumnDefinitions;
        var chrome = vm.ShowChrome;
        var thumbs = chrome && vm.IsThumbnailPanelOpen;
        _thumbSizeApplied = vm.ThumbnailSize;
        var thumbWidth = ThumbnailSizes.PanelWidth(vm.ThumbnailSize);
        if (!chrome && !_chromeHidden)
        {
            _chromeHidden = true;
            _thumbColumnWidth = cols[2].Width.Value; // as the splitter left it: it comes back after full screen
        }
        else if (chrome && _chromeHidden)
        {
            _chromeHidden = false;
            if (_thumbColumnWidth > 0) thumbWidth = _thumbColumnWidth;
        }
        cols[0].Width = new GridLength(chrome ? 56 : 0);
        cols[1].Width = new GridLength(chrome && vm.IsToolPanelOpen ? 220 : 0);
        // Built on first open. A Control child (not templated content) is kept when the view is detached and re-attached
        // (tab switch, split pane, other window); its DataContext is inherited from the view.
        if (vm.IsToolPanelOpen)
            ToolPanelHost.Child ??= ((Avalonia.Controls.Templates.IDataTemplate)ToolPanelHost.Resources["ToolPanelTemplate"]!).Build(vm);
        cols[2].MinWidth = thumbs ? ThumbnailSizes.PanelMinWidth(vm.ThumbnailSize) : 0;
        cols[2].Width = new GridLength(thumbs ? thumbWidth : 0);
        cols[3].Width = new GridLength(thumbs ? 5 : 0);
        PlaceViewBar(); // full screen: the docked bar gives its strip back to the page
    }

    private double _thumbColumnWidth;
    private bool _chromeHidden;

    private bool _wired;

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // Loaded fires again each time the tab is re-attached; wire up only once.
        if (_wired) return;
        _wired = true;
        StartupMarks.Mark("dv.loaded");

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
            thumbs.AddHandler(PointerWheelChangedEvent, OnThumbWheel, RoutingStrategies.Tunnel);
        }

        // Track the scroll viewport (for fit-width/height) and handle the wheel (Ctrl = zoom, edge = page flip).
        foreach (var scroll in new[] { PreviewScroll, ContinuousScroll, SpreadScroll })
        {
            scroll.GetObservable(Visual.BoundsProperty).Subscribe(new AnonymousObserver<Rect>(b =>
            {
                if (DataContext is MainViewModel vm) vm.UpdateViewportSize(b.Width, b.Height);
            }));
            scroll.AddHandler(PointerWheelChangedEvent, OnPreviewWheel, RoutingStrategies.Tunnel);
        }
        PreviewScroll.ScrollChanged += (_, _) => _lastScrollTick = Environment.TickCount64;
        SpreadScroll.ScrollChanged += (_, _) => _lastScrollTick = Environment.TickCount64;
        // In the two-page views a click on a page makes it the selected one (tools and page commands act on it).
        ContinuousItems.AddHandler(PointerPressedEvent, OnStackPagePressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        SpreadItems.AddHandler(PointerPressedEvent, OnStackPagePressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        WirePresentationPointer();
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
        flyout.Items.Add(MakeItem(loc["Menu.CreateFromImages"], vm.CreatePdfFromImagesCommand, "IconImage"));
        flyout.Items.Add(MakeItem(loc["Menu.Scan"], vm.AcquireFromScannerCommand));
        flyout.Items.Add(new Separator());

        flyout.Items.Add(MakeItem(loc["Menu.Save"], vm.SaveCommand, "IconSave", new KeyGesture(Key.S, KeyModifiers.Control)));
        flyout.Items.Add(MakeItem(loc["Menu.SaveAs"], vm.SaveAsCommand, gesture: new KeyGesture(Key.S, KeyModifiers.Control | KeyModifiers.Shift)));
        var saveOther = new MenuItem { Header = loc["Menu.SaveAsOther"], IsEnabled = vm.IsDocumentLoaded };
        saveOther.Items.Add(MakeItem(loc["Menu.SaveAsProfile"], vm.SaveAsProfileCommand));
        saveOther.Items.Add(MakeItem(loc["Menu.ReducedSize"], vm.CompressCommand));
        flyout.Items.Add(saveOther);
        var convert = new MenuItem { Header = loc["Menu.Convert"], IsEnabled = vm.IsDocumentLoaded, Icon = Glyph("IconExport") };
        foreach (var (key, format) in new[] { ("Menu.ConvertWord", "docx"), ("Menu.ConvertExcel", "xlsx"), ("Menu.ConvertPowerPoint", "pptx"), ("Menu.ConvertText", "txt"), ("Menu.ConvertHtml", "html") })
            convert.Items.Add(new MenuItem { Header = loc[key], Command = vm.ConvertCommand, CommandParameter = format });
        convert.Items.Add(MakeItem(loc["Menu.ConvertImages"], vm.ExportPageImagesCommand));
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
        security.Items.Add(MakeItem(loc["Menu.SecurityProperties"], vm.ShowSecurityPropertiesCommand));
        security.Items.Add(MakeItem(loc["Menu.RemoveHidden"], vm.RemoveHiddenInformationCommand));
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

        // Reopen the last session's tabs at the next start with no file; off also forgets the stored tab list.
        var restoreSession = new MenuItem
        {
            Header = loc["Menu.RestoreSession"],
            Icon = _settings.Settings.RestoreSession ? new TextBlock { Text = "✓" } : null,
        };
        restoreSession.Click += (_, _) =>
        {
            _settings.Settings.RestoreSession = !_settings.Settings.RestoreSession;
            if (TopLevel.GetTopLevel(this) is MainWindow window) window.SaveSession(); // stores or empties the list, and saves
            else _settings.Save();
        };
        preferences.Items.Add(restoreSession);

        // AI assistants: the app is also an MCP server (started with --mcp, see McpMode). The switch covers what an
        // assistant may do in this window; the second item gives the lines to paste into the assistant's settings.
        var assistant = new MenuItem { Header = loc["Menu.Assistant"] };
        var allowAssistant = new MenuItem
        {
            Header = loc["Menu.AssistantAllow"],
            Icon = _settings.Settings.AllowAssistantControl ? new TextBlock { Text = "✓" } : null,
        };
        allowAssistant.Click += (_, _) =>
        {
            _settings.Settings.AllowAssistantControl = !_settings.Settings.AllowAssistantControl;
            _settings.Save();
        };
        assistant.Items.Add(allowAssistant);
        var copyAssistantConfig = new MenuItem { Header = loc["Menu.AssistantCopyConfig"] };
        copyAssistantConfig.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(McpMode.ClientConfiguration());
            vm.StatusMessage = loc["Status.AssistantConfigCopied"];
        };
        assistant.Items.Add(copyAssistantConfig);
        preferences.Items.Add(assistant);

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
        preferences.Items.Add(BuildPageColorsMenu(vm)); // display only: never the document, printing or export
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
        OnPresentationKey(this, e);
        if (e.Handled) return true;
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
            case Key.Escape when vm.IsObjectEditMode:
                vm.IsObjectEditMode = false;
                e.Handled = true;
                break;
            // The object layer handles Del while focused; this covers focus lost to the busy overlay after an edit (the
            // window routes keys with no focus here). Not while typing, and the page list's own Del binding comes first.
            // Not from an open menu (Del there is the menu's own key), and an object that cannot be deleted is explained
            // as the layer's own handler does.
            case Key.Delete when vm.IsObjectEditMode && e.KeyModifiers == KeyModifiers.None && !InTextInput(e) && !InMenu(e):
                if (!vm.DeleteSelectedObjectCommand.CanExecute(null) && vm.SelectedObject is { } undeletable && !vm.IsBusy)
                    vm.ExplainNotDeletable(undeletable);
                RunShortcut(vm.DeleteSelectedObjectCommand, e);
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
            // View modes: not while typing (search box, form field, annotation text), where they would act on the
            // document behind the text being typed.
            case Key.D1 or Key.D2 or Key.D3 or Key.D4 or Key.D5 when e.KeyModifiers == KeyModifiers.Control && !InTextInput(e):
                RunShortcut(e.Key switch
                {
                    Key.D1 => vm.FitPageCommand,
                    Key.D2 => vm.FitWidthCommand,
                    Key.D3 => vm.FitHeightCommand,
                    Key.D4 => vm.ToggleSpreadCommand,
                    _ => vm.ToggleCoverAloneCommand,
                }, e);
                break;
            case Key.N when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && !InTextInput(e):
                RunShortcut(vm.CyclePageColorsCommand, e);
                break;
            case Key.F5 when e.KeyModifiers == KeyModifiers.None && !InTextInput(e):
            case Key.L when e.KeyModifiers == KeyModifiers.Control && !InTextInput(e):
                RunShortcut(vm.StartPresentationCommand, e);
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
            case Key.Escape when vm.IsFullScreen && !vm.IsPresenting: // last: a box, tool or find widget closes first
                vm.ToggleFullScreenCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    /// <summary>Focus is in a text input (or a control built on one, e.g. a numeric box).</summary>
    private static bool InTextInput(KeyEventArgs e) => (e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) is not null;

    /// <summary>The key comes from a menu item or from inside a context menu / popup.</summary>
    private static bool InMenu(KeyEventArgs e) =>
        e.Source is MenuItem
        || (e.Source as Visual) is { } v
           && (v.FindAncestorOfType<MenuItem>(includeSelf: true) is not null
               || v.FindAncestorOfType<ContextMenu>(includeSelf: true) is not null
               || v.FindAncestorOfType<Avalonia.Controls.Primitives.PopupRoot>(includeSelf: true) is not null);

    /// <summary>A shortcut's gesture is consumed even when its command can't run (the KeyBinding contract).</summary>
    private static void RunShortcut(ICommand command, KeyEventArgs e)
    {
        if (command.CanExecute(null)) command.Execute(null);
        e.Handled = true;
    }

    /// <summary>A click on a row of the find results goes to its match, also when it is already the current one
    /// (the selection does not change then, so the binding alone would do nothing).</summary>
    private void OnSearchResultReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left && DataContext is MainViewModel vm && sender is ListBox list
            && (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { } item)
            vm.GoToSearchResult(list.IndexFromContainer(item));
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
            // Plain wheel scrolls as usual; in single-page (or single-spread) view it also flips pages at the scroll edges.
            if (sender is ScrollViewer scroll && !ReferenceEquals(scroll, ContinuousScroll)) FlipPageAtEdge(vm, e, scroll);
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

    private void FlipPageAtEdge(MainViewModel vm, PointerWheelEventArgs e, ScrollViewer scroll)
    {
        if (e.Delta.Y == 0 || vm.SelectedPage is null) return;
        var down = e.Delta.Y < 0;
        var atEdge = down
            ? scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 1
            : scroll.Offset.Y <= 1;
        // The notch must arrive already at the edge, and not right after the scroll that got there.
        if (!atEdge || Environment.TickCount64 - _lastScrollTick < 250) return;

        // Next / previous page, or spread in the two-page view.
        var flip = down ? vm.NextPageCommand : vm.PreviousPageCommand;
        if (!flip.CanExecute(null)) return;
        _pendingEdge = down ? Edge.Top : Edge.Bottom;
        _lastScrollTick = Environment.TickCount64;
        flip.Execute(null);
        e.Handled = true;
    }

    // Once the new page's preview has laid out, show its top (flipped forward) or bottom (flipped back).
    private void ApplyPendingEdge()
    {
        var edge = _pendingEdge;
        if (edge == Edge.None) return;
        _pendingEdge = Edge.None;
        var scroll = DataContext is MainViewModel { ShowSpreadPage: true } ? SpreadScroll : PreviewScroll;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (edge == Edge.Top) scroll.ScrollToHome();
            else scroll.ScrollToEnd();
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    // ── Continuous view ───────────────────────────────────────────────────────

    private const double ContinuousMargin = 16, PageGap = MainViewModel.PageGap;

    private bool _followingScroll, _suppressSelect;

    // Rotation is a layout transform, so a sideways page takes its width as slot height.
    private static double ShownHeight(PageItemViewModel p) => Math.Abs(p.RotationAngle) % 180 > 1 ? p.DisplayWidth : p.DisplayHeight;

    private static double SlotHeight(PageItemViewModel p) => ShownHeight(p) + PageGap;

    /// <summary>Scrolls the stack so the selected page (or its two-page row) is at the top (thumbnail click, mode/zoom change).</summary>
    private void ScrollToSelectedPage()
    {
        if (DataContext is not MainViewModel { ShowContinuousPages: true, SelectedPage: { } selected } vm) return;
        var y = ContinuousMargin;
        if (!vm.IsSpreadView)
            foreach (var page in vm.Pages)
            {
                if (ReferenceEquals(page, selected)) break;
                y += SlotHeight(page);
            }
        else
        {
            var row = vm.StackIndexOf(selected);
            if (row < 0) return; // rows not rebuilt yet: the rebuild scrolls again
            for (var i = 0; i < row; i++)
            {
                var pages = vm.StackPagesAt(i);
                y += (pages.Count == 0 ? 0 : pages.Max(ShownHeight)) + PageGap;
            }
        }
        _suppressSelect = true;
        ContinuousScroll.Offset = new Vector(ContinuousScroll.Offset.X, y);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            // The virtualizing panel only estimates pages it has not laid out: with mixed page sizes the computed
            // offset can miss, so align on the selected page's real container once it is realized.
            var index = vm.StackIndexOf(selected);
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

    // The zoom the stack was last laid out at: a zoom change reports the new value only.
    private double _shownZoom = 1;

    /// <summary>A zoom change in the stack. A re-fit from a resize (or one a pending annotation held back) keeps what
    /// is at the top of the viewport; any other zoom change (the user's, a fit command, a mode change) brings the
    /// selected page to the top as before.</summary>
    private void OnStackZoomChanged(MainViewModel vm)
    {
        var oldZoom = _shownZoom;
        _shownZoom = vm.ZoomLevel;
        if (vm.ZoomKeepsPosition && vm.ShowContinuousPages && oldZoom > 0 && CaptureStackAnchor(vm, oldZoom) is { } anchor)
            KeepStackAnchor(vm, anchor);
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(ScrollToSelectedPage, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    // Unzoomed height of a stack item: a page as shown (rotation swaps its sides), or the taller page of a row.
    private static double[] StackBaseHeights(MainViewModel vm)
    {
        var heights = new double[vm.StackCount];
        for (var i = 0; i < heights.Length; i++)
        {
            var pages = vm.StackPagesAt(i);
            heights[i] = pages.Count == 0 ? 0 : pages.Max(p => Math.Abs(p.RotationAngle) % 180 > 1 ? p.BaseSize.Width : p.BaseSize.Height);
        }
        return heights;
    }

    /// <summary>What sits at the top of the viewport, still laid out at <paramref name="oldZoom"/>: read off the
    /// realized containers (exact with mixed page sizes), else worked out from the page sizes.</summary>
    private StackAnchor? CaptureStackAnchor(MainViewModel vm, double oldZoom)
    {
        var heights = StackBaseHeights(vm);
        if (heights.Length == 0) return null;
        if (ContinuousItems.ItemsPanelRoot is { } panel)
            foreach (var child in panel.Children)
            {
                if (!child.IsVisible || child.DataContext is not (PageItemViewModel or SpreadRow)) continue;
                if (child.TranslatePoint(default, ContinuousScroll) is not { } p) continue;
                var index = ContinuousItems.IndexFromContainer(child);
                if (index < 0) continue;
                var below = -p.Y; // how far the viewport top lies below the item's top
                if (index == 0 && below < 0) return new StackAnchor(-1, ContinuousScroll.Offset.Y, false);
                if (below < 0 || below >= child.Bounds.Height) continue;
                var height = Math.Max(0, child.Bounds.Height - PageGap);
                return below < height
                    ? new StackAnchor(index, height > 0 ? below / height : 0, false)
                    : new StackAnchor(index, below - height, true);
            }
        return StackScroll.Find(ContinuousScroll.Offset.Y, oldZoom, heights, ContinuousMargin, PageGap);
    }

    /// <summary>Puts <paramref name="anchor"/> back at the top of the viewport once the stack is laid out at the new
    /// zoom: the offset worked out from the page sizes first, then aligned on the anchor item's real container (the
    /// virtualizing panel only estimates the items it has not laid out). The selection does not follow the scroll.</summary>
    private void KeepStackAnchor(MainViewModel vm, StackAnchor anchor)
    {
        _suppressSelect = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var heights = StackBaseHeights(vm);
            var y = StackScroll.OffsetOf(anchor, vm.ZoomLevel, heights, ContinuousMargin, PageGap);
            ContinuousScroll.Offset = new Vector(ContinuousScroll.Offset.X, y);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (vm.ShowContinuousPages && anchor.Index >= 0 && anchor.Index < vm.StackCount)
                {
                    if (ContinuousItems.ContainerFromIndex(anchor.Index) is null) ContinuousItems.ScrollIntoView(anchor.Index);
                    if (ContinuousItems.ContainerFromIndex(anchor.Index) is { } container
                        && container.TranslatePoint(default, ContinuousScroll) is { } p)
                    {
                        var inItem = StackScroll.OffsetInItem(anchor, Math.Max(0, container.Bounds.Height - PageGap), 1);
                        var miss = p.Y + inItem; // 0 when the anchor is at the viewport top
                        if (Math.Abs(miss) > 1)
                            ContinuousScroll.Offset = new Vector(ContinuousScroll.Offset.X, ContinuousScroll.Offset.Y + miss);
                    }
                }
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _suppressSelect = false;
                    UpdateContinuousPages(select: false);
                }, Avalonia.Threading.DispatcherPriority.Background);
            }, Avalonia.Threading.DispatcherPriority.Background);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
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
        // An item of the stack is a page, or a row of one or two pages in the two-page view.
        var bestIndex = -1;
        var bestVisible = 0.0;
        int first = int.MaxValue, last = -1;
        foreach (var child in panel.Children)
        {
            if (!child.IsVisible || child.DataContext is not (PageItemViewModel or SpreadRow)) continue;
            if (child.TranslatePoint(default, ContinuousScroll) is not { } p) continue;
            var visible = Math.Min(p.Y + child.Bounds.Height - PageGap, viewport) - Math.Max(p.Y, 0);
            if (visible <= 0) continue;
            var index = ContinuousItems.IndexFromContainer(child);
            if (index < 0) continue;
            first = Math.Min(first, index);
            last = Math.Max(last, index);
            if (visible > bestVisible) { bestVisible = visible; bestIndex = index; }
        }
        if (last < 0) return;

        // On screen first, then the next screenful (the usual scroll direction), then the previous one.
        var ahead = last - first + 1;
        var count = vm.StackCount;
        var near = new List<PageItemViewModel>();
        for (var i = first; i <= Math.Min(last + ahead, count - 1); i++) near.AddRange(vm.StackPagesAt(i));
        for (var i = first - 1; i >= Math.Max(0, first - ahead); i--) near.AddRange(vm.StackPagesAt(i));
        vm.TrimPagePreviews(near); // before rendering: renders queued for pages no longer near are skipped
        foreach (var page in near) vm.EnsurePagePreview(page);

        // The most visible item's page; a row keeps the selection when it holds the selected page.
        var bestPages = vm.StackPagesAt(bestIndex);
        var best = bestPages.Contains(vm.SelectedPage!) ? vm.SelectedPage : bestPages.FirstOrDefault();
        if (!select || best is null || ReferenceEquals(best, vm.SelectedPage)) return;
        _followingScroll = true;
        vm.SelectedPage = best;
        _followingScroll = false;
        ThumbList.ScrollIntoView(best);
    }

    // ── View modes: options menu, two-page click, full screen, presentation, page colours ─────────────

    /// <summary>The view toolbar's options: fits, page layout, full screen, presentation and page colours. Built on
    /// click (like the File menu) so its check marks are current.</summary>
    private void OnViewOptionsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control anchor) return;
        var loc = Localizer.Instance;
        var flyout = new MenuFlyout { Placement = PlacementMode.Top };
        flyout.Items.Add(Item(loc["Zoom.FitPage"], vm.FitPageCommand, new KeyGesture(Key.D1, KeyModifiers.Control)));
        flyout.Items.Add(Item(loc["Zoom.FitWidth"], vm.FitWidthCommand, new KeyGesture(Key.D2, KeyModifiers.Control)));
        flyout.Items.Add(Item(loc["Zoom.FitHeight"], vm.FitHeightCommand, new KeyGesture(Key.D3, KeyModifiers.Control)));
        flyout.Items.Add(new Separator());
        flyout.Items.Add(Item(loc["View.Continuous"], vm.ToggleContinuousCommand, null, vm.IsContinuousView));
        flyout.Items.Add(Item(loc["View.TwoPage"], vm.ToggleSpreadCommand, new KeyGesture(Key.D4, KeyModifiers.Control), vm.IsSpreadView));
        var cover = Item(loc["View.CoverAlone"], vm.ToggleCoverAloneCommand, new KeyGesture(Key.D5, KeyModifiers.Control), vm.IsCoverAlone);
        cover.IsEnabled = vm.IsSpreadView;
        flyout.Items.Add(cover);
        flyout.Items.Add(new Separator());
        flyout.Items.Add(Item(loc["View.FullScreen"], vm.ToggleFullScreenCommand, new KeyGesture(Key.F11), vm.IsFullScreen));
        flyout.Items.Add(Item(loc["View.Presentation"], vm.StartPresentationCommand, new KeyGesture(Key.F5)));
        flyout.Items.Add(new Separator());
        flyout.Items.Add(BuildPageColorsMenu(vm));
        flyout.ShowAt(anchor);

        static MenuItem Item(string header, ICommand command, KeyGesture? gesture, bool? check = null) => new()
        {
            Header = header,
            Command = command,
            InputGesture = gesture,
            Icon = check == true ? new TextBlock { Text = "✓" } : null,
        };
    }

    /// <summary>Page colours submenu (view options and File › Preferences): the modes, then the custom colours.</summary>
    private static MenuItem BuildPageColorsMenu(MainViewModel vm)
    {
        var loc = Localizer.Instance;
        var menu = new MenuItem { Header = loc["PageColors.Title"] };
        ToolTip.SetTip(menu, loc["PageColors.Hint"]);
        foreach (var (mode, key) in new[]
                 {
                     (PageColorMode.Off, "PageColors.Off"), (PageColorMode.Night, "PageColors.Night"),
                     (PageColorMode.Sepia, "PageColors.Sepia"), (PageColorMode.Custom, "PageColors.Custom"),
                 })
            menu.Items.Add(new MenuItem
            {
                Header = loc[key],
                Command = vm.SetPageColorsCommand,
                CommandParameter = mode.ToString(),
                Icon = vm.CurrentPageColors == mode ? new TextBlock { Text = "✓" } : null,
            });
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = loc["PageColors.Choose"], Command = vm.ChooseCustomPageColorsCommand });
        menu.Items.Add(new MenuItem { Header = loc["PageColors.Cycle"], Command = vm.CyclePageColorsCommand,
                                      InputGesture = new KeyGesture(Key.N, KeyModifiers.Control | KeyModifiers.Shift) });
        return menu;
    }

    /// <summary>Asks for the custom paper and ink colours (#RRGGBB); null when cancelled.</summary>
    private static async Task<(Rgb Paper, Rgb Ink)?> PromptPageColorsAsync(Window owner, Rgb paper, Rgb ink)
    {
        var loc = Localizer.Instance;
        var dialog = new FormDialog(loc["PageColors.Choose"]);
        var paperBox = dialog.Add(loc["PageColors.Paper"], new TextBox { Text = paper.ToHex(), MaxLength = 7 });
        var inkBox = dialog.Add(loc["PageColors.Ink"], new TextBox { Text = ink.ToHex(), MaxLength = 7 });
        dialog.AddText(loc["PageColors.Hint"], hint: true);
        var error = dialog.AddText("", hint: true);
        if (!await dialog.ShowAsync(owner, validate: () =>
            {
                var ok = Rgb.TryParse(paperBox.Text, out _) && Rgb.TryParse(inkBox.Text, out _);
                error.Text = ok ? "" : loc["PageColors.Invalid"];
                return ok;
            }))
            return null;
        Rgb.TryParse(paperBox.Text, out var newPaper);
        Rgb.TryParse(inkBox.Text, out var newInk);
        return (newPaper, newInk);
    }

    /// <summary>Two-page views: a press on a page selects it (without scrolling the stack to it). The press goes on to the
    /// page's layers (text selection, links, fields).</summary>
    private void OnStackPagePressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainViewModel { IsSpreadView: true } vm) return;
        if ((e.Source as Visual)?.FindAncestorOfType<LayoutTransformControl>(includeSelf: true)?.DataContext is not PageItemViewModel page) return;
        _followingScroll = true;
        try { vm.SelectClickedPage(page); }
        finally { _followingScroll = false; }
    }

    // Full screen hides the page bar, and presentation the cursor, after this long without the pointer moving.
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(2.5);
    private static readonly Cursor NoCursor = new(StandardCursorType.None);
    private DispatcherTimer? _idleTimer;

    private void OnPointerActivity()
    {
        if (DataContext is not MainViewModel vm || !(vm.IsFullScreen || vm.IsPresenting)) return;
        ShowIdleHidden(true);
        _idleTimer?.Stop();
        _idleTimer?.Start();
    }

    /// <summary>Starts the idle timer in full screen and presentation, stops it (all shown) otherwise.</summary>
    private void UpdateIdleTimer()
    {
        var on = DataContext is MainViewModel vm && (vm.IsFullScreen || vm.IsPresenting);
        if (_idleTimer is null && on)
        {
            _idleTimer = new DispatcherTimer { Interval = IdleDelay };
            _idleTimer.Tick += (_, _) =>
            {
                _idleTimer?.Stop();
                // The page bar stays while the pointer or the keyboard is on it.
                if (DataContext is MainViewModel { IsPresenting: false } && (ViewBar.IsPointerOver || ViewBar.IsKeyboardFocusWithin)) return;
                ShowIdleHidden(false);
            };
        }
        ShowIdleHidden(true);
        _idleTimer?.Stop();
        if (on) _idleTimer?.Start();
    }

    private void ShowIdleHidden(bool show)
    {
        var vm = DataContext as MainViewModel;
        var hideBar = !show && vm is { IsFullScreen: true, IsPresenting: false };
        ViewBar.Opacity = hideBar ? 0 : 1;
        ViewBar.IsHitTestVisible = !hideBar;
        PresentationLayer.Cursor = !show && vm is { IsPresenting: true } ? NoCursor : Cursor.Default;
    }

    private void OnPresentingChanged(MainViewModel vm)
    {
        (TopLevel.GetTopLevel(this) as MainWindow)?.SetPresenting(this, vm.IsPresenting);
        UpdateIdleTimer();
        if (vm.IsPresenting) Dispatcher.UIThread.Post(() => PresentationLayer.Focus(), DispatcherPriority.Loaded);
    }

    private void WirePresentationPointer()
    {
        PresentationLayer.PointerPressed += (_, e) =>
        {
            if (DataContext is not MainViewModel { IsPresenting: true } vm) return;
            var point = e.GetCurrentPoint(PresentationLayer).Properties;
            if (point.IsLeftButtonPressed) vm.PresentationStep(+1);
            else if (point.IsRightButtonPressed) vm.PresentationStep(-1);
            e.Handled = true;
        };
        PresentationLayer.PointerWheelChanged += (_, e) =>
        {
            if (DataContext is not MainViewModel { IsPresenting: true } vm || e.Delta.Y == 0) return;
            vm.PresentationStep(e.Delta.Y < 0 ? +1 : -1);
            e.Handled = true;
        };
    }

    /// <summary>Presentation keys: Space / Page Down / Right / Down / Enter next (Shift+Space previous), Page Up / Left /
    /// Up / Backspace previous, Home / End, Esc / F5 / Ctrl+L leave. Every other key is swallowed so no editing shortcut
    /// runs behind the black screen; Alt combinations go on (Alt+F4 closes the window as usual).</summary>
    private void OnPresentationKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || DataContext is not MainViewModel { IsPresenting: true } vm) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Space when shift:
            case Key.PageUp or Key.Left or Key.Up or Key.Back:
                vm.PresentationStep(-1);
                break;
            case Key.Space or Key.PageDown or Key.Right or Key.Down or Key.Enter:
                vm.PresentationStep(+1);
                break;
            case Key.Home:
                vm.PresentationJump(toEnd: false);
                break;
            case Key.End:
                vm.PresentationJump(toEnd: true);
                break;
            case Key.Escape or Key.F5:
            case Key.L when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                vm.StopPresentationCommand.Execute(null);
                break;
        }
        e.Handled = true;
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

        // A tool with nothing to ask but its look draws with the options the command bar shows: no dialog.
        if (DataContext is MainViewModel vm && vm.ToolStyleFor(tool) is { } style) return style;

        var dialog = new AnnotationInputDialog(tool);
        var ok = await dialog.ShowDialog<bool>(Owner);
        return ok ? dialog.Result : null;
    }

    /// <summary>The active tool's full options (any colour, a fill colour of its own): the dialog, then the bar follows.</summary>
    private async void OnToolOptionsMoreClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel { HasToolOptions: true } vm) return;
        var dialog = new AnnotationInputDialog(vm.ActiveTool);
        if (await dialog.ShowDialog<bool>(Owner)) vm.RefreshToolOptions();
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
            await vm.ProtectCommand.ExecuteAsync(null);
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
        if (DataContext is MainViewModel { IsPresenting: true }) { RefuseDrag(e); return; }
        var hasFiles = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
        if (hasFiles && DataContext is MainViewModel vm) vm.IsDragOver = true;
        e.Handled = true;
    }

    // A presentation takes no drop: a dropped PDF would append pages to the document behind the black screen.
    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (DataContext is MainViewModel { IsPresenting: true }) RefuseDrag(e);
    }

    private static void RefuseDrag(DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.IsDragOver = false;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is MainViewModel dropVm) dropVm.IsDragOver = false;
        if (DataContext is MainViewModel { IsPresenting: true }) { RefuseDrag(e); return; }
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
