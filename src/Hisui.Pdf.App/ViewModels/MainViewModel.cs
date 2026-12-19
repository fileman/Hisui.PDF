using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.App.Imaging;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Theming;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Collections;
using Hisui.Pdf.Core.IO;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>
/// Root view model for the main window. Owns the non-destructive <see cref="PdfDocumentSession"/> and
/// projects it onto the thumbnail strip and page preview. Page operations stay in lock-step with the
/// session by index; undo/redo treat the session as the source of truth and rebuild the projection.
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private readonly IPdfPageService _pageService;
    private readonly IPdfRenderer _renderer;
    private readonly IFileDialogService _dialogs;
    private readonly ISettingsService _settings;
    private readonly IPdfAnnotationService _annotations;
    private readonly IPdfFormService _forms;
    private readonly IPdfFormDetector _formDetector;
    private readonly IPdfCommentService _commentService;
    private readonly IPdfNavigationService _navigation;
    private readonly IPdfCompareService _compare;
    private readonly IPdfVisualComparer _visualComparer;
    private readonly IPdfRedactionService _redaction;
    private readonly IPdfConformanceService _conformance;
    private readonly IPdfSignatureService _signatures;
    private readonly IPdfOfficeExporter _office;
    private readonly IOcrLanguageStore _ocrLanguages;
    private readonly IPdfTextEditService _textEdit;
    private readonly IPdfTextExtractor _textExtractor;
    private readonly IPdfOcrService _ocr;
    private readonly IPdfOptimizer _optimizer;
    private readonly IPdfImageExtractor _imageExtractor;
    private readonly IPdfWordExporter _wordExporter;
    private readonly IPdfMetadataService _metadata;
    private readonly IPdfSecurityService _security;
    private readonly IPdfImageImporter _imageImporter;
    private readonly IPdfPageImageExporter _pageImageExporter;
    private readonly IPdfTextExporter _textExporter;
    private readonly IPdfAttachmentService _attachments;
    private readonly IPdfSanitizer _sanitizer;
    private readonly IPrintService _print;
    private readonly IWindowService _windows;
    private readonly ILocalizer _loc;
    private readonly Microsoft.Extensions.Logging.ILogger _log;

    private readonly Dictionary<(int Source, int Page), IImage> _thumbCache = [];
    private readonly LruCache<(int Source, int Page), IImage> _previewCache = new();
    private readonly Dictionary<(int Source, int Page), Task<IImage?>> _renderingPreviews = [];
    // The single-page preview's pending render; a newer selection cancels it (latest wins).
    private CancellationTokenSource? _selectionCts;
    // Page whose image (render or stand-in thumbnail) the single-page preview shows.
    private (int Source, int Page)? _shownKey;
    private IReadOnlySet<PageItemViewModel> _nearPages = new HashSet<PageItemViewModel>();
    private readonly SemaphoreSlim _previewGate = new(1, 1); // one full-size render at a time; "still near?" checked per turn
    private int _previewRendersPending;
    private CancellationTokenSource? _thumbCts;
    // Page sizes (points) per source, read up front so pages lay out (and the first one shows) without rendering.
    private readonly Dictionary<int, (byte[] Bytes, IReadOnlyList<PdfPageSize> Sizes)> _pageSizes = [];

    private PdfDocumentSession? _session;
    private CancellationTokenSource? _cts;
    // Cancelled when the tab closes; long form-field listings stop with it.
    private readonly CancellationTokenSource _closing = new();

    public MainViewModel(
        IPdfPageService pageService,
        IPdfRenderer renderer,
        IFileDialogService dialogs,
        ISettingsService settings,
        IPdfAnnotationService annotations,
        IPdfFormService forms,
        IPdfFormDetector formDetector,
        IPdfCommentService commentService,
        IPdfNavigationService navigation,
        IPdfCompareService compare,
        IPdfVisualComparer visualComparer,
        IPdfRedactionService redaction,
        IPdfConformanceService conformance,
        IPdfSignatureService signatures,
        IPdfOfficeExporter office,
        IOcrLanguageStore ocrLanguages,
        IPdfTextEditService textEdit,
        IPdfObjectEditService objectEdit,
        IPdfTextExtractor textExtractor,
        IPdfOcrService ocr,
        IPdfOptimizer optimizer,
        IPdfImageExtractor imageExtractor,
        IPdfWordExporter wordExporter,
        IPdfMetadataService metadata,
        IPdfSecurityService security,
        IPdfImageImporter imageImporter,
        IPdfPageImageExporter pageImageExporter,
        IPdfTextExporter textExporter,
        IPdfAttachmentService attachments,
        IPdfSanitizer sanitizer,
        IPrintService print,
        IWindowService windows,
        ILocalizer localizer,
        Microsoft.Extensions.Logging.ILogger<MainViewModel> log)
    {
        StartupMarks.Mark("vm.ctor"); // its services are built
        _pageService = pageService;
        _renderer = renderer;
        _dialogs = dialogs;
        _settings = settings;
        _isContinuousView = settings.Settings.ContinuousScroll;
        _isSpreadView = settings.Settings.TwoPageSpread;
        _isCoverAlone = settings.Settings.SpreadCoverAlone;
        _fitMode = Enum.TryParse<PageFitMode>(settings.Settings.FitMode, ignoreCase: true, out var fit) && Enum.IsDefined(fit) ? fit : PageFitMode.None;
        _alignToLast = settings.Settings.AlignToLastSelected;
        LoadThumbnailSize();
        _annotations = annotations;
        _forms = forms;
        _formDetector = formDetector;
        _commentService = commentService;
        _navigation = navigation;
        _compare = compare;
        _visualComparer = visualComparer;
        _redaction = redaction;
        _conformance = conformance;
        _signatures = signatures;
        _office = office;
        _ocrLanguages = ocrLanguages;
        _textEdit = textEdit;
        _objectEdit = objectEdit;
        _textExtractor = textExtractor;
        _ocr = ocr;
        _optimizer = optimizer;
        _imageExtractor = imageExtractor;
        _wordExporter = wordExporter;
        _metadata = metadata;
        _security = security;
        _imageImporter = imageImporter;
        _pageImageExporter = pageImageExporter;
        _textExporter = textExporter;
        _attachments = attachments;
        _sanitizer = sanitizer;
        _print = print;
        _windows = windows;
        _loc = localizer;
        _log = log;

        StatusMessage = _loc["Status.Ready"];
        LoadPageColors();

        // When the language changes, refresh the labels the view model computes itself. StatusMessage
        // holds a resolved snapshot, so re-resolve the idle text too (transient operation messages are
        // overwritten by the next operation anyway).
        // The localizer lives for the whole process: Close removes this handler, or it keeps a closed tab alive.
        _onLanguageChanged = (_, _) =>
        {
            OnPropertyChanged(nameof(PageInfo));
            OnPropertyChanged(nameof(PageCountLabel));
            OnPropertyChanged(nameof(SignatureBarText));
            RaiseObjectEditTextsChanged();
            RebuildCommentFilters(SelectedComment);
            if (!IsBusy) StatusMessage = _loc["Status.Ready"];
        };
        _loc.PropertyChanged += _onLanguageChanged;
        Live.RemoveAll(r => !r.TryGetTarget(out _));
        Live.Add(new WeakReference<MainViewModel>(this));

        Pages.CollectionChanged += (_, _) => { RaisePageInfoChanged(); RaisePageToolsCanExecute(); InvalidateSearch(); OnPagesChangedForSpreads(); };
        InitObjectEdit();
        // The recent list is filled by DocumentView when the tab comes into view (AttachedToVisualTree); building it
        // here too did the file checks and thumbnail rendering twice on every startup and new tab.
        StartupMarks.Mark("vm.end");
    }

    private readonly System.ComponentModel.PropertyChangedEventHandler _onLanguageChanged;

    // Tabs of every window (UI thread only). Weak, so a tab that never got closed can't be kept alive by this list.
    private static readonly List<WeakReference<MainViewModel>> Live = [];
    private bool _closed;

    /// <summary>
    /// Lets a closed tab's document go: unhooks it from the process-wide localizer (which kept every closed tab, its
    /// pages, caches and undo history alive), stops its background renders and closes its documents in the shared
    /// renderer, except a buffer another open tab still uses. A tab moved to another window is not closed. Not
    /// IDisposable on purpose: the DI container would then hold every (transient) view model until exit.
    /// </summary>
    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _refitTimer?.Stop();
        Live.RemoveAll(r => !r.TryGetTarget(out var vm) || ReferenceEquals(vm, this));
        _loc.PropertyChanged -= _onLanguageChanged;
        // A save/export/OCR running when the tab closes finishes and writes its output; only an open in progress (nothing
        // to lose) is cancelled. While a path is opening, the busy operation is that open (OpenPathAsync starts only
        // when not busy).
        if (OpeningPath is not null) _cts?.Cancel();
        _thumbCts?.Cancel();
        _thumbnailsCts?.Cancel(); // the start screen's: a waiting one would hold the process-wide thumbnail turn
        _signatureCts?.Cancel();
        _selectionCts?.Cancel();
        _objectListCts?.Cancel();
        _closing.Cancel();
        RememberPosition(); // a recent file reopens where it was left
        CloseRecovery();
        var buffers = OpenBuffers().ToList();
        _previewCache.Clear();
        _thumbCache.Clear();
        _pageSizes.Clear();
        _pageGeometry.Clear();
        ClearPageDataCaches();
        _sourcePasswords.Clear(); // a write still running took what it needs when it started
        ReleaseBuffers(buffers);
    }

    /// <summary>Buffers this tab may have open in the renderer: its sources, and the ones its page sizes and page
    /// overlays were read from (older versions while an edit's re-read is pending).</summary>
    private IEnumerable<byte[]> OpenBuffers()
    {
        if (_session is { } session)
            foreach (var id in session.SourceIds.ToList()) yield return session.GetSource(id);
        foreach (var known in _pageSizes.Values) yield return known.Bytes;
        foreach (var page in Pages)
            if (page.OverlaySource is { } overlay) yield return overlay;
    }

    /// <summary>Closes <paramref name="buffers"/> in the shared renderer unless another open tab uses the same array
    /// (reference identity: each tab reads its own copy of a file). Off the UI thread: closing waits for the render in
    /// progress, which can take seconds on a heavy page.</summary>
    private void ReleaseBuffers(IEnumerable<byte[]> buffers)
    {
        var unused = new HashSet<byte[]>(buffers, ReferenceEqualityComparer.Instance);
        foreach (var weak in Live)
            if (weak.TryGetTarget(out var other) && !ReferenceEquals(other, this) && !other._closed)
                unused.ExceptWith(other.OpenBuffers());
        if (unused.Count == 0) return;
        _ = Task.Run(() =>
        {
            foreach (var bytes in unused) _renderer.Release(bytes);
        });
    }

    private readonly PageList _pages = new();
    public ObservableCollection<PageItemViewModel> Pages => _pages;

    [ObservableProperty] private string _title = "Hisui PDF";
    [ObservableProperty] private string _statusMessage = "Pronto";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _canCancel;
    [ObservableProperty] private IImage? _previewImage;
    [ObservableProperty] private double _previewRotationAngle;
    [ObservableProperty] private PageItemViewModel? _selectedPage;

    /// <summary>True while a file is being dragged over the window — drives the drop-target highlight.</summary>
    [ObservableProperty] private bool _isDragOver;

    private bool HasDocument => _session is not null && Pages.Count > 0;

    /// <summary>Public mirror of <see cref="HasDocument"/> for view bindings (e.g. enabling the find bar).</summary>
    public bool IsDocumentLoaded => HasDocument;

    /// <summary>True when no document is open — drives the empty-state / onboarding panel.</summary>
    public bool ShowEmptyState => !HasDocument;
    private bool CanEditSelected => HasDocument && SelectedPage is not null;
    private bool CanUndo => _session?.CanUndo ?? false;
    private bool CanRedo => _session?.CanRedo ?? false;

    partial void OnSelectedPageChanged(PageItemViewModel? value)
    {
        Pending = null; // a box placed on the previous page must not land on this one
        RaisePageInfoChanged();
        RaisePageToolsCanExecute();
        UpdateCurrentSpread(); // the single-spread view follows the selection by spread
        _ = UpdatePreviewAsync(value);
        RecomputeHighlights(); // refreshed again by the preview-size push once the new page lays out
    }

    // ── Commands ────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task OpenAsync()
    {
        var paths = await _dialogs.OpenPdfsAsync();
        if (paths.Count == 0) return;
        await OpenHereOrInNewTabAsync(paths[0]);
        foreach (var extra in paths.Skip(1)) _windows.OpenWindow(extra); // one window per additional file
    }

    /// <summary>Opens <paramref name="path"/> (or selects the tab that has it) in this tab, unless this tab holds unsaved
    /// changes: replacing the document would silently lose them (and its recovery copy), so it opens in a new tab.</summary>
    private async Task OpenHereOrInNewTabAsync(string path)
    {
        if (_windows.ActivateExisting(path)) return;
        await FlushFieldEditAsync(); // field text still being typed counts as unsaved
        if (HasUnsavedChanges) _windows.OpenWindow(path);
        else await OpenPathAsync(path);
    }

    /// <summary>Opens a new, empty document window (multi-window).</summary>
    [RelayCommand]
    private void NewWindow() => _windows.OpenWindow();

    /// <summary>Picks a PDF and opens it in its own new window, leaving the current document untouched.</summary>
    [RelayCommand]
    private async Task OpenInNewWindowAsync()
    {
        foreach (var path in await _dialogs.OpenPdfsAsync())
            _windows.OpenWindow(path);
    }

    /// <summary>Opens a specific file. Used by the Open command, command-line args and drag-drop.</summary>
    public Task OpenPathAsync(string path) => OpenPathAsync(path, null, fromSession: false);

    /// <summary>Opens <paramref name="path"/> at <paramref name="position"/>, or with none where the file was left
    /// when it was last open (<see cref="AppSettings.RecentPositions"/>), else at its first page.
    /// <paramref name="fromSession"/>: a tab of the last session reopened at startup, which never asks for a password
    /// (a file that needs one stays closed).</summary>
    internal async Task OpenPathAsync(string path, ReadingPosition? position, bool fromSession)
    {
        if (IsBusy) return; // RunBusyAsync would skip it anyway; don't advertise a path that is not loading
        RememberPosition(); // of the document this tab shows until now
        OpeningPath = path;
        _openingPosition = position ?? RememberedPosition(path);
        _noPasswordPrompt = fromSession;
        try { await OpenPathCoreAsync(path, _openingPosition); }
        finally
        {
            OpeningPath = null;
            _openingPosition = null;
            _noPasswordPrompt = false;
        }
    }

    /// <summary>File being loaded into this tab right now (null when idle). With <see cref="CurrentPath"/> it lets a
    /// second open of the same file select this tab instead of loading another copy.</summary>
    public string? OpeningPath { get; private set; }

    /// <summary>True when this tab holds, or is loading, <paramref name="path"/>.</summary>
    public bool IsShowingFile(string path) =>
        SamePath(_currentPath, path) || SamePath(OpeningPath, path);

    private static bool SamePath(string? a, string b)
    {
        if (a is null) return false;
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private async Task OpenPathCoreAsync(string path, ReadingPosition? position)
    {
        StartupMarks.Mark("open");
        await RunBusyAsync(_loc["Status.Opening"], async ct =>
        {
            var loaded = await ReadAndDecryptAsync(path, ct);
            StartupMarks.Mark("open.read");
            if (loaded is null) { StatusMessage = _loc["Status.OpenCancelledEncrypted"]; return; }
            var (bytes, wasEncrypted, stamp, zone, security, restrictionsRemoved, fileBytes, password) = loaded.Value;
            var decrypted = wasEncrypted || restrictionsRemoved;

            await ShowNewDocumentAsync(bytes, () =>
            {
                // A decrypted copy is not the bytes that were signed: its signatures are checked against the file as read
                // (kept in memory for that, while the document is that copy unchanged), and a save asks before losing them.
                if (decrypted) _decryptedFrom = (bytes, fileBytes);
                CheckSignatures(bytes, decrypted, decrypted ? fileBytes : null);
                // Save goes to Save As: never write the unrestricted copy over the restricted file unasked.
                _restrictionsRemoved = restrictionsRemoved;
                // With the swap, not after the awaits below: an open cancelled or failing from here on must not leave
                // decrypted content marked as plain (recovery copies would write it to disk). Also enables "remove
                // password" only for once-encrypted files.
                SetOpenedFromEncrypted(wasEncrypted);
                _sourcePasswords[_firstSourceId] = password; // the PDFs written from it get the same open password
                _openedSecurity = new(path, stamp, security, restrictionsRemoved); // what the Security view shows, while the file stays as read
                // Also with the swap: an open cancelled from here on must not leave the previous file's path (a plain
                // Save would write this document over it).
                _currentPath = path; // before Title: the tab tooltip reads it when Title changes
                _originalStamp = stamp; // the file as read: what a restore of this tab's copies compares with
                Title = $"Hisui PDF — {Path.GetFileName(path)}";
            }, ct, new SourceZone(zone));
            StartupMarks.Mark("open.shown");
            _settings.AddRecentFile(path);
            FileProbe.Shared.Forget(path); // just read: show its current size, not a stored "not found"
            RefreshRecentFiles();
            // Show the page right away (the first, or the one the file was left at); thumbnails fill in behind it.
            ApplyPosition(position);
            await RenderThumbnailsAsync(ct);
            // Once, on open: the file on disk keeps its restrictions, what is saved from here has none.
            if (restrictionsRemoved) StatusMessage = _loc["Status.OpenedWithoutRestrictions"];
        });
        if (!IsDocumentLoaded) StartupMarks.PageAbandoned(); // failed or cancelled: no startup page line to wait for
    }

    /// <summary>
    /// Replaces this tab's document with <paramref name="bytes"/> (a new session, no unsaved changes) and lays its pages
    /// out. <paramref name="afterSwap"/> runs synchronously right after the new session replaces the old one (and the
    /// previous document's signature check is dropped): what must hold for the new session even when the open is
    /// cancelled from there on, such as its signature check (a save must know about its signatures) and its encrypted
    /// flag.
    /// </summary>
    /// <param name="zone">The Mark of the Web of the file <paramref name="bytes"/> were read from (a null
    /// <see cref="SourceZone.Zone"/>: the file had none), or for a restored recovery copy the zone its entry recorded (the
    /// original's, merged in later by VerifyOriginal). Null when unknown: made in the app, or a copy that recorded none.</param>
    private async Task ShowNewDocumentAsync(byte[] bytes, Action afterSwap, CancellationToken ct, SourceZone? zone = null)
    {
        var (count, labels) = await _pageService.ReadPageCountAndLabelsAsync(bytes, ct);

        _thumbCts?.Cancel();
        var superseded = OpenBuffers().ToList(); // the document this tab showed until now
        _session = new PdfDocumentSession();
        var sourceId = _session.AddSource(bytes, count);
        _session.SetInitialPageLabels(sourceId, labels); // the file's own: no edit, and a save keeps its /PageLabels
        _sourceZones.Clear(); // the previous document's sources
        _sourcePasswords.Clear(); // likewise: their files' open passwords go with them
        _firstSourceId = sourceId;
        if (zone is { } z) _sourceZones[sourceId] = z.Zone;
        _savedVersion = _session.Version;
        _pageGeometry.Clear();
        _thumbCache.Clear();
        _previewCache.Clear();
        _shownKey = null; // page keys restart at (0, 0): the previous document's page 1 is not this one's
        _refitOnShow = true; // a saved fit applies to the new document's first page, in continuous view too
        _pageSizes.Clear();
        ClearPageDataCaches();
        ResetSignatureBar(); // the previous document's signatures (and a check still running for them)
        ForgetRecoveryEntry(); // its recovery copy was of the document this tab showed until now; before afterSwap,
                               // which may set the new document's (a restore)
        _openedSecurity = null; // the previous file's; an open sets the new one's in afterSwap
        _decryptedFrom = null; // likewise
        _restrictionsRemoved = false;
        afterSwap();
        ReleaseBuffers(superseded);
        // Pages show even when the open is cancelled during the size read: the swap already happened.
        try { await LoadPageSizesAsync(ct); }
        finally { SyncPagesFromSession(); }
    }

    /// <summary>Handles files dropped onto the main window. Opens first file; merges the rest.</summary>
    public async Task DropFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;

        if (_session is null)
        {
            if (paths.Count == 1 && _windows.ActivateExisting(paths[0])) return;
            await OpenPathAsync(paths[0]);
            for (var i = 1; i < paths.Count; i++)
                await AddExistingPathAsync(paths[i]);
        }
        else
        {
            foreach (var path in paths)
                await AddExistingPathAsync(path);
        }
    }

    [RelayCommand]
    private async Task AddFilesAsync()
    {
        if (_session is null)
        {
            await OpenAsync();
            return;
        }

        var path = await _dialogs.OpenPdfAsync();
        if (path is null) return;
        await InsertFromPathAsync(path); // asks where (and which of its pages); a file dropped on the window is appended
    }

    /// <summary>Path of the file the document was opened from or last saved to; null for a new/merged document.</summary>
    private string? _currentPath;

    /// <summary>The document is PDFium's decrypted copy of a file with permission restrictions, not saved yet: Save asks
    /// for a name (see <see cref="SaveAsync"/>).</summary>
    private bool _restrictionsRemoved;

    /// <summary>Full path of the open file (null for a new/merged document).</summary>
    public string? CurrentPath => _currentPath;

    /// <summary>Saves over the current file. Falls back to Save As when there is no file yet, or when the
    /// original was password-protected or had permission restrictions the working copy no longer has (overwriting it
    /// would silently strip the protection).</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task SaveAsync()
    {
        if (!HasDocument) return;
        if (_currentPath is null || _openedFromEncrypted || _restrictionsRemoved)
        {
            await SaveAsAsync();
            return;
        }
        await SaveToAsync(_currentPath);
    }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task SaveAsAsync()
    {
        if (!HasDocument) return;

        var path = await _dialogs.SavePdfAsync(SaveAsName);
        if (path is null) return;
        await SaveToAsync(path);
    }

    private async Task SaveToAsync(string path)
    {
        if (IsBusy) return; // RunBusyAsync would skip it anyway; don't ask about signatures for a save that won't run
        // Part of what is saved, so part of "was the signed document changed?". Not written (refused, failed,
        // overtaken): nothing is saved, and the status bar keeps saying why.
        if (!await FlushFieldEditAsync()) return;
        if (await ConfirmSignatureLossAsync() is not { } lossAccepted) return;
        // The Mark of the Web the file gets: the most restrictive of its sources' (taken here, on the UI thread) and, over
        // the same file, of its own (the move below would drop that).
        var sourcesZone = MostRestrictiveSourceZone();
        // The field values not written that the save is for (the document saved as shown); one
        // refused while it runs (busy) is not in the file and stays unsaved, and told.
        var unappliedBefore = _unappliedFieldEditCount;
        await RunBusyAsync(_loc["Status.Saving"], async ct =>
        {
            var leftOut = new LeftOutContentReport(); // deleted pages
            // The version the bytes are built from, recorded as saved once they are written.
            // Built from a copy of the document as it is now (as the recovery copy is): the build
            // reads it on the thread pool, and an undo or a field write meanwhile would be in the file under the version
            // taken here (undo, then redo: the file holds the undone state, taken for saved).
            var copy = _session!.CopyCurrent();
            var version = copy.Version;
            var bytes = await _pageService.BuildFromSessionAsync(copy, ct, leftOut);
            var sameFile = SamePath(_currentPath, path);
            // Write beside the target (a temporary file of its own) and swap, so a failure mid-write never leaves a
            // truncated original; an error names the target.
            var stamp = await Task.Run(() =>
            {
                FileStamp? written = null;
                ReplacingFile.Write(path, bytes, temp =>
                {
                    MarkFile(temp, sameFile ? ZoneIdentifier.MostRestrictive([ReadZone(path), sourcesZone]) : sourcesZone);
                    written = FileStamp.TryOf(temp); // after the mark: writing the stream may touch the file's times
                });
                // The move keeps the stamp; a file that no longer has it (written again already) gets none: unknown.
                return written is { } w && FileStamp.TryOf(path) == w ? w : (FileStamp?)null;
            }, ct);
            FileProbe.Shared.Forget(path); // size and write time changed

            _currentPath = path;
            _originalStamp = stamp; // the file as written: what a restore of this tab's later copies compares with
            Title = $"Hisui PDF — {Path.GetFileName(path)}";
            _savedVersion = version;
            _unappliedFieldEdits.RemoveAll(u => u.Seq < unappliedBefore); // the user saved the document as shown, the fields' values as they are
            DeleteRecoveryEntry(); // saved: nothing left to recover
            _signatureBarDismissed = false; // a new file on disk: its signatures are worth showing again
            NoteSignatureLoss(lossAccepted); // written: don't ask again for this document
            _decryptedFrom = null; // the file is now these bytes: the encrypted one read at open no longer counts
            _restrictionsRemoved = false; // the file written is unrestricted already: Save may write over it
            CheckSignatures(bytes, decrypted: false); // describe the signatures of the file as written
            OnPropertyChanged(nameof(HasUnsavedChanges));
            StatusMessage = LeftOutNotice(_loc.Format("Status.Saved", Path.GetFileName(path)), leftOut);
            if (HasUnappliedFieldEdit) // one refused while saving: still told
                StatusMessage += " " + _unappliedFieldEdits.Last(u => ReferenceEquals(u.Session, _session)).Status;
        });
    }

    private long _savedVersion;

    /// <summary>Edits made since the document was opened or last saved (undoing back to that point clears it). Also a field value typed that was not written (<see cref="HasUnappliedFieldEdit"/>).</summary>
    public bool HasUnsavedChanges => _session is not null &&
        (_session.Version != _savedVersion || _pendingFieldEdit is not null || HasUnappliedFieldEdit);

    /// <summary>Field values typed or chosen that were not written (refused, failed, overtaken), with the document,
    /// the widget and the status that said so; until the document is saved (or that widget's value is written
    /// later). The editors show the source's value again, but the user meant another: closing asks, and Save in that
    /// prompt does not close the tab over it.</summary>
    private readonly List<(PdfDocumentSession Session, (int Source, int Page, int AnnotIndex) Widget, string Status, long Seq)> _unappliedFieldEdits = [];

    /// <summary>How many unapplied field edits were recorded so far (each entry's <c>Seq</c>), so a save forgets
    /// only those recorded before it started.</summary>
    private long _unappliedFieldEditCount;

    /// <summary>A field value typed in this document was not written and the document was not saved since.</summary>
    public bool HasUnappliedFieldEdit => _unappliedFieldEdits.Any(u => ReferenceEquals(u.Session, _session));

    /// <summary>Records a value of <paramref name="page"/>'s widget <paramref name="annotIndex"/> not written in
    /// <paramref name="session"/> (captured before the write), with the status now shown.</summary>
    private void RecordUnappliedFieldEdit(PdfDocumentSession session, PageItemViewModel page, int annotIndex)
    {
        var widget = (page.SourceDocumentId, page.SourcePageIndex, annotIndex);
        _unappliedFieldEdits.RemoveAll(u => !ReferenceEquals(u.Session, _session) || u.Widget == widget);
        if (ReferenceEquals(session, _session)) _unappliedFieldEdits.Add((session, widget, StatusMessage, _unappliedFieldEditCount++));
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    /// <summary>That widget's value was written since: what was typed before is no longer
    /// unsaved intent.</summary>
    private void ForgetUnappliedFieldEdit(PdfDocumentSession session, PageItemViewModel page, int annotIndex)
    {
        var widget = (page.SourceDocumentId, page.SourcePageIndex, annotIndex);
        if (_unappliedFieldEdits.RemoveAll(u => ReferenceEquals(u.Session, session) && u.Widget == widget) > 0)
            OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    /// <summary>For a close: writes a field value still being typed and tells whether the user must be asked
    /// (unsaved changes, or a value typed that was not written).</summary>
    public async Task<bool> NeedsClosePromptAsync() => !await FlushFieldEditAsync() || HasUnsavedChanges;

    /// <summary>Saves for a close prompt; true when nothing unsaved is left (false: Save As cancelled or failed). False, nothing saved, when a field value typed was not written: the tab stays, showing the source's value and
    /// why.</summary>
    public async Task<bool> SaveBeforeCloseAsync()
    {
        if (!await FlushFieldEditAsync()) return false;
        if (HasUnappliedFieldEdit)
        {
            StatusMessage = _unappliedFieldEdits.Last(u => ReferenceEquals(u.Session, _session)).Status;
            return false;
        }
        if (!HasUnsavedChanges) return true;
        await SaveCommand.ExecuteAsync(null);
        return !HasUnsavedChanges;
    }

    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private void RotateRight() => Rotate(PageRotation.Clockwise90);

    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private void RotateLeft() => Rotate(PageRotation.CounterClockwise90);

    /// <summary>Rotates every selected page (one undo step).</summary>
    private void Rotate(PageRotation delta)
    {
        if (_session is null || SelectedPage is null) return;
        var indices = TargetIndices();
        if (indices.Count == 0) return;

        using (_session.BeginTransaction())
            foreach (var index in indices) _session.Rotate(index, delta);
        foreach (var index in indices) Pages[index].RotationAngle = (int)_session.Pages[index].Rotation;
        PreviewRotationAngle = SelectedPage.RotationAngle;
        RefitIfSticky(); // fit width/height now measure the page's other side (issue 75)
        RaiseCanExecute(); // undo stack changed; no Pages/selection event to piggyback on
    }

    /// <summary>Deletes every selected page (one undo step).</summary>
    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private void DeleteSelected()
    {
        if (_session is null || SelectedPage is null) return;
        var indices = TargetIndices();
        if (indices.Count == 0) return;

        _session.RemoveAt(indices);
        foreach (var index in indices.Reverse()) Pages.RemoveAt(index);
        Renumber();
        SelectedPage = Pages.Count == 0 ? null : Pages[Math.Min(indices[0], Pages.Count - 1)];
    }

    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private void MoveUp() => MoveSelected(-1);

    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private void MoveDown() => MoveSelected(+1);

    /// <summary>Moves every selected page one place (one undo step); the selection follows.</summary>
    private void MoveSelected(int offset)
    {
        if (_session is null || SelectedPage is null) return;
        var indices = TargetIndices();
        if (indices.Count == 0) return;

        var (order, moved) = _session.ShiftPages(indices, offset);
        ApplyPageOrder(order, moved);
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task UndoAsync()
    {
        if (_session is null) return;
        // Capture source identities first: a content undo (annotation/text edit) reverts a source's
        // bytes without touching the page list, so the cached renders for it must be dropped.
        var before = SnapshotSourceRefs();
        if (!_session.Undo()) return;
        InvalidateChangedSourceCaches(before);
        SyncPagesFromSession();
        await RenderThumbnailsAsync();
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private async Task RedoAsync()
    {
        if (_session is null) return;
        var before = SnapshotSourceRefs();
        if (!_session.Redo()) return;
        InvalidateChangedSourceCaches(before);
        SyncPagesFromSession();
        await RenderThumbnailsAsync();
    }

    /// <summary>Saves the selected pages, in document order, as a new PDF.</summary>
    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private async Task ExtractSelectedAsync()
    {
        if (!HasDocument || SelectedPage is null) return;
        var indices = TargetIndices();
        if (indices.Count == 0) return;

        var path = await _dialogs.SavePdfAsync(indices.Count == 1 ? $"pagina-{indices[0] + 1}.pdf" : $"pagine-{indices[0] + 1}-{indices[^1] + 1}.pdf");
        if (path is null) return;

        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc["Status.Extracting"], async ct =>
        {
            var built = new LeftOutContentReport(); // deleted pages: told about only for the pages extracted
            var current = await _pageService.BuildFromSessionAsync(_session!, ct, built);
            var leftOut = new LeftOutContentReport();
            var extracted = await _pageService.ExtractPagesAsync(current, indices, ct, leftOut);
            var outcome = await WriteOutputAsync(path, zone, password, OutputKind.Pdf, extracted, ct);
            StatusMessage = LeftOutNotice(OutputProtections.Notice(_loc, _loc.Format("Status.PageExtracted", Path.GetFileName(path)), outcome),
                leftOut.MayHoldLeftOutContent || built.OutputPagesKeptWhole.Any(indices.Contains));
        });
    }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task SplitToSinglePagesAsync()
    {
        if (!HasDocument) return;

        var folder = await _dialogs.PickFolderAsync();
        if (folder is null) return;

        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc["Status.Splitting"], async ct =>
        {
            var leftOut = new LeftOutContentReport();
            var current = await _pageService.BuildFromSessionAsync(_session!, ct, leftOut);
            var chunks = await _pageService.SplitEveryAsync(current, 1, ct, leftOut);
            var outcome = OutputProtection.AsBefore;
            for (var i = 0; i < chunks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = Path.Combine(folder, $"pagina-{i + 1:D3}.pdf");
                var bytes = chunks[i];
                outcome = await WriteOutputAsync(file, zone, password, OutputKind.Pdf, bytes, ct);
            }
            StatusMessage = LeftOutNotice(OutputProtections.Notice(_loc, _loc.Format("Status.Split", chunks.Count, folder), outcome), leftOut);
        });
    }

    /// <summary><paramref name="status"/>, and when a kept page was copied with content of the pages left out that could
    /// not be checked (<paramref name="report"/>), that the file may still hold parts of those pages.</summary>
    private string LeftOutNotice(string status, LeftOutContentReport report) => LeftOutNotice(status, report.MayHoldLeftOutContent);

    private string LeftOutNotice(string status, bool mayHoldLeftOutContent) =>
        mayHoldLeftOutContent ? _loc.Format("Output.LeftOutContentMayRemain", status) : status;

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task MakeSearchableAsync()
    {
        if (!HasDocument) return;

        var path = await _dialogs.SavePdfAsync("documento-ocr.pdf");
        if (path is null) return;
        if (await ConfirmOverwriteSignedAsync(path) is not { } lossAccepted) return;

        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc["Status.Ocr"], async ct =>
        {
            var leftOut = new LeftOutContentReport(); // deleted pages
            var current = await _pageService.BuildFromSessionAsync(_session!, ct, leftOut);

            // Detect first so we can give a clear message instead of silently producing an identical file.
            var scanned = await _ocr.DetectScannedPagesAsync(current, ct);
            if (scanned.Count == 0)
            {
                StatusMessage = _loc["Status.OcrNoScanned"];
                return;
            }

            try
            {
                var searchable = await _ocr.MakeSearchableAsync(current, CurrentOcrOptions(), ct);
                var outcome = await WriteOutputAsync(path, zone, password, OutputKind.Pdf, searchable, ct);
                NoteSignatureLoss(lossAccepted);
                StatusMessage = LeftOutNotice(OutputProtections.Notice(_loc, _loc.Format("Status.OcrSaved", scanned.Count, Path.GetFileName(path)), outcome), leftOut);
            }
            catch (OcrUnavailableException ex)
            {
                // Missing native engine / language data is a configuration issue, not a crash — explain it.
                StatusMessage = _loc.Format("Status.OcrUnavailable", ex.Message);
            }
        });
    }

    /// <summary>
    /// Fallback print command used where the in-app print dialog isn't available (non-Windows): hands
    /// the document to the OS print path. On Windows the view shows the rich dialog and calls
    /// <see cref="RunPrintJobAsync"/> instead.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task PrintAsync()
    {
        if (!HasDocument) return;

        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc["Status.Printing"], async ct =>
        {
            var leftOut = new LeftOutContentReport(); // deleted pages: the temporary file holds what a save would
            var current = await _pageService.BuildFromSessionAsync(_session!, ct, leftOut);
            // A temporary copy for the system's print handler, written unencrypted: a viewer would ask for the password
            // again, and the lp fallback can't print an encrypted file at all.
            var launched = await _print.PrintViaShellAsync(current, ct);
            StatusMessage = launched
                ? LeftOutNotice(OutputProtections.Notice(_loc, _loc["Status.PrintSent"], OutputProtections.Of(password, OutputKind.PdfUnencrypted)), leftOut)
                : _loc["Status.PrintFailed"];
        });
    }

    /// <summary>
    /// Builds the current document (all edits applied) for the print dialog/preview. Runs under the busy
    /// overlay so page-editing commands can't mutate the session on the UI thread while the background
    /// build enumerates it. Returns null if nothing is loaded or another operation is in flight.
    /// </summary>
    public async Task<byte[]?> BuildCurrentDocumentAsync()
    {
        if (!HasDocument || IsBusy) return null;

        byte[]? built = null;
        await RunBusyAsync(_loc["Status.Printing"], async ct =>
        {
            built = await _pageService.BuildFromSessionAsync(_session!, ct);
        });
        return built;
    }

    /// <summary>Zero-based index of the page shown in the preview (used to seed the print dialog).</summary>
    public int CurrentPageIndex => SelectedPage is null ? 0 : Math.Max(0, Pages.IndexOf(SelectedPage));

    /// <summary>Runs a print job (resolved by the print dialog) through the busy overlay and reports the result.</summary>
    public async Task RunPrintJobAsync(byte[] pdf, PrintJob job)
    {
        await RunBusyAsync(_loc["Status.Printing"], async ct =>
        {
            var ok = await _print.PrintAsync(pdf, job, ct);
            StatusMessage = _loc[ok ? "Status.PrintSent" : "Status.PrintFailed"];
        });
    }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task CompressAsync()
    {
        if (!HasDocument) return;

        var path = await _dialogs.SavePdfAsync("documento-compresso.pdf");
        if (path is null) return;
        if (await ConfirmOverwriteSignedAsync(path) is not { } lossAccepted) return;

        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc["Status.Compressing"], async ct =>
        {
            var leftOut = new LeftOutContentReport(); // deleted pages
            var current = await _pageService.BuildFromSessionAsync(_session!, ct, leftOut);
            var compressed = await _optimizer.OptimizeAsync(current, options: null, ct);

            // Never hand back a file that isn't actually smaller: if there was nothing left to squeeze,
            // save the original bytes and say so plainly instead of writing an identical-or-larger copy.
            var gained = compressed.Length < current.Length;
            var output = gained ? compressed : current;
            var outcome = await WriteOutputAsync(path, zone, password, OutputKind.Pdf, output, ct);
            NoteSignatureLoss(lossAccepted);

            if (gained)
            {
                var percent = (int)Math.Round(100.0 * compressed.Length / current.Length);
                StatusMessage = LeftOutNotice(OutputProtections.Notice(_loc, _loc.Format("Status.Compressed",
                    Path.GetFileName(path), FormatSize(current.Length), FormatSize(compressed.Length), percent), outcome), leftOut);
            }
            else
            {
                StatusMessage = LeftOutNotice(OutputProtections.Notice(_loc, _loc.Format("Status.CompressedNoGain",
                    Path.GetFileName(path), FormatSize(current.Length)), outcome), leftOut);
            }
        });
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / (1024.0 * 1024.0):0.#} MB"
            : $"{bytes / 1024.0:0.#} KB";

    /// <summary>Languages offered in the backstage language submenu.</summary>
    public IReadOnlyList<LanguageOption> Languages => _loc.AvailableLanguages;

    /// <summary>Active language code; used to check-mark the current entry in the menu.</summary>
    public string CurrentLanguage => _loc.Language;

    [RelayCommand]
    private void SetLanguage(string code)
    {
        _loc.SetLanguage(code);
        _settings.Settings.Language = code;
        _settings.Save();
        OnPropertyChanged(nameof(CurrentLanguage));
    }

    /// <summary>Themes offered in the backstage theme submenu.</summary>
    public IReadOnlyList<ThemeOption> Themes => ThemeManager.AvailableThemes;

    /// <summary>Active theme code; used to check-mark the current entry in the menu.</summary>
    public string CurrentTheme => _settings.Settings.Theme;

    [RelayCommand]
    private void SetTheme(string code)
    {
        ThemeManager.Apply(code);
        _settings.Settings.Theme = ThemeManager.Normalize(code);
        _settings.Save();
        OnPropertyChanged(nameof(CurrentTheme));
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private static void Exit()
    {
        _ = Views.MainWindow.ExitAsync(); // every window, through its unsaved-changes prompt
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private async Task AddExistingPathAsync(string path)
    {
        if (_session is null) return;

        await RunBusyAsync(_loc.Format("Status.Adding", Path.GetFileName(path)), async ct =>
        {
            var loaded = await ReadAndDecryptAsync(path, ct);
            if (loaded is null) { StatusMessage = _loc["Status.OpenCancelledEncrypted"]; return; }
            var (bytes, wasEncrypted, _, zone, _, _, _, password) = loaded.Value;

            var count = await _pageService.GetPageCountAsync(bytes, ct);
            var sourceId = _session.AddSource(bytes, count);
            _sourceZones[sourceId] = zone;
            _sourcePasswords[sourceId] = password;
            if (wasEncrypted) SetOpenedFromEncrypted(true); // a merged encrypted source enables "remove password"
            await LoadPageSizesAsync(ct);
            SyncPagesFromSession();
            await RenderThumbnailsAsync(ct);
        });
    }

    /// <summary>
    /// Reads a PDF and, if it is encrypted, prompts (via the view) for a password and decrypts it so any
    /// library can read it. Returns the readable bytes plus whether the file was encrypted and the file's stamp as read,
    /// or null if the user cancelled the password prompt. With them, the file's Mark of the Web (null: none), read in the
    /// same trip off the UI thread, and its encryption and permission state as on disk (read with the password while it
    /// is at hand). A file with permissions only (an empty open
    /// password) is not prompted for and is kept as it is (see <see cref="PdfSecurityInfo"/>), unless PDFsharp would read
    /// it still encrypted (its /Encrypt written as another producer writes it): then the bytes are PDFium's decrypted copy,
    /// without the file's restrictions (<c>RestrictionsRemoved</c>), so edits and saves keep its pages. Last, the bytes
    /// as read (the same array when nothing was decrypted): what the file's signatures cover. And the open password as
    /// typed, with the permissions the file states (null when it needed none): for the PDFs written from its content
    /// (<see cref="_sourcePasswords"/>); a caller that writes none drops it.
    /// </summary>
    private async Task<(byte[] Bytes, bool WasEncrypted, FileStamp Stamp, int? Zone, PdfSecurityInfo Security, bool RestrictionsRemoved, byte[] FileBytes, SourcePassword? Password)?> ReadAndDecryptAsync(string path, CancellationToken ct)
    {
        var (bytes, stamp, zone) = await Task.Run(() =>
        {
            var (b, s) = FileStamp.Read(path);
            return (b, s, ReadZone(path));
        }, ct);

        // A full parse: never on the UI thread. RequiresOpenPassword is what IsEncrypted answered here before.
        var fileBytes = bytes;
        var security = await _security.ReadSecurityInfoAsync(bytes, null, ct);
        var wasEncrypted = security.RequiresOpenPassword;
        SourcePassword? sourcePassword = null;
        if (wasEncrypted)
        {
            // A tab of the last session is never reopened with a password, stored (none is) or asked for at startup.
            var password = RequestPasswordAsync is null || _noPasswordPrompt ? null : await RequestPasswordAsync();
            if (password is null) return null;
            var encrypted = bytes;
            bytes = await _security.DecryptAsync(encrypted, password, ct);
            security = await _security.ReadSecurityInfoAsync(encrypted, password, ct);
            // Accepted (a wrong one threw above). Permissions not readable: all granted, as Protect writes by default.
            if (password.Length > 0) sourcePassword = new SourcePassword(password, security.Permissions);
        }
        var restrictionsRemoved = false;
        if (!wasEncrypted && await _security.DecryptPermissionsOnlyAsync(bytes, ct) is { } readable)
            (bytes, restrictionsRemoved) = (readable, true);
        return (bytes, wasEncrypted, stamp, zone, security, restrictionsRemoved, fileBytes, sourcePassword);
    }

    private void SyncPagesFromSession()
    {
        var previousIndex = SelectedPage is null ? (int?)null : Pages.IndexOf(SelectedPage);

        if (_session is null)
        {
            _pages.ReplaceAll([]);
            return;
        }

        var items = new List<PageItemViewModel>(_session.Pages.Count);
        for (var i = 0; i < _session.Pages.Count; i++)
        {
            var pageRef = _session.Pages[i];
            var item = new PageItemViewModel(pageRef.SourceDocumentId, pageRef.SourcePageIndex)
            {
                PageNumber = i + 1,
                Label = _session.PageLabel(i),
                RotationAngle = (int)pageRef.Rotation,
                ThumbScale = ThumbnailSize,
            };
            if (_thumbCache.TryGetValue((pageRef.SourceDocumentId, pageRef.SourcePageIndex), out var thumb))
            {
                item.ThumbDpi = _thumbCacheDpi;
                item.Thumbnail = thumb;
            }
            PreparePage(item);
            items.Add(item);
        }
        _pages.ReplaceAll(items); // one notification, not one per page
        UpdateCropOverlays();

        if (Pages.Count == 0)
            SelectedPage = null; // undo emptied the document — clear the dangling selection + preview
        else if (previousIndex is int index)
            SelectedPage = Pages[Math.Clamp(index, 0, Pages.Count - 1)];
    }

    /// <summary>Reads the page sizes of sources not seen yet or edited since (cheap: no rendering). True when any changed.</summary>
    private async Task<bool> LoadPageSizesAsync(CancellationToken ct = default)
    {
        if (_session is not { } session) return false;
        var changed = false;
        foreach (var id in session.Pages.Select(p => p.SourceDocumentId).Distinct().ToList())
        {
            var bytes = session.GetSource(id);
            if (_pageSizes.TryGetValue(id, out var known) && ReferenceEquals(known.Bytes, bytes)) continue;
            try
            {
                var sizes = await _renderer.GetPageSizesAsync(bytes, ct);
                if (!ReferenceEquals(_session, session)) return false;
                changed |= known.Sizes is null || !known.Sizes.SequenceEqual(sizes);
                _pageSizes[id] = (bytes, sizes);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { } // sizes fall back to the thumbnail/A4
        }
        return changed;
    }

    /// <summary>
    /// Starts (re)filling missing thumbnails in the background and returns at once: the document is usable while
    /// they arrive (opening no longer waits for every page's thumbnail), and full-size renders go first.
    /// </summary>
    private Task RenderThumbnailsAsync(CancellationToken ct = default)
    {
        _thumbCts?.Cancel();
        var cts = _thumbCts = new CancellationTokenSource();
        _ = RenderThumbnailsCoreAsync(cts.Token);
        return Task.CompletedTask;
    }

    private async Task RenderThumbnailsCoreAsync(CancellationToken ct)
    {
        using var foreground = Hisui.Pdf.Core.Services.ForegroundWork.Shared.Enter(); // start-screen thumbnails wait for these
        try
        {
            await Task.Yield(); // let the caller finish (e.g. select the first page) before the first render
            if (await LoadPageSizesAsync(ct)) // an edit changed a page's size: re-lay the stack out
                foreach (var item in Pages) PreparePage(item);
            var dpi = ThumbnailDpi; // a change of size cancels this pass and starts another
            foreach (var item in Pages.ToList())
            {
                if (_closed || ct.IsCancellationRequested || _session is not { } session) return;
                if (item.Thumbnail is not null && item.ThumbDpi == dpi) continue; // none, or one made for a smaller box

                var key = (item.SourceDocumentId, item.SourcePageIndex);
                if (!_thumbCache.TryGetValue(key, out var thumb))
                {
                    while (_previewRendersPending > 0) await Task.Delay(15, ct); // a page on screen is rendering
                    var source = session.GetSource(item.SourceDocumentId);
                    var page = await _renderer.RenderPageAsync(source, item.SourcePageIndex, dpi, ct);
                    // Stale when the document was edited or replaced meanwhile: a newer pass renders it again.
                    if (ct.IsCancellationRequested || !ReferenceEquals(_session, session) ||
                        !ReferenceEquals(session.GetSource(item.SourceDocumentId), source)) return;
                    thumb = BitmapConversions.ToFrozenBitmap(page);
                    _thumbCache[key] = thumb;
                }

                item.ThumbDpi = dpi;
                item.Thumbnail = thumb;
                if (!_pageSizes.ContainsKey(item.SourceDocumentId)) PreparePage(item); // no size read: use the thumbnail's
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusMessage = _loc.Format("Status.RenderError", ex.Message); }
    }

    /// <summary>Gives a page its continuous-view size: the cached render's, else the page size read on open
    /// (same pixel rounding as the renderer), else estimated from the thumbnail.</summary>
    private void PreparePage(PageItemViewModel item)
    {
        item.SetZoom(ZoomLevel);
        if (_previewCache.TryGetValue((item.SourceDocumentId, item.SourcePageIndex), out var preview))
        {
            item.Preview = preview;
            item.SetBaseSize(preview.Size);
            return;
        }
        var dpi = _settings.Settings.PreviewDpi;
        // A size read before an edit is still the best guess until the background pass re-reads it.
        if (_pageSizes.TryGetValue(item.SourceDocumentId, out var known) && (uint)item.SourcePageIndex < (uint)known.Sizes.Count)
        {
            var size = known.Sizes[item.SourcePageIndex];
            item.SetBaseSize(new Avalonia.Size(ToPixels(size.Width, dpi), ToPixels(size.Height, dpi)));
            return;
        }
        var scale = (double)dpi / item.ThumbDpi;
        item.SetBaseSize(item.Thumbnail is { } t
            ? new Avalonia.Size(t.Size.Width * scale, t.Size.Height * scale)
            : new Avalonia.Size(8.27 * dpi, 11.69 * dpi)); // A4
    }

    // Matches the renderer's rounding (whole points, then truncating), so the slot is exactly the render's size.
    private static double ToPixels(double points, int dpi) => Math.Max(1, (int)(Math.Round(points) * dpi / 72.0));

    /// <summary>Renders <paramref name="item"/>'s full-size preview for continuous view (shared cache with the single-page preview).</summary>
    public async void EnsurePagePreview(PageItemViewModel item)
    {
        if (_session is null) return;
        var key = (item.SourceDocumentId, item.SourcePageIndex);
        // Called for every nearby page on each scroll/resize tick: load the page's overlays once per source version.
        var source = _session.GetSource(item.SourceDocumentId);
        if (!ReferenceEquals(item.OverlaySource, source))
        {
            item.OverlaySource = source;
            _ = LoadFieldsAsync(item);
        }
        if (_previewCache.TryGetValue(key, out var cached))
        {
            if (!ReferenceEquals(item.Preview, cached)) { item.Preview = cached; item.SetBaseSize(cached.Size); }
            return;
        }
        try
        {
            if (await GetPreviewAsync(item, onlyIfNear: true) is not { } preview) return;
            item.Preview = preview;
            item.SetBaseSize(preview.Size);
        }
        catch (Exception ex)
        {
            StatusMessage = _loc.Format("Status.RenderError", ex.Message);
        }
    }

    /// <summary>
    /// The cached full-size render of <paramref name="item"/>'s page, rendered once however many callers ask meanwhile
    /// (the continuous stack and the single-page preview used to render the selected page twice). Renders run one at a
    /// time, and a render whose page is no longer wanted when its turn comes (not selected, and not near the viewport in
    /// continuous view) is skipped (null), so neither a fast scroll nor fast paging leaves a queue of pages nobody looks
    /// at ahead of the one on screen. <paramref name="ct"/> (a newer selection) also takes a render out of the queue at
    /// once, or before PDFium starts on it; a cancellable render is not shared with the continuous stack.
    /// </summary>
    private Task<IImage?> GetPreviewAsync(PageItemViewModel item, bool onlyIfNear, CancellationToken ct = default)
    {
        var key = (item.SourceDocumentId, item.SourcePageIndex);
        if (_previewCache.TryGetValue(key, out var cached)) return Task.FromResult<IImage?>(cached);
        // A pending render that may be skipped is not reused by a caller that needs the page regardless.
        if (onlyIfNear && _renderingPreviews.TryGetValue(key, out var pending)) return pending;
        var task = RenderPreviewAsync(item, key, ct);
        if (!task.IsCompleted && !ct.CanBeCanceled) _renderingPreviews[key] = task;
        return task;
    }

    private async Task<IImage?> RenderPreviewAsync(PageItemViewModel item, (int Source, int Page) key, CancellationToken ct)
    {
        using var foreground = Hisui.Pdf.Core.Services.ForegroundWork.Shared.Enter(); // start-screen thumbnails wait for it
        _previewRendersPending++;
        try
        {
            try { await _previewGate.WaitAsync(ct); }
            catch (OperationCanceledException) { return null; } // superseded while queued
            try
            {
                if (_previewCache.TryGetValue(key, out var done)) return done; // rendered by an earlier turn
                if (_closed || _session is not { } session) return null;
                if (!ReferenceEquals(item, SelectedPage) && !(UsesPageStack && _nearPages.Contains(item))) return null;
                RenderedPage page;
                byte[] source;
                do // edited while rendering: that render is out of date, so render the new bytes instead of caching it
                {
                    source = session.GetSource(key.Source);
                    page = await _renderer.RenderPageAsync(source, key.Page, _settings.Settings.PreviewDpi, ct);
                    if (!ReferenceEquals(_session, session)) return null;
                } while (!ReferenceEquals(session.GetSource(key.Source), source));
                // Kept even when superseded meanwhile: the work is done, and the cache is bounded.
                var preview = BitmapConversions.ToFrozenBitmap(page);
                _previewCache[key] = preview;
                TrimSinglePagePreviews();
                return preview;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; } // before PDFium started
            finally { _previewGate.Release(); }
        }
        finally
        {
            _previewRendersPending--;
            if (!ct.CanBeCanceled) _renderingPreviews.Remove(key); // a cancellable render was never registered
        }
    }

    /// <summary>Full-size previews kept in single-page view, most recently shown first (about 9 MB each for an A4 page
    /// at 150 DPI): paging through a long document used to keep every page it showed until the tab closed.</summary>
    private const int MaxSinglePagePreviews = 12;

    /// <summary>In single-page view, drops the least recently used previews beyond <see cref="MaxSinglePagePreviews"/>,
    /// never the selected page's or the one on screen. Continuous view trims around its viewport instead.</summary>
    private void TrimSinglePagePreviews()
    {
        if (UsesPageStack || _previewCache.Count <= MaxSinglePagePreviews) return;
        var selected = SelectedPage is { } s ? (s.SourceDocumentId, s.SourcePageIndex) : ((int, int)?)null;
        var dropped = _previewCache.TrimTo(MaxSinglePagePreviews, (key, image) => key == selected || ReferenceEquals(image, PreviewImage));
        if (dropped.Count == 0) return;
        var keys = dropped.Select(d => d.Key).ToHashSet();
        foreach (var page in Pages) // left over from continuous view
            if (page.Preview is not null && keys.Contains((page.SourceDocumentId, page.SourcePageIndex))) page.Preview = null;
    }

    /// <summary>Full-size previews kept in memory in continuous view (about 9 MB each for an A4 page at 150 DPI).</summary>
    private const int MaxContinuousPreviews = 24;

    /// <summary>
    /// Records the pages near the viewport (renders queued for other pages are skipped) and drops the full-size previews
    /// of pages away from it once more than <see cref="MaxContinuousPreviews"/> are held, so scrolling through a long
    /// document (or two, in split view) doesn't keep every page rendered. The pages keep their size, and a dropped
    /// preview is rendered again when its page comes back near the viewport.
    /// </summary>
    public void TrimPagePreviews(IReadOnlyCollection<PageItemViewModel> keep)
    {
        _nearPages = keep.ToHashSet();
        if (_previewCache.Count <= MaxContinuousPreviews) return;
        var kept = new HashSet<(int, int)>(keep.Select(p => (p.SourceDocumentId, p.SourcePageIndex)));
        if (SelectedPage is { } selected) kept.Add((selected.SourceDocumentId, selected.SourcePageIndex));
        foreach (var page in Pages)
        {
            if (page.Preview is null || kept.Contains((page.SourceDocumentId, page.SourcePageIndex))) continue;
            page.Preview = null;
            _previewCache.Remove((page.SourceDocumentId, page.SourcePageIndex));
        }
        // Previews of pages no longer in the list (deleted, reordered away) are only reachable from the cache.
        foreach (var key in _previewCache.Keys.Where(k => !kept.Contains(k)).ToList())
            if (!ReferenceEquals(_previewCache[key], PreviewImage)) _previewCache.Remove(key);
    }

    /// <summary>
    /// Shows <paramref name="item"/> in the preview. Latest wins: each call cancels the render the previous one is still
    /// waiting for, so paging faster than pages render costs at most the render in progress plus the newest page. Until
    /// the render arrives a different page shows its thumbnail, scaled to the page's size.
    /// </summary>
    private async Task UpdatePreviewAsync(PageItemViewModel? item)
    {
        _selectionCts?.Cancel();
        _selectionCts = null;
        if (item is null || _session is null)
        {
            _shownKey = null;
            ShowPreview(null, placeholderSize: null);
            return;
        }

        PreviewRotationAngle = item.RotationAngle;
        var key = (item.SourceDocumentId, item.SourcePageIndex);

        IImage? preview;
        if (_previewCache.TryGetValue(key, out var cached))
        {
            if (!ReferenceEquals(item, SelectedPage)) return;
            preview = cached;
        }
        else
        {
            // The same page re-rendered after an edit keeps showing its previous render instead (no flash).
            if (_shownKey != key)
            {
                _shownKey = key;
                ShowPreview(item.Thumbnail, item.BaseSize);
            }
            // Continuous and two-page views share their renders with the page items, which skip pages gone from view.
            var cts = UsesPageStack ? null : _selectionCts = new CancellationTokenSource();
            try { preview = await GetPreviewAsync(item, onlyIfNear: false, cts?.Token ?? CancellationToken.None); }
            catch (Exception ex)
            {
                StatusMessage = _loc.Format("Status.RenderError", ex.Message);
                return;
            }
            if (preview is null || !ReferenceEquals(item, SelectedPage)) return; // superseded while rendering
        }

        _shownKey = key;
        ShowPreview(preview, placeholderSize: null);
        await LoadFieldsAsync(item);
    }

    /// <summary>A stand-in image (a thumbnail, or none) and the size the page is laid out at meanwhile: its full
    /// render's, so the view doesn't jump when the render replaces it.</summary>
    private (IImage? Image, Avalonia.Size Size)? _placeholder;
    private bool _refitOnShow;

    private void ShowPreview(IImage? image, Avalonia.Size? placeholderSize)
    {
        _placeholder = placeholderSize is { } size ? (image, size) : null;
        if (ReferenceEquals(PreviewImage, image))
        {
            OnPropertyChanged(nameof(PreviewDisplayWidth));
            OnPropertyChanged(nameof(PreviewDisplayHeight));
        }
        else
        {
            PreviewImage = image;
        }
        // Single-page view: a page of another size or orientation keeps fit width/height/page. Continuous view selects
        // pages as it scrolls, where re-zooming the whole stack would jump; it fits only the first page shown.
        if (!ShowContinuousPages || _refitOnShow)
        {
            if (NativeW > 0) _refitOnShow = false;
            RefitIfSticky();
        }
    }

    private void Renumber()
    {
        for (var i = 0; i < Pages.Count; i++)
        {
            Pages[i].PageNumber = i + 1;
            Pages[i].Label = _session is { } session && i < session.Pages.Count ? session.PageLabel(i) : (i + 1).ToString();
        }
        RaisePageNavigationChanged(); // the page box shows the selected page's label
    }

    private Task<bool> RunBusyAsync(string status, Func<Task> action) =>
        RunBusyAsync(status, _ => action());

    /// <summary>The status text for an edit that failed: a source refused as irregular (an edit opens it as
    /// PDFium reads it, or not at all; in the words of an edit, not of a cut) as in
    /// <see cref="RunBusyAsync(string, Func{CancellationToken, Task}, bool)"/> with <c>edit</c>.</summary>
    private string EditErrorText(Exception ex) => ex is IrregularPageTreeException
        ? _loc["Status.IrregularPageTreeEdit"]
        : _loc.Format("Status.Error", ex.Message);

    /// <summary>Whether an edit of source <paramref name="sourceId"/> made from <paramref name="read"/> may
    /// replace it: the document and that source are still the ones read. An edit that runs beside another (field, comment
    /// and outline edits take <see cref="_fieldGate"/>, the busy ones <see cref="IsBusy"/>) and replaced a source changed
    /// meanwhile would drop that change, a redaction too. Checked right before the replacement, with no await between.</summary>
    private bool IsCurrentSource(PdfDocumentSession session, int sourceId, byte[] read) =>
        ReferenceEquals(_session, session) && ReferenceEquals(session.GetSource(sourceId), read);

    /// <param name="edit">An edit of the sources: a refusal of an irregular page tree is told in an edit's words.</param>
    /// <returns>Whether <paramref name="action"/> ran to its end: false when it did not start, was cancelled or failed
    /// (the status bar then says why). A caller must not overwrite that status with a success or "nothing
    /// found".</returns>
    private async Task<bool> RunBusyAsync(string status, Func<CancellationToken, Task> action, bool edit = false)
    {
        // Guard against re-entrancy: a second operation starting mid-await would clobber the shared
        // _cts (making Cancel target the wrong op) and reset IsBusy while the first is still running.
        if (IsBusy) return false;
        // Field text still being typed is part of this operation's input. Not written (refused, failed,
        // overtaken): the operation does not start (no save, extract, split, redaction told done over it), and the status
        // bar keeps saying why.
        if (!await FlushFieldEditAsync()) return false;
        // The flush waits for field writes with IsBusy still false, so another
        // busy command may have started meanwhile: checked again, with no await between this check and IsBusy = true.
        if (IsBusy) return false;

        using var cts = new CancellationTokenSource();
        _cts = cts;
        CanCancel = true;
        try
        {
            IsBusy = true;
            StatusMessage = status;
            await action(cts.Token);
            if (StatusMessage == status) StatusMessage = _loc["Status.Ready"];
            return true;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = _loc["Status.Canceled"];
        }
        catch (AttachmentException ex)
        {
            StatusMessage = AttachmentErrorText(ex);
        }
        catch (IrregularPageTreeException)
        {
            // Refused: the pages cut, or the pages edited, may not be the pages shown.
            StatusMessage = _loc[edit ? "Status.IrregularPageTreeEdit" : "Status.IrregularPageTree"];
        }
        catch (Exception ex)
        {
            StatusMessage = _loc.Format("Status.Error", ex.Message);
        }
        finally
        {
            IsBusy = false;
            CanCancel = false;
            _cts = null;
        }
        return false;
    }
}
