using System.ComponentModel;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Reactive;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App.Views;

/// <summary>Tabbed shell: every open document lives in its own <see cref="DocumentView"/> tab.</summary>
public partial class MainWindow : Window
{
    private readonly IServiceProvider _services;
    private readonly HashSet<DocumentView> _claimed = [];
    private Control? _captionSpacer;
    private Control? _tabStrip;

    // Split view: two tabs shown at once. Documents live in the panes (not in TabItem.Content), reachable via TabItem.Tag.
    private Grid? _splitHost;
    private Border? _paneA, _paneB;
    private Panel? _viewA, _viewB; // inside the panes: they host the views (see AttachView)
    private GridSplitter? _splitter;
    private TabItem? _splitLeft, _splitRight;
    private bool _splitStacked;

    // Windows are peers: tabs can be moved between them and the app exits when the last one closes.
    private static readonly List<MainWindow> Open = [];
    private readonly Dictionary<TabItem, PropertyChangedEventHandler> _hooks = [];

    /// <summary>The window the user is working in (falls back to the main window).</summary>
    public static MainWindow? Active => Open.FirstOrDefault(w => w.IsActive) ?? Open.FirstOrDefault();

    /// <summary>Exit: asks about unsaved changes in every window, then closes them all.</summary>
    public static async Task ExitAsync()
    {
        var all = Open.ToList();
        foreach (var w in all)
            if (!await w.ConfirmAllAsync()) return;
        Active?.KeepSessionForExit(); // every window's tabs, before they start closing
        foreach (var w in all) { w._closeConfirmed = true; w.Close(); }
    }
    private TabItem? _previousTab; // tab selected before the current one (right-click selects the clicked tab first)

    public MainWindow(IServiceProvider services)
    {
        StartupMarks.Mark("mw.ctor"); // the base constructor (native window) has run
        InitializeComponent();
        StartupMarks.Mark("mw.xaml");
        _services = services;
        if (Open.Count == 0) _sessionFrozen = false; // the first window of a run
        Tabs.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, Tabs)) return; // a list inside the shown document bubbles its own selection changes here
            if (e.RemovedItems.OfType<TabItem>().FirstOrDefault() is { } prev && Tabs.Items.Contains(prev)) _previousTab = prev;
            // Another tab came forward while presenting (a file forwarded by a second instance, an already open file
            // activated): the presentation ends, or the window would stay full screen with no presenter in view.
            if (_presenter is { } presenter && !ReferenceEquals(CurrentView, presenter))
            {
                SetPresenting(presenter, false);
                if (presenter.DataContext is MainViewModel presenting) presenting.IsPresenting = false;
            }
            if (_splitLeft is not null && Tabs.SelectedItem is TabItem sel && sel != _splitLeft && sel != _splitRight)
            {
                // Picking a tab outside the split replaces the pane that was active.
                var old = e.RemovedItems.OfType<TabItem>().FirstOrDefault();
                if (old is not null && old == _splitRight) _splitRight = sel; else _splitLeft = sel;
            }
            LayoutPanes();
            UpdateWindowTitle();
            (Tabs.SelectedItem as Control)?.BringIntoView();
            ScheduleSessionSave();
        };
        Tabs.TemplateApplied += (_, e) =>
        {
            StartupMarks.Mark("mw.template");
            if (e.NameScope.Find<Control>("PART_NewTab") is Button add) add.Click += (_, _) => OpenInTab();
            _captionSpacer = e.NameScope.Find<Control>("PART_CaptionSpacer");
            _tabStrip = e.NameScope.Find<Control>("PART_TabStrip");
            ApplyScreenChrome();
            _splitHost = e.NameScope.Find<Grid>("PART_SplitHost");
            _paneA = e.NameScope.Find<Border>("PART_PaneA");
            _paneB = e.NameScope.Find<Border>("PART_PaneB");
            _viewA = e.NameScope.Find<Panel>("PART_ViewA");
            _viewB = e.NameScope.Find<Panel>("PART_ViewB");
            _splitter = e.NameScope.Find<GridSplitter>("PART_Splitter");
            // Clicking inside a pane makes its document the active one (keyboard shortcuts, title, ribbon).
            foreach (var pane in new[] { _paneA, _paneB })
                pane?.AddHandler(PointerPressedEvent, (_, _) =>
                {
                    if (pane.Tag is TabItem t && Tabs.SelectedItem != t) Tabs.SelectedItem = t;
                }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            LayoutPanes();
            // The wheel scrolls the tab strip sideways when it overflows.
            if (e.NameScope.Find<Control>("PART_TabScroll") is ScrollViewer strip)
                strip.PointerWheelChanged += (_, w) =>
                {
                    strip.Offset = strip.Offset.WithX(strip.Offset.X - (w.Delta.Y + w.Delta.X) * 60);
                    w.Handled = true;
                };
        };
        KeyDown += (_, e) =>
        {
            // Presentation owns the keyboard (a key raised on the window when nothing has focus).
            if (_presenter is not null)
            {
                _presenter.HandleShortcut(e);
                return;
            }
            if (e.Key == Key.W && e.KeyModifiers.HasFlag(KeyModifiers.Control) && Tabs.SelectedItem is TabItem t)
            {
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) _ = CloseAllTabsAsync();
                else _ = CloseTabAsync(t);
                e.Handled = true;
                return;
            }
            // With no focused element (an overlay box rebuilt after an edit, a deleted item) or focus outside the
            // documents (a tab header) the key is raised on the window and never reaches a DocumentView, so hand it to
            // the selected one. A view the key already bubbled through has declined it: don't offer it twice.
            if (!e.Handled && (e.Source as Visual)?.FindAncestorOfType<DocumentView>(includeSelf: true) is null)
                CurrentView?.HandleShortcut(e);
        };
        AddTab();
        StartupMarks.Mark("mw.tab");
        Open.Add(this);
        Closed += (_, _) =>
        {
            _windowClosed = true;
            Open.Remove(this);
            foreach (var tab in Tabs.Items.OfType<TabItem>().ToList()) RetireTab(tab); // moved-out tabs are gone already
            OnClosedSession();
        };
        Closing += OnClosing;
        Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(FitCaptionButtons, Avalonia.Threading.DispatcherPriority.Loaded);
        if (StartupMarks.IsActive)
        {
            LayoutUpdated += OnFirstLayout;
            Loaded += (_, _) => StartupMarks.Mark("mw.loaded");
        }
    }

    private void OnFirstLayout(object? sender, EventArgs e)
    {
        LayoutUpdated -= OnFirstLayout;
        StartupMarks.Mark("layout");
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        StartupMarks.Mark("measure"); // first layout pass starts: styles and templates are applied
        return base.MeasureOverride(availableSize);
    }

    // Avalonia 12 draws the title and caption buttons itself when the client area is extended, and exposes no API to
    // trim them. Hide the title text (our tabs fill the strip) and the full-screen button, then reserve exactly the
    // width the remaining caption buttons take, measured from the decoration overlay.
    private void FitCaptionButtons()
    {
        Visual root = this;
        while (root.GetVisualParent() is { } parent) root = parent;
        Control? Part(string name) => root.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name);

        if (Part("PART_TitleTextPanel") is { } title) title.IsVisible = false;
        if (Part("PART_FullScreenButton") is { } fullScreen) fullScreen.IsVisible = false;
        if (Part("PART_OverlayPanel") is { } buttons && _captionSpacer is { } spacer)
            buttons.GetObservable(BoundsProperty).Subscribe(new AnonymousObserver<Rect>(b => spacer.Width = b.Width));
    }

    // ── Full screen and presentation ─────────────────────────────────────────

    // Full-screen reading (F11): this window only; the tab strip and every tab's ribbon and side panels hide.
    private bool _fullScreen;
    // The tab presenting (F5 / Ctrl+L): shown alone (a split pauses), full screen.
    private DocumentView? _presenter;
    // How the window was before full screen or presentation, put back exactly when both are over.
    private (WindowState State, PixelPoint Position, double Width, double Height)? _restore;
    private bool _changingState, _windowClosed;

    private bool InScreenMode => _fullScreen || _presenter is not null;

    /// <summary>F11: enters or leaves full-screen reading (not while presenting).</summary>
    public void ToggleFullScreen()
    {
        if (_presenter is not null) return;
        _fullScreen = !_fullScreen;
        if (_fullScreen) EnterScreenMode();
        else LeaveScreenMode();
        ApplyScreenChrome();
    }

    /// <summary>A tab starts or stops presenting: full screen with that tab alone, then back to how the window was.</summary>
    internal void SetPresenting(DocumentView view, bool presenting)
    {
        if (presenting)
        {
            if (_presenter is not null && !ReferenceEquals(_presenter, view) && _presenter.DataContext is MainViewModel other)
                other.IsPresenting = false; // one presentation per window
            _presenter = view;
            if (Tabs.Items.OfType<TabItem>().FirstOrDefault(t => ReferenceEquals(ViewOf(t), view)) is { } tab) Tabs.SelectedItem = tab;
            EnterScreenMode();
        }
        else
        {
            if (!ReferenceEquals(_presenter, view)) return;
            _presenter = null;
            if (!_fullScreen) LeaveScreenMode();
        }
        ApplyScreenChrome();
        LayoutPanes();
    }

    private void EnterScreenMode()
    {
        _restore ??= (WindowState, Position, Width, Height);
        _changingState = true;
        try { WindowState = WindowState.FullScreen; }
        finally { _changingState = false; }
    }

    private void LeaveScreenMode()
    {
        if (_restore is not { } r || _windowClosed) return;
        _restore = null;
        _changingState = true;
        try
        {
            WindowState = r.State is WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            if (r.State is not WindowState.Maximized)
            {
                Position = r.Position;
                Width = r.Width;
                Height = r.Height;
            }
        }
        finally { _changingState = false; }
    }

    /// <summary>Hides the tab strip and tells every tab whether its chrome shows.</summary>
    private void ApplyScreenChrome()
    {
        if (_tabStrip is not null) _tabStrip.IsVisible = !InScreenMode;
        foreach (var tab in Tabs.Items.OfType<TabItem>())
            if (ViewOf(tab)?.DataContext is MainViewModel vm) vm.IsFullScreen = InScreenMode;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Left full screen some other way (the system, a window manager key): leave the modes too, and don't move the
        // window back over what the user just did.
        if (change.Property != WindowStateProperty || _changingState || !InScreenMode || WindowState == WindowState.FullScreen) return;
        _restore = null;
        _fullScreen = false;
        if (_presenter?.DataContext is MainViewModel presenting) presenting.IsPresenting = false; // calls SetPresenting(false)
        _presenter = null;
        ApplyScreenChrome();
        LayoutPanes();
    }

    /// <summary>The document view of the selected tab.</summary>
    public DocumentView? CurrentView => ViewOf(Tabs.SelectedItem as TabItem);

    private static DocumentView? ViewOf(TabItem? item) => item?.Tag as DocumentView;

    // Context-menu conversions can arrive together (one launch per selected file): ask for save locations one at a time.
    private static readonly SemaphoreSlim ConvertGate = new(1, 1);

    /// <summary>Handles command-line arguments: files to open, optionally preceded by <c>--convert docx|txt|png</c>
    /// (open the file, then export it) or by <c>--combine</c> (combine the files into one new document).</summary>
    public void OpenArgs(IReadOnlyList<string> args)
    {
        string? convert = null;
        var combine = false;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--convert" && i + 1 < args.Count && args[i + 1] is "docx" or "txt" or "png") convert = args[++i];
            else if (args[i] == "--combine") combine = true;
            else if (combine) QueueCombine(args[i]);
            else OpenInTabWhenFound(args[i], convert, emptyTabIfMissing: false);
        }
    }

    // Explorer's "Combine with Hisui PDF" (#86) starts one launch per selected file, each forwarded to this process: the
    // files are gathered until none has arrived for CombineQuietTime, then combined in one new tab, in name order.
    private static readonly TimeSpan CombineQuietTime = TimeSpan.FromMilliseconds(1500);
    private static readonly List<string> CombineBatch = [];
    private static Avalonia.Threading.DispatcherTimer? _combineTimer;
    private static MainWindow? _combineTarget;

    private void QueueCombine(string path)
    {
        CombineBatch.Add(path);
        _combineTarget = this;
        if (_combineTimer is null)
        {
            _combineTimer = new Avalonia.Threading.DispatcherTimer { Interval = CombineQuietTime };
            _combineTimer.Tick += (_, _) =>
            {
                _combineTimer!.Stop();
                var paths = CombineOrder.Of(CombineBatch);
                CombineBatch.Clear();
                (Active ?? _combineTarget)?.CombineInTab(paths);
                _combineTarget = null;
            };
        }
        _combineTimer.Stop(); // restart the quiet time
        _combineTimer.Start();
    }

    /// <summary>Combines the <paramref name="paths"/> that exist (checked off the UI thread, in the order of the other
    /// opens) into one new unsaved document in an empty tab; a single one just opens.</summary>
    private void CombineInTab(IReadOnlyList<string> paths)
    {
        var checks = paths.Select(p => FileProbe.Shared.ExistsAsync(p)).ToList();
        var previous = _pendingOpens;
        _pendingOpens = CombineInOrderAsync();

        async Task CombineInOrderAsync()
        {
            await previous;
            try
            {
                var found = new List<string>(paths.Count);
                for (var i = 0; i < paths.Count; i++)
                    if (await checks[i]) found.Add(paths[i]);
                if (found.Count == 0) StartupMarks.PageAbandoned();
                else if (found.Count == 1) OpenInTab(found[0]);
                else if (ClaimEmptyTab().DataContext is MainViewModel vm) _ = vm.CombineFilesAsync(found);
            }
            catch (Exception ex)
            {
                _services.GetService<ILogger<MainWindow>>()?.LogError(ex, "Combining {Count} files failed", paths.Count);
            }
        }
    }

    // Opens waiting for their existence check, chained so tabs keep the order they were asked in. No link faults (each
    // logs its own failure), so one bad file neither stops the ones after it nor goes unreported.
    private Task _pendingOpens = Task.CompletedTask;

    /// <summary>Like <see cref="OpenInTab"/>, once a check off the UI thread (a dead network share takes the SMB
    /// timeout to answer) finds <paramref name="path"/>. A missing file opens nothing, or an empty tab with
    /// <paramref name="emptyTabIfMissing"/>. Files are checked at once but open in call order.</summary>
    public void OpenInTabWhenFound(string path, string? convert = null, bool emptyTabIfMissing = false)
    {
        var found = FileProbe.Shared.ExistsAsync(path);
        var previous = _pendingOpens;
        _pendingOpens = OpenInOrderAsync();

        async Task OpenInOrderAsync()
        {
            await previous;
            try
            {
                if (await found) OpenInTab(path, convert);
                else
                {
                    StartupMarks.PageAbandoned();
                    if (emptyTabIfMissing) OpenInTab();
                }
            }
            catch (Exception ex)
            {
                _services.GetService<ILogger<MainWindow>>()?.LogError(ex, "Opening {Path} in a tab failed", path);
            }
        }
    }

    /// <summary>Opens <paramref name="path"/> in the selected tab when it is empty, otherwise in a new tab, and
    /// optionally exports it to <paramref name="convert"/>. With no path, adds an empty tab.</summary>
    public void OpenInTab(string? path = null, string? convert = null)
    {
        // A file that is already open (or loading) is brought forward instead of loaded into a second tab. A --convert
        // request still loads its own copy: the export must not pick up the open tab's unsaved edits.
        if (path is not null && convert is null && ActivateExisting(path)) return;
        var view = path is null ? AddTab() : ClaimEmptyTab();
        if (path is not null && view.DataContext is MainViewModel vm)
            _ = OpenAndConvertAsync(vm, path, convert);
    }

    /// <summary>Shows a document made in the app (e.g. from images) as an unsaved document in an empty tab.</summary>
    public void OpenUnsavedInTab(byte[] pdf, string title)
    {
        if (ClaimEmptyTab().DataContext is MainViewModel vm) _ = vm.ShowUnsavedAsync(pdf, title);
    }

    /// <summary>An empty tab to load a document into (the current one first), else a new one; marked as claimed. Reusing
    /// an empty tab keeps it from sitting in front of the documents. Loading is async, so IsDocumentLoaded alone can't
    /// tell that a tab was just claimed by a previous file or is opening one itself.</summary>
    private DocumentView ClaimEmptyTab()
    {
        var empty = Tabs.Items.OfType<TabItem>().OrderBy(t => ReferenceEquals(t, Tabs.SelectedItem) ? 0 : 1)
            .FirstOrDefault(t => ViewOf(t) is { } v && !_claimed.Contains(v)
                                 && v.DataContext is MainViewModel { IsDocumentLoaded: false, IsBusy: false });
        if (empty is not null) Tabs.SelectedItem = empty;
        var view = ViewOf(empty) ?? AddTab();
        _claimed.Add(view);
        return view;
    }

    /// <summary>
    /// After a crash, kill or power loss: offers the recovery copies whose writing process is gone, in one dialog. Checked
    /// ones open as unsaved tabs, unchecked ones are deleted, Cancel keeps them all for the next start. Copies older than
    /// the store's limit are deleted first. Never throws.
    /// </summary>
    public async Task OfferRecoveryAsync()
    {
        if (MainViewModel.Recovery is not { } store) return;
        try
        {
            var (found, entries) = await Task.Run(() =>
            {
                store.RemoveStale();
                var all = store.List();
                return (all.Count, all.Where(e => !store.IsOwnerRunning(e)).ToList()); // a live process still owns its copies
            });
            if (found > 0)
                _services.GetService<ILogger<MainWindow>>()?.LogInformation("Recovery: {Found} copies found, {Offered} offered", found, entries.Count);
            if (entries.Count == 0) return;

            var loc = Localization.Localizer.Instance;
            var dialog = new FormDialog(loc["Recovery.Title"], 520);
            dialog.AddText(loc["Recovery.Message"]);
            var boxes = entries.Select(entry =>
            {
                var details = loc.Format("Recovery.Details", entry.Info.OriginalPath ?? loc["Recovery.NoFile"],
                    entry.SavedAtUtc.ToLocalTime().ToString("g", loc.Culture));
                var box = new CheckBox
                {
                    IsChecked = true,
                    Content = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = entry.Info.Title, Classes = { "body" }, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis },
                            new TextBlock { Text = details, Classes = { "dialog-hint" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                        },
                    },
                };
                return dialog.Add(null, box);
            }).ToList();
            dialog.AddText(loc["Recovery.Hint"], hint: true);
            if (!await dialog.ShowAsync(this, loc["Recovery.Restore"])) return;

            await _sessionRestore; // the last session's tabs first: a copy goes into the tab showing its original
            for (var i = 0; i < entries.Count; i++)
            {
                if (boxes[i].IsChecked != true) MainViewModel.DiscardRecovered(entries[i].Id);
                else if (RecoveryTabFor(entries[i].Info.OriginalPath).DataContext is MainViewModel vm) _ = vm.RestoreRecoveredAsync(entries[i]);
            }
        }
        catch (Exception ex)
        {
            _services.GetService<ILogger<MainWindow>>()?.LogError(ex, "Offering the recovered documents failed");
        }
    }

    private static async Task OpenAndConvertAsync(MainViewModel vm, string path, string? convert)
    {
        await vm.OpenPathAsync(path);
        if (convert is null || !vm.IsDocumentLoaded) return;

        await ConvertGate.WaitAsync();
        try { await vm.ConvertAsync(convert); }
        finally { ConvertGate.Release(); }
    }

    private DocumentView AddTab()
    {
        var view = _services.GetRequiredService<DocumentView>();
        AttachView(view);
        return view;
    }

    /// <summary>Creates a new window that adopts an existing document view (a tab moved out of another window).</summary>
    private static MainWindow CreateDetached(IServiceProvider services, DocumentView view, MainWindow from)
    {
        var w = new MainWindow(services);
        foreach (var t in w.Tabs.Items.OfType<TabItem>().ToList()) { w.Tabs.Items.Remove(t); w.RetireTab(t); } // drop its initial empty tab
        w.AttachView(view);
        w.Width = from.Width;
        w.Height = from.Height;
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Position = from.Position + new PixelPoint(40, 40);
        return w;
    }

    /// <summary>Moves a tab (document, unsaved changes and all) to a new window, or to <paramref name="target"/>.</summary>
    private void MoveTab(TabItem item, MainWindow? target)
    {
        if (ViewOf(item) is not { } view) return;
        if (target is null && Tabs.ItemCount < 2) return; // moving the only tab out would just rename the window
        if (item == _splitLeft || item == _splitRight) CloseSplit();
        _claimed.Remove(view);
        if (ReferenceEquals(_previousTab, item)) _previousTab = null; // would keep the view once closed over there
        if (_hooks.Remove(item, out var hook) && view.DataContext is MainViewModel vm) vm.PropertyChanged -= hook;
        if (ReferenceEquals(_presenter, view) && view.DataContext is MainViewModel presenting)
        {
            SetPresenting(view, false); // the view may be detached already when its view model reports it
            presenting.IsPresenting = false;
        }
        Tabs.Items.Remove(item);
        LayoutPanes(); // release the view from its pane before another window hosts it
        LogicalChildren.Remove(view); // and from this window (see AttachView)

        if (target is null) CreateDetached(_services, view, this).Show();
        else { target.AttachView(view); target.Activate(); }

        if (Tabs.ItemCount == 0) { _closeConfirmed = true; Close(); }
    }

    private TabItem AttachView(DocumentView view)
    {
        var vm = (MainViewModel)view.DataContext!;
        // The window is the view's logical parent for as long as the tab is here; the panes only move it visually. Leaving
        // the logical tree on each tab switch re-applied the styles of every control in the view and rebuilt every item
        // template (each page's thumbnail): about 0.4 s for a 500-page document. Before the tab goes in, so the pane
        // doesn't become the parent.
        LogicalChildren.Add(view);

        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 180, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        var close = new Button { Content = "✕", Padding = new(5, 2), Background = Avalonia.Media.Brushes.Transparent, BorderThickness = new(0), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var item = new TabItem { Tag = view, Content = new Border(), Header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { label, close } } };
        close.Click += (_, _) => _ = CloseTabAsync(item);
        var loc = Localization.Localizer.Instance;
        Avalonia.Automation.AutomationProperties.SetName(close, loc["Tab.Close"]);
        var closeThis = new MenuItem { Header = loc["Tab.Close"], InputGesture = new KeyGesture(Key.W, KeyModifiers.Control) };
        var closeOthers = new MenuItem { Header = loc["Tab.CloseOthers"] };
        var closeAll = new MenuItem { Header = loc["Tab.CloseAll"], InputGesture = new KeyGesture(Key.W, KeyModifiers.Control | KeyModifiers.Shift) };
        closeThis.Click += (_, _) => _ = CloseTabAsync(item);
        closeOthers.Click += async (_, _) =>
        {
            foreach (var other in Tabs.Items.OfType<TabItem>().Where(t => t != item).ToList())
                if (!await CloseTabAsync(other)) return;
        };
        closeAll.Click += (_, _) => _ = CloseAllTabsAsync();
        var splitSide = new MenuItem { Header = loc["Tab.SplitSide"] };
        var splitStacked = new MenuItem { Header = loc["Tab.SplitStacked"] };
        var splitSwitch = new MenuItem { Header = loc["Tab.SplitSwitch"] };
        var splitClose = new MenuItem { Header = loc["Tab.SplitClose"] };
        var moveNew = new MenuItem { Header = loc["Tab.MoveNewWindow"] };
        var moveOther = new MenuItem { Header = loc["Tab.MoveToWindow"] };
        moveNew.Click += (_, _) => MoveTab(item, null);
        splitSide.Click += (_, _) => StartSplit(item, stacked: false);
        splitStacked.Click += (_, _) => StartSplit(item, stacked: true);
        splitSwitch.Click += (_, _) => { _splitStacked = !_splitStacked; LayoutPanes(); };
        splitClose.Click += (_, _) => CloseSplit();
        var menu = new ContextMenu
        {
            Items = { closeThis, closeOthers, closeAll, new Separator(), splitSide, splitStacked, splitSwitch, splitClose,
                      new Separator(), moveNew, moveOther },
        };
        menu.Opening += (_, _) =>
        {
            splitSide.IsEnabled = splitStacked.IsEnabled = Tabs.ItemCount > 1;
            splitSwitch.IsEnabled = splitClose.IsEnabled = _splitLeft is not null;
            moveNew.IsEnabled = Tabs.ItemCount > 1;
            moveOther.Items.Clear();
            foreach (var w in Open.Where(w => !ReferenceEquals(w, this)))
            {
                var target = w;
                var entry = new MenuItem { Header = target.Title };
                entry.Click += (_, _) => MoveTab(item, target);
                moveOther.Items.Add(entry);
            }
            moveOther.IsVisible = moveOther.Items.Count > 0;
        };
        item.ContextMenu = menu;

        void Refresh()
        {
            close.Content = vm.HasUnsavedChanges ? "●" : "✕"; // unsaved marker, like an editor tab
            // An empty tab reads "New tab", not a second copy of the app name in front of the documents.
            label.Text = vm.Title.Contains(" — ") ? vm.Title[(vm.Title.IndexOf(" — ", StringComparison.Ordinal) + 3)..] : Localization.Localizer.Instance["Tab.New"];
            Avalonia.Automation.AutomationProperties.SetName(item, label.Text); // else a screen reader reads the header panel's type
            ToolTip.SetTip(item, vm.CurrentPath is { } p ? $"{Path.GetFileName(p)}\n{p}" : label.Text);
            if (ReferenceEquals(Tabs.SelectedItem, item)) UpdateWindowTitle();
        }
        PropertyChangedEventHandler hook = (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.Title) or nameof(MainViewModel.HasUnsavedChanges)) Refresh();
            if (e.PropertyName is nameof(MainViewModel.Title) or nameof(MainViewModel.SelectedPage) or nameof(MainViewModel.ZoomLevel)) ScheduleSessionSave();
        };
        vm.PropertyChanged += hook;
        _hooks[item] = hook;
        Refresh();

        vm.IsFullScreen = InScreenMode;
        Tabs.Items.Add(item);
        Tabs.SelectedItem = item;
        return item;
    }

    /// <summary>Closes a tab after offering to save unsaved changes; false when the user cancels. Closing the last tab
    /// closes the application, so that asks first (and offers to keep the window with an empty tab instead).</summary>
    private async Task<bool> CloseTabAsync(TabItem item)
    {
        var keepWindow = false;
        if (Tabs.ItemCount == 1 && Open.Count == 1 && _services.GetRequiredService<ISettingsService>() is { Settings.ConfirmCloseLastTab: true } settings)
        {
            var loc = Localization.Localizer.Instance;
            var hasDocument = ViewOf(item) is { DataContext: MainViewModel { IsDocumentLoaded: true } };
            string[] choices = hasDocument
                ? [loc["Dialog.Cancel"], loc["CloseLast.KeepOpen"], loc["CloseLast.Exit"]]
                : [loc["Dialog.Cancel"], loc["CloseLast.Exit"]];
            var (choice, dontAsk) = await FormDialog.ChooseWithCheckAsync(this, "Hisui PDF", loc["CloseLast.Message"],
                loc["CloseLast.DontAsk"], choices);
            if (choice < 1) return false;
            keepWindow = hasDocument && choice == 1;
            if (dontAsk)
            {
                settings.Settings.ConfirmCloseLastTab = false;
                settings.Save();
            }
        }

        if (!await ConfirmDiscardAsync(item)) return false;
        if (item == _splitLeft || item == _splitRight) CloseSplit(); // one of the two panes goes away
        Tabs.Items.Remove(item);
        RetireTab(item);
        if (Tabs.ItemCount == 0)
        {
            if (keepWindow) AddTab();
            else { _closeConfirmed = true; Close(); }
        }
        return true;
    }

    /// <summary>Save / Don't save / Cancel for a tab with unsaved changes. True when the tab may close.</summary>
    private async Task<bool> ConfirmDiscardAsync(TabItem item)
    {
        if (ViewOf(item) is not { DataContext: MainViewModel vm }) return true;
        // A value typed that was not written asks too (Save then keeps the tab open, showing why).
        if (!await vm.NeedsClosePromptAsync()) return true;

        Tabs.SelectedItem = item;
        var loc = Localization.Localizer.Instance;
        var name = vm.CurrentPath is { } p ? Path.GetFileName(p) : loc["Tab.New"];
        var choice = await FormDialog.ChooseAsync(this, "Hisui PDF", loc.Format("Unsaved.Message", name),
            loc["Dialog.Cancel"], loc["Unsaved.Discard"], loc["Unsaved.Save"]);
        if (choice == 1) vm.MarkChangesDiscarded(); // its recovery copy goes with the tab
        return choice switch
        {
            2 => await vm.SaveBeforeCloseAsync(),
            1 => true,
            _ => false,
        };
    }

    private bool _closeConfirmed;

    // Window close (title bar, Alt+F4, Exit): ask for every tab with unsaved changes first.
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeConfirmed) return;
        e.Cancel = true;
        if (!await ConfirmAllAsync()) return;
        KeepSessionIfLastWindow();
        _closeConfirmed = true;
        Close();
    }

    private async Task<bool> ConfirmAllAsync()
    {
        foreach (var tab in Tabs.Items.OfType<TabItem>().ToList())
            if (!await ConfirmDiscardAsync(tab)) return false;
        return true;
    }

    /// <summary>Closes every tab and leaves one empty tab (the window stays open).</summary>
    private async Task CloseAllTabsAsync()
    {
        foreach (var tab in Tabs.Items.OfType<TabItem>().ToList())
        {
            if (!await ConfirmDiscardAsync(tab)) return;
            if (tab == _splitLeft || tab == _splitRight) CloseSplit();
            Tabs.Items.Remove(tab);
            RetireTab(tab);
        }
        AddTab();
    }

    /// <summary>
    /// A tab gone for good (closed, or its window closed): drops this window's references to it and lets its view model
    /// release its document. Without it a closed tab stayed reachable (hook, previous-tab slot, the localizer's event)
    /// with its pages, renders and undo history. Not for a tab moved to another window: its document lives on there.
    /// </summary>
    private void RetireTab(TabItem item)
    {
        if (ReferenceEquals(_previousTab, item)) _previousTab = null;
        if (ViewOf(item) is not { } view) return;
        LogicalChildren.Remove(view); // see AttachView
        _claimed.Remove(view);
        if (view.DataContext is not MainViewModel vm) return;
        if (_hooks.Remove(item, out var hook)) vm.PropertyChanged -= hook;
        if (ReferenceEquals(_presenter, view))
        {
            SetPresenting(view, false); // the window comes back from full screen (the view is detached already)
            vm.IsPresenting = false;
        }
        vm.Close();
        ScheduleSessionSave();
    }

    /// <summary>Shows <paramref name="other"/> next to the current tab (or replaces the inactive pane when already split).</summary>
    private void StartSplit(TabItem other, bool stacked)
    {
        if (Tabs.SelectedItem is not TabItem current) return;
        if (current == other) // right-click selected the clicked tab: pair it with the one used before, else any other
            other = (_previousTab is { } p && Tabs.Items.Contains(p) ? p : null) ?? Tabs.Items.OfType<TabItem>().FirstOrDefault(t => t != current)!;
        if (other is null || current == other) return;
        _splitStacked = stacked;
        if (_splitLeft is null) { _splitLeft = current; _splitRight = other; }
        else if (current == _splitRight) _splitLeft = other;
        else _splitRight = other;
        LayoutPanes();
    }

    private void CloseSplit()
    {
        _splitLeft = _splitRight = null;
        LayoutPanes();
    }

    /// <summary>(Re)hosts the documents: the selected one alone, or the two split tabs in the chosen arrangement.</summary>
    private void LayoutPanes()
    {
        if (_splitHost is null || _paneA is null || _paneB is null || _viewA is null || _viewB is null || _splitter is null) return;

        _viewA.Children.Clear(); // detach first: a control can only have one visual parent
        _viewB.Children.Clear();

        var split = _splitLeft is not null && _splitRight is not null && _presenter is null; // a presentation shows its tab alone
        if (split && Tabs.Items.IndexOf(_splitLeft) > Tabs.Items.IndexOf(_splitRight))
            (_splitLeft, _splitRight) = (_splitRight, _splitLeft); // pane order follows tab order
        var first = split ? _splitLeft : Tabs.SelectedItem as TabItem;
        if (ViewOf(first) is { } viewA) _viewA.Children.Add(viewA);
        _paneA.Tag = first;
        if (split && ViewOf(_splitRight) is { } viewB) _viewB.Children.Add(viewB);
        _paneB.Tag = split ? _splitRight : null;
        _paneB.IsVisible = _splitter.IsVisible = split;

        _splitHost.ColumnDefinitions.Clear();
        _splitHost.RowDefinitions.Clear();
        // Reset placement first: stale row/column indices from the previous layout would overflow the cleared definitions.
        foreach (var c in new Control[] { _paneA, _splitter, _paneB }) { Grid.SetRow(c, 0); Grid.SetColumn(c, 0); }
        if (!split)
        {
        }
        else if (_splitStacked)
        {
            _splitHost.RowDefinitions.Add(new RowDefinition(1, GridUnitType.Star) { MinHeight = 160 });
            _splitHost.RowDefinitions.Add(new RowDefinition(5, GridUnitType.Pixel));
            _splitHost.RowDefinitions.Add(new RowDefinition(1, GridUnitType.Star) { MinHeight = 160 });
            Grid.SetRow(_paneA, 0); Grid.SetColumn(_paneA, 0);
            Grid.SetRow(_splitter, 1); Grid.SetColumn(_splitter, 0);
            Grid.SetRow(_paneB, 2); Grid.SetColumn(_paneB, 0);
            _splitter.ResizeDirection = GridResizeDirection.Rows;
        }
        else
        {
            _splitHost.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 320 });
            _splitHost.ColumnDefinitions.Add(new ColumnDefinition(5, GridUnitType.Pixel));
            _splitHost.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 320 });
            Grid.SetRow(_paneA, 0); Grid.SetColumn(_paneA, 0);
            Grid.SetRow(_splitter, 0); Grid.SetColumn(_splitter, 1);
            Grid.SetRow(_paneB, 0); Grid.SetColumn(_paneB, 2);
            _splitter.ResizeDirection = GridResizeDirection.Columns;
        }

        // Accent outline on the active pane so it is clear which document the shortcuts act on.
        var accent = this.TryFindResource("RibbonAccentBrush", ActualThemeVariant, out var b) && b is Avalonia.Media.IBrush br
            ? br : Avalonia.Media.Brushes.DodgerBlue;
        _paneA.BorderBrush = split && Tabs.SelectedItem == _splitLeft ? accent : Avalonia.Media.Brushes.Transparent;
        _paneB.BorderBrush = split && Tabs.SelectedItem == _splitRight ? accent : Avalonia.Media.Brushes.Transparent;
    }

    private void UpdateWindowTitle() =>
        Title = (CurrentView?.DataContext as MainViewModel)?.Title ?? "Hisui PDF";

    /// <summary>Selects the tab (in any window) that holds or is loading <paramref name="path"/> and brings its window
    /// to the front. False when no tab has it.</summary>
    public static bool ActivateExisting(string path)
    {
        foreach (var w in Open)
            foreach (var t in w.Tabs.Items.OfType<TabItem>())
                if (ViewOf(t)?.DataContext is MainViewModel vm && vm.IsShowingFile(path))
                {
                    w.Tabs.SelectedItem = t;
                    w.Bring();
                    return true;
                }
        return false;
    }

    /// <summary>Brings the window to the front (second launch / forwarded files).</summary>
    public void Bring()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
}
