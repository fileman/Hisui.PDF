using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>
/// "Edit objects" mode (Home panel, Edit section): the selected page's images, forms, paths and text runs are outlined
/// (<see cref="Views.ObjectEditLayer"/>); the user selects one and moves or resizes it (images and forms), deletes it or
/// replaces an image. Each edit is one <see cref="IPdfObjectEditService"/> call on the page's source bytes (the session's
/// decrypted copy), applied as one undo step like the other content edits; a refusal leaves the document as it was and
/// says why. Signatures are handled as for every other edit: the save asks before writing over them, and a protected
/// document's output keeps its password (both at save time, unchanged by this mode).
/// </summary>
public partial class MainViewModel
{
    /// <summary>Most outlines drawn on a page: past it the editable objects are drawn first and the rest only counted.</summary>
    public const int MaxDrawnObjectOutlines = 2_000;

    /// <summary>Largest replacement image file read (the service also refuses more than
    /// <see cref="IPdfObjectEditService.MaxReplacementPixels"/> pixels).</summary>
    private const long MaxReplacementFileBytes = 256L * 1024 * 1024;

    private readonly IPdfObjectEditService _objectEdit;

    /// <summary>The mode is on. Exclusive with the annotation tools, the other ribbon tabs and presentation; a tool needs the
    /// single-page overlay, so this takes over from the continuous and two-page views as they do.</summary>
    [ObservableProperty] private bool _isObjectEditMode;

    /// <summary>The listing shown, of <see cref="ObjectListingPage"/> as its source bytes were when listed (null while none).</summary>
    public PdfPageObjects? ObjectListing { get; private set; }

    public PageItemViewModel? ObjectListingPage { get; private set; }

    private byte[]? _objectListingBytes;

    /// <summary>The page and bytes the listing running (or shown) is of, so a repeated trigger does not start it again.</summary>
    private (PageItemViewModel Page, byte[] Bytes)? _objectListTarget;

    private CancellationTokenSource? _objectListCts;

    /// <summary>A listing is being read (off the UI thread).</summary>
    [ObservableProperty] private bool _isListingObjects;

    [ObservableProperty] private PdfPageObject? _selectedObject;

    /// <summary>What to select once the bytes an edit of this mode produced are listed: the edited object as the service
    /// listed it in those bytes (index and new fingerprint), or nothing (Fingerprint null: a deletion). Final for a listing
    /// of exactly those bytes; consumed by any listing that completes.</summary>
    private (int Source, int Page, byte[] Bytes, int? Index, PdfObjectFingerprint? Fingerprint)? _reselectAfterEdit;

    /// <summary>The selected object, kept only while its fingerprint is the only one of its kind in the listing it was
    /// selected in. Survives the listing being cleared (undo and redo rebuild the page list, so it is by source page, not by
    /// <see cref="PageItemViewModel"/>); replaced or dropped when a listing completes. Dropped when the user deselects, the
    /// mode goes off, another document or another page is listed, or the source page's bytes change a second time before a
    /// listing completes.</summary>
    private SelectionMemo? _selectionMemo;

    /// <summary><see cref="Session"/>: the document it is of (source ids restart in a new session). <see cref="Next"/>: the
    /// one other version of the page's bytes the memo may be restored in (an undo or redo is one change: two changes could
    /// swap an object for a look-alike).</summary>
    private sealed record SelectionMemo(PdfDocumentSession Session, int Source, int Page, byte[] Bytes, int Index, PdfObjectFingerprint Fingerprint)
    {
        public byte[]? Next { get; set; }
    }

    /// <summary>The bytes of the last edit this mode applied, its source and its status text: when the source's bytes are no
    /// longer those (an undo or redo), the text is dropped from the status bar.</summary>
    private byte[]? _ownEditBytes;

    private int _ownEditSource;

    private string? _ownEditStatus;

    /// <summary>Clipped or soft-masked objects the user already chose to move anyway, this page visit: by index and the
    /// fingerprint the object had when confirmed (indices shift after a deletion; a moved object's fingerprint changes,
    /// so the key of its new place is added after each successful move).</summary>
    private readonly HashSet<(int Source, int Page, int Index, PdfObjectFingerprint Fingerprint)> _mayDifferConfirmed = [];

    /// <summary>The session the "not redaction" dialog was shown for (afterwards the notice goes to the status bar only).</summary>
    private object? _retainNoticeShownFor;

    private void InitObjectEdit() => PropertyChanged += OnObjectEditContextChanged;

    private void OnObjectEditContextChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ActiveTool) when ActiveTool != AnnotationTool.None && IsObjectEditMode:
            case nameof(RibbonTab) when IsObjectEditMode && RibbonTab != RibbonTab.Home:
            case nameof(IsPresenting) when IsPresenting && IsObjectEditMode:
            case nameof(IsToolPanelOpen) when !IsToolPanelOpen && IsObjectEditMode: // its Done / Delete buttons go with the panel
                IsObjectEditMode = false;
                break;
            case nameof(SelectedPage):
                _mayDifferConfirmed.Clear();
                EnsureObjectListingFresh();
                break;
            // A content edit, undo or redo re-rendered the page or changed the history: list its new bytes.
            case nameof(PreviewImage) or nameof(HasUnsavedChanges) or nameof(IsDocumentLoaded):
                EnsureObjectListingFresh();
                break;
            case nameof(IsBusy):
                RaiseObjectEditCanExecute();
                break;
        }
    }

    partial void OnIsObjectEditModeChanged(bool value)
    {
        if (value)
        {
            if (!HasDocument || IsPresenting)
            {
                IsObjectEditMode = false;
                return;
            }
            ActiveTool = AnnotationTool.None; // one page tool at a time
            Pending = null;
            StatusMessage = _loc["ObjectEdit.Hint"];
            _ = RefreshObjectsAsync();
        }
        else
        {
            _objectListCts?.Cancel();
            _objectListCts = null;
            _objectListTarget = null;
            IsListingObjects = false;
            _mayDifferConfirmed.Clear();
            _selectionMemo = null;
            _reselectAfterEdit = null;
            (_ownEditStatus, _ownEditBytes) = (null, null);
            SetObjectListing(null, null, null);
            if (StatusMessage == _loc["ObjectEdit.Hint"]) StatusMessage = _loc["Status.Ready"];
        }
        OnViewModeChanged(); // the single-page overlay takes over from continuous / two-page view, and gives it back
        RaiseObjectEditCanExecute();
    }

    partial void OnSelectedObjectChanged(PdfPageObject? value)
    {
        if (value is not null) RememberSelection(value);
        OnPropertyChanged(nameof(SelectedObjectText));
        RaiseObjectEditCanExecute();
    }

    partial void OnIsListingObjectsChanged(bool value) => OnPropertyChanged(nameof(ObjectEditSummary));

    /// <summary>The panel texts are computed from the localizer: raised again after a language switch.</summary>
    private void RaiseObjectEditTextsChanged()
    {
        OnPropertyChanged(nameof(ObjectEditSummary));
        OnPropertyChanged(nameof(SelectedObjectText));
    }

    private void RaiseObjectEditCanExecute()
    {
        DeleteSelectedObjectCommand.NotifyCanExecuteChanged();
        ReplaceSelectedImageCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Lists the selected page again when the listing shown (or being read) is not of its current bytes.</summary>
    private void EnsureObjectListingFresh()
    {
        if (!IsObjectEditMode) return;
        DropStaleEditStatus(); // before the clear path below: undo empties the page list first
        if (_session is not { } session || SelectedPage is not { } page || !HasDocument)
        {
            _ = RefreshObjectsAsync(); // clears
            return;
        }
        if (_objectListTarget is { } target && ReferenceEquals(target.Page, page)
            && ReferenceEquals(target.Bytes, session.GetSource(page.SourceDocumentId))) return;
        _ = RefreshObjectsAsync();
    }

    /// <summary>An undo or redo changed the bytes of the source this mode last edited: the edit's status text (or the
    /// not-redaction notice that replaced it) no longer describes the page.</summary>
    private void DropStaleEditStatus()
    {
        if (_ownEditStatus is not { } text || _ownEditBytes is not { } own || _session is not { } session) return;
        byte[] current;
        try { current = session.GetSource(_ownEditSource); }
        catch (KeyNotFoundException) { current = []; } // the source is gone: stale
        if (ReferenceEquals(current, own)) return;
        if (StatusMessage == text) StatusMessage = _loc["Status.Ready"];
        (_ownEditStatus, _ownEditBytes) = (null, null);
    }

    /// <summary>
    /// Lists the selected page's objects off the UI thread, as foreground work (start-screen thumbnails wait for it). A newer
    /// call (another page, an edit, the mode turned off) cancels it; a listing that comes back stale is dropped.
    /// </summary>
    private async Task RefreshObjectsAsync()
    {
        _objectListCts?.Cancel();
        _objectListCts = null;
        if (!IsObjectEditMode || _closed || _session is not { } session || SelectedPage is not { } page || !HasDocument)
        {
            _objectListTarget = null;
            IsListingObjects = false;
            SetObjectListing(null, null, null);
            return;
        }
        var bytes = session.GetSource(page.SourceDocumentId);
        var pageIndex = page.SourcePageIndex;
        if (_selectionMemo is { } memo)
        {
            // Another document or page: its bytes may change unseen while it is shown (Next follows only this page's listings).
            if (!ReferenceEquals(memo.Session, session) || memo.Source != page.SourceDocumentId || memo.Page != pageIndex) _selectionMemo = null;
            else if (!ReferenceEquals(bytes, memo.Bytes))
            {
                if (memo.Next is null) memo.Next = bytes;
                else if (!ReferenceEquals(memo.Next, bytes)) _selectionMemo = null; // a second change since it was taken
            }
        }
        var cts = _objectListCts = new CancellationTokenSource();
        _objectListTarget = (page, bytes);
        // Outlines of another page or of the bytes before an edit would sit over the wrong content: they go at once.
        if (!ReferenceEquals(ObjectListingPage, page) || !ReferenceEquals(_objectListingBytes, bytes)) SetObjectListing(null, null, null);
        IsListingObjects = true;
        try
        {
            PdfPageObjects listing;
            using (ForegroundWork.Shared.Enter())
                listing = await _objectEdit.ListObjectsAsync(bytes, pageIndex, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_objectListCts, cts) || !IsObjectEditMode) return;
            SetObjectListing(page, bytes, listing);
            if (listing.Status != PdfObjectEditStatus.Ok)
            {
                _log.LogInformation("Listing the objects of page {Page} refused: {Status} {Detail}", pageIndex + 1, listing.Status, listing.Detail);
                StatusMessage = ObjectEditStatusText(listing.Status);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_objectListCts, cts)) StatusMessage = _loc.Format("Status.Error", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_objectListCts, cts))
            {
                _objectListCts = null;
                IsListingObjects = false;
            }
            cts.Dispose();
        }
    }

    private void SetObjectListing(PageItemViewModel? page, byte[]? bytes, PdfPageObjects? listing)
    {
        ObjectListing = listing;
        ObjectListingPage = listing is null ? null : page;
        _objectListingBytes = listing is null ? null : bytes;

        // Keep the selection only on an object that is provably the same: the one object of the listing with the
        // remembered fingerprint, never one look-alike among several (indices shift when an earlier object comes back).
        PdfPageObject? select = null;
        if (listing is { Status: PdfObjectEditStatus.Ok } && page is not null && bytes is not null)
        {
            if (_reselectAfterEdit is { } own && own.Source == page.SourceDocumentId && own.Page == page.SourcePageIndex
                && ReferenceEquals(own.Bytes, bytes))
                select = own.Fingerprint is { } edited ? UniqueMatch(listing, edited, own.Index) : null; // deleted: nothing
            else if (_selectionMemo is { } memo && ReferenceEquals(memo.Session, _session)
                     && memo.Source == page.SourceDocumentId && memo.Page == page.SourcePageIndex)
            {
                if (ReferenceEquals(bytes, memo.Bytes)) select = UniqueMatch(listing, memo.Fingerprint, memo.Index);
                else if (ReferenceEquals(bytes, memo.Next)) select = UniqueMatch(listing, memo.Fingerprint, null);
            }
        }
        if (listing is not null) _reselectAfterEdit = null;
        SelectedObject = select;
        if (listing is not null) RememberSelection(select); // consumed, and set again for what is selected now (also when equal)
        OnPropertyChanged(nameof(ObjectListing));
        OnPropertyChanged(nameof(ObjectEditSummary));
        OnPropertyChanged(nameof(SelectedObjectText));
        RaiseObjectEditCanExecute();
    }

    /// <summary>Selection from the page layer (null: none).</summary>
    public void SelectObject(PdfPageObject? obj)
    {
        if (obj is null) _selectionMemo = null; // a deliberate deselection is not restored
        SelectedObject = obj;
    }

    /// <summary>Remembers <paramref name="obj"/> of the listing shown, when it is the only object there with its
    /// fingerprint (a look-alike could take its place later); otherwise nothing is remembered.</summary>
    private void RememberSelection(PdfPageObject? obj) =>
        _selectionMemo = obj is not null && _session is { } session && ObjectListingPage is { } listed && ObjectListing is { } listing
                         && _objectListingBytes is { } bytes && UniqueMatch(listing, obj.Fingerprint, obj.Index) is not null
            ? new SelectionMemo(session, listed.SourceDocumentId, listed.SourcePageIndex, bytes, obj.Index, obj.Fingerprint)
            : null;

    /// <summary>The one object of <paramref name="listing"/> with <paramref name="fingerprint"/> (also at
    /// <paramref name="index"/>, when given); null when none, several, or the listing is truncated (an object not listed
    /// may have it too).</summary>
    private static PdfPageObject? UniqueMatch(PdfPageObjects listing, PdfObjectFingerprint fingerprint, int? index)
    {
        if (listing.Status != PdfObjectEditStatus.Ok || listing.Truncated) return null;
        PdfPageObject? match = null;
        foreach (var o in listing.Objects)
        {
            if (o.Fingerprint != fingerprint) continue;
            if (match is not null) return null; // a look-alike: neither is provably the one
            match = o;
        }
        return match is not null && (index is null || match.Index == index) ? match : null;
    }

    // ── Panel texts ───────────────────────────────────────────────────────────

    /// <summary>What the panel says about the page: reading, refused, or how many objects (and the page's notices).</summary>
    public string ObjectEditSummary
    {
        get
        {
            if (!IsObjectEditMode) return "";
            if (ObjectListing is not { } listing) return IsListingObjects ? _loc["ObjectEdit.Listing"] : "";
            if (listing.Status != PdfObjectEditStatus.Ok) return ObjectEditStatusText(listing.Status);
            var lines = new List<string>
            {
                _loc.Format("ObjectEdit.Summary", listing.Objects.Count, listing.Objects.Count(o => o.Edits != PdfObjectEdits.None)),
            };
            if (listing.Truncated) lines.Add(_loc.Format("ObjectEdit.Truncated", listing.TotalObjectCount, PdfPageObjects.MaxListedObjects));
            else if (listing.Objects.Count > MaxDrawnObjectOutlines) lines.Add(_loc.Format("ObjectEdit.Capped", MaxDrawnObjectOutlines));
            if (listing.SignatureCount > 0) lines.Add(_loc.Format("ObjectEdit.Signed", listing.SignatureCount));
            return string.Join("\n", lines);
        }
    }

    /// <summary>The selected object, described as its tooltip describes it (empty when none).</summary>
    public string SelectedObjectText => SelectedObject is { } o ? DescribeObject(o) : IsObjectEditMode && ObjectListing is not null ? _loc["ObjectEdit.NoSelection"] : "";

    /// <summary>What an object is, what can be done with it (or why nothing can), and what to watch out for.</summary>
    public string DescribeObject(PdfPageObject o)
    {
        var lines = new List<string>();
        var kind = Localized("ObjectEdit.Kind." + o.Kind, "ObjectEdit.Kind.Other") ?? o.Kind.ToString();
        if (o.Kind == PdfPageObjectKind.Image && o.PixelWidth > 0 && o.PixelHeight > 0)
            kind += " · " + _loc.Format("ObjectEdit.Pixels", o.PixelWidth, o.PixelHeight);
        else if (o.Kind == PdfPageObjectKind.Text && !string.IsNullOrWhiteSpace(o.Text))
            kind += " · “" + Shorten(o.Text.ReplaceLineEndings(" ").Trim(), 60) + "”";
        lines.Add(kind);
        if (o.Edits == PdfObjectEdits.None)
        {
            lines.Add(ObjectEditStatusText(o.NotEditableStatus ?? PdfObjectEditStatus.NotEditable));
        }
        else
        {
            var can = new List<string>();
            if (o.Edits.HasFlag(PdfObjectEdits.Transform)) can.Add(_loc["ObjectEdit.Can.Transform"]);
            if (o.Edits.HasFlag(PdfObjectEdits.ReplaceImage)) can.Add(_loc["ObjectEdit.Can.Replace"]);
            if (o.Edits.HasFlag(PdfObjectEdits.Delete)) can.Add(_loc["ObjectEdit.Can.Delete"]);
            lines.Add(string.Join(" · ", can));
        }
        if (o.IsClipped) lines.Add(_loc["ObjectEdit.Note.Clipped"]);
        if (o.HasSoftMask) lines.Add(_loc["ObjectEdit.Note.SoftMask"]);
        if (o.IsInvisibleText) lines.Add(_loc["ObjectEdit.Note.Invisible"]);
        return string.Join("\n", lines);

        static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
    }

    /// <summary>A drag on an object that does not move (text, a path, a locked object): why, in the status bar.</summary>
    public void ExplainNotMovable(PdfPageObject o) =>
        StatusMessage = o.Edits == PdfObjectEdits.None
            ? ObjectEditStatusText(o.NotEditableStatus ?? PdfObjectEditStatus.NotEditable)
            : _loc["ObjectEdit.NotMovable"];

    /// <summary>Del on an object that cannot be deleted: why, in the status bar.</summary>
    public void ExplainNotDeletable(PdfPageObject o) =>
        StatusMessage = ObjectEditStatusText(o.NotEditableStatus ?? PdfObjectEditStatus.NotEditable);

    /// <summary>The localized sentence for a refusal (of an edit or a listing) or for why an object takes no edit.</summary>
    private string ObjectEditStatusText(PdfObjectEditStatus status) => status switch
    {
        PdfObjectEditStatus.Ok => _loc["Status.Ready"],
        _ when Localized("ObjectEdit.Status." + status, null) is { } text => text,
        _ => _loc.Format("Status.Error", status.ToString()),
    };

    /// <summary>The text of <paramref name="key"/>, or of <paramref name="fallback"/> when the key has none (a value the
    /// service gained later): the localizer would show the raw key. Null when neither has a text.</summary>
    private string? Localized(string key, string? fallback)
    {
        var text = _loc[key];
        if (text != key) return text;
        return fallback is null || _loc[fallback] == fallback ? null : _loc[fallback];
    }

    // ── Edits ─────────────────────────────────────────────────────────────────

    private bool CanEditSelectedObject(PdfObjectEdits edit) =>
        IsObjectEditMode && !IsBusy && ObjectListingPage is not null && SelectedObject is { } o && o.Edits.HasFlag(edit);

    private bool CanDeleteSelectedObject() => CanEditSelectedObject(PdfObjectEdits.Delete);

    private bool CanReplaceSelectedImage() => CanEditSelectedObject(PdfObjectEdits.ReplaceImage);

    [RelayCommand(CanExecute = nameof(CanDeleteSelectedObject))]
    private async Task DeleteSelectedObjectAsync()
    {
        if (ObjectListingPage is not { } page || SelectedObject is not { } obj || !obj.Edits.HasFlag(PdfObjectEdits.Delete)) return;
        await ApplyObjectEditAsync(page, obj, (src, target, ct) => _objectEdit.DeleteAsync(src, target, ct),
            _loc["ObjectEdit.Deleting"], _loc["ObjectEdit.Deleted"], removes: true);
    }

    [RelayCommand(CanExecute = nameof(CanReplaceSelectedImage))]
    private async Task ReplaceSelectedImageAsync()
    {
        if (ObjectListingPage is not { } page || SelectedObject is not { } obj || !obj.Edits.HasFlag(PdfObjectEdits.ReplaceImage)) return;
        var path = await _dialogs.OpenFileAsync(_loc["Picker.Images"], "*.png", "*.jpg", "*.jpeg");
        if (path is null) return;
        byte[] image;
        try
        {
            if (new FileInfo(path).Length > MaxReplacementFileBytes)
            {
                StatusMessage = _loc.Format("ObjectEdit.FileTooLarge", MaxReplacementFileBytes / (1024 * 1024));
                return;
            }
            image = await File.ReadAllBytesAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = _loc.Format("Status.Error", ex.Message);
            return;
        }
        // The picker was open for a while: the object is still addressed by the fingerprint it was listed with, so an edit
        // of a page that changed meanwhile is refused (ObjectChanged) rather than applied to something else.
        await ApplyObjectEditAsync(page, obj, (src, target, ct) => _objectEdit.ReplaceImageAsync(src, target, image, ct),
            _loc["ObjectEdit.Replacing"], _loc["ObjectEdit.Replaced"], removes: true);
    }

    [RelayCommand]
    private void ExitObjectEdit() => IsObjectEditMode = false;

    /// <summary>
    /// Moves / resizes <paramref name="obj"/> so that it fills <paramref name="newBounds"/> (normalised rendered-page
    /// coordinates, as the listing's bounds). Asks first when the object is clipped or soft-masked (the clip and mask stay
    /// where they are). True when the document changed.
    /// </summary>
    public async Task<bool> TransformObjectAsync(PageItemViewModel page, PdfPageObject obj, PdfRect newBounds)
    {
        if (!IsObjectEditMode || IsBusy || !ReferenceEquals(page, ObjectListingPage) || ObjectListing is not { } listing
            || !obj.Edits.HasFlag(PdfObjectEdits.Transform)) return false;
        if (listing.MatrixForBounds(obj, newBounds) is not { } matrix)
        {
            StatusMessage = ObjectEditStatusText(PdfObjectEditStatus.InvalidMatrix);
            return false;
        }
        if ((obj.IsClipped || obj.HasSoftMask) && !await ConfirmMayDifferAsync(page, obj)) return false;
        return await ApplyObjectEditAsync(page, obj, (src, target, ct) => _objectEdit.SetMatrixAsync(src, target, matrix, ct),
            _loc["ObjectEdit.Moving"], _loc["ObjectEdit.Moved"], removes: false);
    }

    /// <summary>Asks before moving an object whose clip or soft mask stays behind; remembered for the object on this page.</summary>
    private async Task<bool> ConfirmMayDifferAsync(PageItemViewModel page, PdfPageObject obj)
    {
        var key = (page.SourceDocumentId, page.SourcePageIndex, obj.Index, obj.Fingerprint);
        if (_mayDifferConfirmed.Contains(key)) return true;
        if (ChooseAsync is null) return false;
        var message = obj.IsClipped && obj.HasSoftMask ? _loc["ObjectEdit.Confirm.ClippedAndMasked"]
            : obj.IsClipped ? _loc["ObjectEdit.Confirm.Clipped"] : _loc["ObjectEdit.Confirm.SoftMask"];
        if (await ChooseAsync(message, [_loc["Dialog.Cancel"], _loc["ObjectEdit.Confirm.MoveAnyway"]]) != 1) return false;
        _mayDifferConfirmed.Add(key);
        return true;
    }

    /// <summary>
    /// Runs one edit of <paramref name="obj"/> on its page's source as a busy operation and, when the service returns new
    /// bytes, puts them in the session (one undo step) and re-renders the page; a refusal changes nothing and is told in
    /// the status bar. The page is listed again either way when its bytes or its objects may differ from the listing.
    /// </summary>
    private async Task<bool> ApplyObjectEditAsync(PageItemViewModel page, PdfPageObject obj,
        Func<byte[], PdfObjectRef, CancellationToken, Task<PdfObjectEditResult>> edit, string busyStatus, string doneStatus, bool removes)
    {
        if (_session is not { } session || IsBusy) return false;
        var sourceId = page.SourceDocumentId;
        var pageIndex = page.SourcePageIndex;
        var listedBytes = _objectListingBytes;
        PdfObjectEditResult? result = null;
        var applied = false;
        var stale = false;
        await RunBusyAsync(busyStatus, async ct =>
        {
            var source = session.GetSource(sourceId);
            if (!ReferenceEquals(source, listedBytes)) // edited elsewhere since it was listed
            {
                stale = true;
                StatusMessage = ObjectEditStatusText(PdfObjectEditStatus.ObjectChanged);
                return;
            }
            result = await edit(source, obj.Ref(pageIndex), ct);
            if (result is not { Succeeded: true, Pdf: { } pdf })
            {
                _log.LogInformation("Object edit on page {Page} refused: {Status} {Detail}", pageIndex + 1, result.Status, result.Detail);
                stale = result.Status == PdfObjectEditStatus.ObjectChanged;
                StatusMessage = ObjectEditStatusText(result.Status);
                return;
            }
            // Replaced meanwhile: nothing kept, and told so (the busy runner would say "Ready").
            if (!IsCurrentSource(session, sourceId, source))
            {
                stale = ReferenceEquals(_session, session);
                StatusMessage = _loc["Status.EditStale"];
                return;
            }
            session.UpdateSource(sourceId, pdf);
            applied = true;
            _ownEditBytes = pdf;
            _ownEditSource = sourceId;
            _ownEditStatus = doneStatus;
            // The service lists the edited object in the new bytes (same inventory and classification as a listing).
            _reselectAfterEdit = (sourceId, pageIndex, pdf, result.Object?.Index, result.Object?.Fingerprint);
            // A clipped object the user chose to move keeps that choice at its new place (new fingerprint).
            if (result.Object is { } edited && _mayDifferConfirmed.Contains((sourceId, pageIndex, obj.Index, obj.Fingerprint)))
                _mayDifferConfirmed.Add((sourceId, pageIndex, edited.Index, edited.Fingerprint));
            // A deletion shifts the later objects' indices: a choice keyed by index could pass to a look-alike.
            if (result.Object is null) _mayDifferConfirmed.Clear();
            RefreshSourceRenders(sourceId);
            await RenderThumbnailsAsync(ct); // re-render the now-invalidated strip thumbnails
            await UpdatePreviewAsync(SelectedPage);
            RaiseCanExecute(); // the edit just became undoable
            StatusMessage = doneStatus;
        }, edit: true);
        if (stale) await RefreshObjectsAsync();
        else EnsureObjectListingFresh();
        if (applied && removes && result is { MayRetainRemovedData: true }) await TellMayRetainAsync();
        return applied;
    }

    /// <summary>After a deletion or replacement whose removed data may still be in the file: this is not redaction. Once per
    /// document as a dialog, afterwards in the status bar. No tool is offered: the pattern redaction searches the page's
    /// text, which no longer has a deleted run, and covers no image or group.</summary>
    private async Task TellMayRetainAsync()
    {
        StatusMessage = _ownEditStatus = _loc["ObjectEdit.MayRetain"];
        if (ChooseAsync is null || ReferenceEquals(_retainNoticeShownFor, _session)) return;
        _retainNoticeShownFor = _session;
        await ChooseAsync(_loc["ObjectEdit.MayRetain.Long"], [_loc["Dialog.Ok"]]);
    }
}
