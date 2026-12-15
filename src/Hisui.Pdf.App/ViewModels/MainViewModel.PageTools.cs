using System.IO;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>Which pages a crop applies to.</summary>
public enum CropScope { Selected, All, Odd, Even, Range }

/// <summary>What the crop dialog starts from: the current page's margins (points, displayed orientation, 0 when it is
/// not cropped) and displayed size, and how many pages are selected / in the document.</summary>
public sealed record CropPrompt(PageMargins Initial, double PageWidth, double PageHeight, int SelectedCount, int PageCount);

/// <summary>The crop dialog's answer: margins in points (displayed orientation), the pages (1-based range for
/// <see cref="CropScope.Range"/>), or <paramref name="Remove"/> to give the pages their own box back.</summary>
public sealed record CropChoice(PageMargins Margins, CropScope Scope, int From, int To, bool Remove);

/// <summary>What the page-label dialog starts from (1-based page range; a summary of the current ranges; the range
/// covering <paramref name="From"/> and the number that page carries now).</summary>
public sealed record PageLabelPrompt(int PageCount, int From, int To, string Summary, PageLabelRange? Current, long FromNumber);

/// <summary>The page-label dialog's answer: label pages <paramref name="From"/>..<paramref name="To"/> (1-based), or
/// <paramref name="Clear"/> every label (plain page numbers).</summary>
public sealed record PageLabelChoice(bool Clear, int From, int To, PageLabelStyle Style, string Prefix, int FirstNumber);

/// <summary>A page position prompt (insert from a file, move pages): the document's page count, the page to place
/// after by default (1-based; 0 = before the first), and for a file its name and page count (0 = no file).</summary>
public sealed record PagePositionPrompt(string Title, string? FileName, int FilePageCount, int PageCount, int DefaultAfterPage);

/// <summary>A chosen position: before the page now at <paramref name="InsertBefore"/> (0-based; page count = at the
/// end), and the file's pages to take (0-based, inclusive).</summary>
public sealed record PagePositionChoice(int InsertBefore, int FirstFilePage, int LastFilePage);

/// <summary>What the replace dialog starts from (1-based document range) for the file chosen.</summary>
public sealed record ReplacePrompt(string FileName, int FilePageCount, int PageCount, int From, int To);

/// <summary>The replace dialog's answer: document pages and file pages, 0-based and inclusive.</summary>
public sealed record ReplaceChoice(int From, int To, int FirstFilePage, int LastFilePage);

/// <summary>
/// Page tools on the thumbnail selection: insert a blank page, insert or replace pages from a file, duplicate, move
/// (drag or position), crop and page labels. Each is one undo step in the session; the thumbnails follow the session.
/// </summary>
public partial class MainViewModel
{
    // ── Selection ────────────────────────────────────────────────────────────

    // The thumbnail list's selection (set by the view); the page commands act on it when it holds the current page.
    private IReadOnlyList<PageItemViewModel> _selectedPages = [];

    /// <summary>Set by the view whenever the thumbnail selection changes.</summary>
    public void SetPageSelection(IEnumerable<PageItemViewModel> pages) => _selectedPages = pages.ToList();

    /// <summary>Raised to have the view select these pages in the thumbnail list (after an edit rebuilt or moved them).</summary>
    public event Action<IReadOnlyList<PageItemViewModel>>? PageSelectionRequested;

    /// <summary>Indices (ascending) of the pages page commands act on: the thumbnail selection when it holds the current
    /// page, else the current page alone.</summary>
    internal IReadOnlyList<int> TargetIndices()
    {
        if (SelectedPage is null) return [];
        if (_selectedPages.Contains(SelectedPage))
        {
            var indices = _selectedPages.Select(p => Pages.IndexOf(p)).Where(i => i >= 0).Distinct().Order().ToList();
            if (indices.Count > 0) return indices;
        }
        var index = Pages.IndexOf(SelectedPage);
        return index < 0 ? [] : [index];
    }

    /// <summary>Makes the pages at <paramref name="indices"/> the selection, the first one current.</summary>
    private void SelectPages(IReadOnlyList<int> indices)
    {
        var items = indices.Where(i => (uint)i < (uint)Pages.Count).Select(i => Pages[i]).ToList();
        if (items.Count == 0) return;
        SelectedPage = items[0];
        _selectedPages = items;
        PageSelectionRequested?.Invoke(items);
    }

    private bool CanInsertPages => _session is not null;

    private void RaisePageToolsCanExecute()
    {
        InsertBlankPageCommand.NotifyCanExecuteChanged();
        ReplacePagesCommand.NotifyCanExecuteChanged();
        DuplicatePagesCommand.NotifyCanExecuteChanged();
        MovePagesToCommand.NotifyCanExecuteChanged();
        CropPagesCommand.NotifyCanExecuteChanged();
        EditPageLabelsCommand.NotifyCanExecuteChanged();
        InsertImagesCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Set by the view: the crop dialog (null = cancelled).</summary>
    public Func<CropPrompt, Task<CropChoice?>>? PromptCropAsync { get; set; }

    /// <summary>Set by the view: the page-label dialog (null = cancelled).</summary>
    public Func<PageLabelPrompt, Task<PageLabelChoice?>>? PromptPageLabelsAsync { get; set; }

    /// <summary>Set by the view: where to insert or move pages (null = cancelled).</summary>
    public Func<PagePositionPrompt, Task<PagePositionChoice?>>? PromptPagePositionAsync { get; set; }

    /// <summary>Set by the view: which pages to replace with which pages of a file (null = cancelled).</summary>
    public Func<ReplacePrompt, Task<ReplaceChoice?>>? PromptReplaceAsync { get; set; }

    // ── Reorder ──────────────────────────────────────────────────────────────

    /// <summary>Moves <paramref name="pages"/> (as one block, in document order) to just before the page now at
    /// <paramref name="insertBefore"/> (page count = to the end), as one undo step: the thumbnail drag's drop.</summary>
    public void MovePages(IReadOnlyList<PageItemViewModel> pages, int insertBefore)
    {
        if (_session is null) return;
        var indices = pages.Select(p => Pages.IndexOf(p)).Where(i => i >= 0).ToList();
        if (indices.Count == 0) return;
        var (order, moved) = _session.MovePages(indices, insertBefore);
        ApplyPageOrder(order, moved);
    }

    /// <summary>Moves the selected pages to a position typed in a dialog (the keyboard way to do what a drag does).</summary>
    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private async Task MovePagesToAsync()
    {
        if (_session is null || PromptPagePositionAsync is null) return;
        var indices = TargetIndices();
        if (indices.Count == 0) return;
        var choice = await PromptPagePositionAsync(new PagePositionPrompt(_loc["PageTools.Move.Title"], null, 0, Pages.Count, indices[^1] + 1));
        if (choice is null || _session is null) return;
        indices = TargetIndices(); // the dialog was modal, but stay on the safe side
        var (order, moved) = _session.MovePages(indices, choice.InsertBefore);
        ApplyPageOrder(order, moved);
    }

    /// <summary>Puts the thumbnail items in the session's new order (<paramref name="order"/>[i] = former index of the
    /// page now at i) keeping the items (and their renders), then selects the moved pages.</summary>
    private void ApplyPageOrder(IReadOnlyList<int> order, IReadOnlyList<int> moved)
    {
        if (!PageOrder.IsIdentity(order))
        {
            var items = order.Select(i => Pages[i]).ToList();
            for (var i = 0; i < items.Count; i++)
            {
                var at = Pages.IndexOf(items[i]);
                if (at != i) Pages.Move(at, i);
            }
            Renumber();
            RaiseCanExecute(); // undo stack changed
        }
        SelectPages(moved);
    }

    // ── Insert / replace / duplicate ─────────────────────────────────────────

    /// <summary>Inserts a blank page, the size of the current page as shown (A4 in a document without pages), after the
    /// selected pages.</summary>
    [RelayCommand(CanExecute = nameof(CanInsertPages))]
    private async Task InsertBlankPageAsync()
    {
        if (_session is not { } session) return;
        await RunBusyAsync(_loc["Status.InsertingPages"], async ct =>
        {
            var indices = TargetIndices();
            var current = SelectedPage is null ? -1 : Pages.IndexOf(SelectedPage);
            var (width, height) = current < 0 ? (595.276, 841.89) : await DisplayedSizeAsync(session, current, ct);
            var blank = await _pageService.CreateBlankPageAsync(width, height, ct);
            if (!ReferenceEquals(_session, session)) return;
            var at = Math.Min(indices.Count == 0 ? session.Pages.Count : indices[^1] + 1, session.Pages.Count);
            session.InsertSource(blank, 1, at);
            await ShowInsertedPagesAsync([at], ct);
        });
    }

    /// <summary>Reads <paramref name="path"/> and inserts the pages chosen in the position dialog where chosen.</summary>
    private async Task InsertFromPathAsync(string path)
    {
        if (_session is not { } session || PromptPagePositionAsync is null) return;
        await RunBusyAsync(_loc.Format("Status.Adding", Path.GetFileName(path)), async ct =>
        {
            var loaded = await ReadAndDecryptAsync(path, ct);
            if (loaded is null) { StatusMessage = _loc["Status.OpenCancelledEncrypted"]; return; }
            var (bytes, wasEncrypted, _, zone, _, _, _, password) = loaded.Value;
            var count = await _pageService.GetPageCountAsync(bytes, ct);
            if (count == 0) return;

            var after = TargetIndices() is { Count: > 0 } selected ? selected[^1] + 1 : Pages.Count;
            var choice = await PromptPagePositionAsync(new PagePositionPrompt(_loc["PageTools.Insert.Title"], Path.GetFileName(path), count, Pages.Count, after));
            if (choice is null || !ReferenceEquals(_session, session)) return;

            var pages = Enumerable.Range(choice.FirstFilePage, choice.LastFilePage - choice.FirstFilePage + 1).ToList();
            var at = Math.Clamp(choice.InsertBefore, 0, session.Pages.Count);
            var sourceId = session.InsertSource(bytes, count, at, pages);
            _sourceZones[sourceId] = zone;
            _sourcePasswords[sourceId] = password;
            if (wasEncrypted) SetOpenedFromEncrypted(true); // as for a merged encrypted file: enables "remove password"
            await ShowInsertedPagesAsync(Enumerable.Range(at, pages.Count).ToList(), ct);
        });
    }

    /// <summary>Replaces a range of pages with pages of another file, as one undo step.</summary>
    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private async Task ReplacePagesAsync()
    {
        if (_session is not { } session || PromptReplaceAsync is null) return;
        var path = await _dialogs.OpenPdfAsync();
        if (path is null) return;
        await RunBusyAsync(_loc.Format("Status.Adding", Path.GetFileName(path)), async ct =>
        {
            var loaded = await ReadAndDecryptAsync(path, ct);
            if (loaded is null) { StatusMessage = _loc["Status.OpenCancelledEncrypted"]; return; }
            var (bytes, wasEncrypted, _, zone, _, _, _, password) = loaded.Value;
            var count = await _pageService.GetPageCountAsync(bytes, ct);
            if (count == 0 || Pages.Count == 0) return;

            var indices = TargetIndices();
            var (from, to) = indices.Count == 0 ? (0, 0) : (indices[0], indices[^1]);
            var choice = await PromptReplaceAsync(new ReplacePrompt(Path.GetFileName(path), count, Pages.Count, from + 1, to + 1));
            if (choice is null || !ReferenceEquals(_session, session) || choice.To >= session.Pages.Count) return;

            var pages = Enumerable.Range(choice.FirstFilePage, choice.LastFilePage - choice.FirstFilePage + 1).ToList();
            var sourceId = session.ReplacePages(choice.From, choice.To - choice.From + 1, bytes, count, pages);
            _sourceZones[sourceId] = zone;
            _sourcePasswords[sourceId] = password;
            if (wasEncrypted) SetOpenedFromEncrypted(true);
            await ShowInsertedPagesAsync(Enumerable.Range(choice.From, pages.Count).ToList(), ct);
            StatusMessage = _loc.Format("Status.PagesReplaced", choice.To - choice.From + 1, pages.Count);
        });
    }

    /// <summary>Inserts copies of the selected pages right after them, as one undo step. Each copy is a page of its own
    /// (made from the page as shown, with its crop): later edits to one don't show on the other. A copy that would carry
    /// content of pages not copied that could not be checked (see <see cref="LeftOutContentReport"/>) is made as an image
    /// of the page instead, as redaction does with a kept page: once the copy is a source of its own, nothing later could
    /// tell what of those pages it holds (a delete, a redaction, a save and reopen). Such an image is the page as shown
    /// (its visible box, turned), upright at 0,0: its crop is moved onto it (<see cref="CropOnImage"/>), so the copy shows
    /// what the original shows and can still be uncropped.</summary>
    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private async Task DuplicatePagesAsync()
    {
        if (_session is not { } session) return;
        if (!await FlushFieldEditAsync()) return; // a value being typed belongs to the page copied (not written: no copy)
        await RunBusyAsync(_loc["Status.InsertingPages"], async ct =>
        {
            var indices = TargetIndices();
            if (indices.Count == 0 || !ReferenceEquals(_session, session)) return;
            var version = session.Version;
            var crops = indices.Select(i => session.Pages[i].Crop).ToList();
            var carrying = new LeftOutContentReport();
            var copy = await _pageService.BuildPagesAsync(session, indices, ct, carrying);
            var asImages = carrying.OutputPagesKeptWhole;
            // Every copy made an image: those reported, and those redaction rebuilds from their render with them.
            var images = new HashSet<int>();
            if (asImages.Count > 0)
            {
                var geometry = await _pageService.GetPageGeometryAsync(copy, ct);
                copy = await _redaction.RedactAsync(copy, asImages.Select(i => (i, new PdfRect(0, 0, 0, 0))).ToList(), 300, ct, images);
                for (var k = 0; k < crops.Count; k++)
                    if (images.Contains(k) && crops[k] is { } crop && k < geometry.Count) crops[k] = CropOnImage(crop, geometry[k]);
            }
            if (!ReferenceEquals(_session, session)) return; // another document now
            if (session.Version != version) // edited meanwhile: the copy is stale
            {
                StatusMessage = _loc["Status.DuplicateStale"];
                return;
            }
            var copies = session.Duplicate(indices, copy, indices.Count, crops);
            await ShowInsertedPagesAsync(copies, ct);
            if (images.Count > 0) StatusMessage = _loc.Format("Status.DuplicatedAsImages", images.Count);
        });
    }

    /// <summary><paramref name="crop"/> (in the raw coordinates of a page whose geometry is <paramref name="page"/>) on
    /// the image of that page redaction makes: a page of the visible box's displayed size, upright, at 0,0, the render
    /// drawn over it (PdfRedactionService). The part of the render the crop shows, as a box of that page.</summary>
    internal static PageBox CropOnImage(PageBox crop, SourcePageGeometry page)
    {
        var shown = PageCrop.ToFraction(page.VisibleBox, page.Rotate, crop); // top-left, y down
        var (width, height) = PageCrop.DisplayedSize(page.VisibleBox, page.Rotate);
        return PageBox.FromCorners(shown.Left * width, (1 - shown.Bottom) * height, shown.Right * width, (1 - shown.Top) * height);
    }

    /// <summary>After pages were inserted into the session: reads the new sources' page sizes, shows the pages (even when
    /// that read is cancelled) and selects the new ones.</summary>
    private async Task ShowInsertedPagesAsync(IReadOnlyList<int> inserted, CancellationToken ct)
    {
        try { await LoadPageSizesAsync(ct); }
        finally
        {
            SyncPagesFromSession();
            SelectPages(inserted);
            RaiseCanExecute();
        }
        await RenderThumbnailsAsync(ct);
    }

    // ── Crop ─────────────────────────────────────────────────────────────────

    // Page boxes per source (the bytes they were read from): crop dialog, crop overlays, blank page size.
    private readonly Dictionary<int, (byte[] Bytes, IReadOnlyList<SourcePageGeometry> Pages)> _pageGeometry = [];

    /// <summary>Reads the page geometry of <paramref name="sourceIds"/> not read yet (or edited since). False when the
    /// document was replaced meanwhile.</summary>
    private async Task<bool> EnsureGeometryAsync(PdfDocumentSession session, IEnumerable<int> sourceIds, CancellationToken ct)
    {
        foreach (var id in sourceIds.Distinct().ToList())
        {
            var bytes = session.GetSource(id);
            if (_pageGeometry.TryGetValue(id, out var known) && ReferenceEquals(known.Bytes, bytes)) continue;
            var pages = await _pageService.GetPageGeometryAsync(bytes, ct);
            if (!ReferenceEquals(_session, session)) return false;
            _pageGeometry[id] = (bytes, pages);
        }
        return true;
    }

    private SourcePageGeometry? GeometryOf(PdfPageRef page) =>
        _pageGeometry.TryGetValue(page.SourceDocumentId, out var known) && (uint)page.SourcePageIndex < (uint)known.Pages.Count
            ? known.Pages[page.SourcePageIndex] : null;

    private static int DisplayedRotation(SourcePageGeometry geometry, PdfPageRef page) => (geometry.Rotate + (int)page.Rotation) % 360;

    /// <summary>The page at <paramref name="index"/> as shown: its crop (else its own visible box), turned by its
    /// rotation; A4 when its geometry can't be read.</summary>
    private async Task<(double Width, double Height)> DisplayedSizeAsync(PdfDocumentSession session, int index, CancellationToken ct)
    {
        var page = session.Pages[index];
        if (!await EnsureGeometryAsync(session, [page.SourceDocumentId], ct) || GeometryOf(page) is not { } geometry) return (595.276, 841.89);
        var box = page.Crop?.Intersect(geometry.VisibleBox) ?? geometry.VisibleBox;
        return PageCrop.DisplayedSize(box, DisplayedRotation(geometry, page));
    }

    /// <summary>Gives each thumbnail its crop shading from the session; reads missing geometry in the background.</summary>
    private void UpdateCropOverlays()
    {
        if (_session is not { } session) return;
        var missing = false;
        for (var i = 0; i < Pages.Count && i < session.Pages.Count; i++)
        {
            var page = session.Pages[i];
            if (page.Crop is not { } crop) Pages[i].CropFraction = null;
            else if (GeometryOf(page) is { } geometry) Pages[i].CropFraction = PageCrop.ToFraction(geometry.VisibleBox, geometry.Rotate, crop);
            else missing |= !_pageGeometry.ContainsKey(page.SourceDocumentId);
        }
        if (missing) _ = LoadCropGeometryAsync(session);
    }

    private async Task LoadCropGeometryAsync(PdfDocumentSession session)
    {
        try
        {
            var ids = session.Pages.Where(p => p.Crop is not null).Select(p => p.SourceDocumentId)
                .Where(id => !_pageGeometry.ContainsKey(id)).Distinct().ToList();
            if (ids.Count > 0 && await EnsureGeometryAsync(session, ids, CancellationToken.None) && ReferenceEquals(_session, session))
                UpdateCropOverlays();
        }
        catch (Exception ex)
        {
            StatusMessage = _loc.Format("Status.RenderError", ex.Message);
        }
    }

    /// <summary>Crops (or uncrops) the chosen pages to margins given in the displayed orientation, as one undo step. The
    /// crop only hides what lies outside it: the content stays in the file, and removing the crop shows it again.</summary>
    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private async Task CropPagesAsync()
    {
        if (_session is not { } session || SelectedPage is null || PromptCropAsync is null) return;
        var loaded = false;
        await RunBusyAsync(_loc["Status.ReadingPages"], async ct =>
            loaded = await EnsureGeometryAsync(session, session.Pages.Select(p => p.SourceDocumentId), ct));
        if (!loaded || !ReferenceEquals(_session, session) || SelectedPage is null) return;

        var current = Pages.IndexOf(SelectedPage);
        if (current < 0 || GeometryOf(session.Pages[current]) is not { } geometry) return;
        var page = session.Pages[current];
        var rotation = DisplayedRotation(geometry, page);
        var (width, height) = PageCrop.DisplayedSize(geometry.VisibleBox, rotation);
        var initial = page.Crop is { } crop ? PageCrop.ToMargins(geometry.VisibleBox, rotation, crop) : new PageMargins(0, 0, 0, 0);
        var selected = TargetIndices();
        var choice = await PromptCropAsync(new CropPrompt(initial, width, height, selected.Count, Pages.Count));
        if (choice is null || !ReferenceEquals(_session, session)) return;

        var count = session.Pages.Count;
        IEnumerable<int> targets = choice.Scope switch
        {
            CropScope.All => Enumerable.Range(0, count),
            CropScope.Odd => Enumerable.Range(0, count).Where(i => i % 2 == 0), // pages 1, 3, 5 …
            CropScope.Even => Enumerable.Range(0, count).Where(i => i % 2 == 1),
            CropScope.Range => Enumerable.Range(0, count).Where(i => i >= choice.From - 1 && i <= choice.To - 1),
            _ => TargetIndices(),
        };
        var crops = new List<(int Index, PageBox? Crop)>();
        var skipped = 0;
        foreach (var i in targets)
        {
            var target = session.Pages[i];
            if (choice.Remove) { crops.Add((i, null)); continue; }
            if (GeometryOf(target) is { } g && PageCrop.FromMargins(g.VisibleBox, DisplayedRotation(g, target), choice.Margins) is { } box)
                crops.Add((i, box));
            else
                skipped++; // the margins leave nothing of this (smaller) page
        }
        session.SetCrops(crops);
        UpdateCropOverlays();
        RaiseCanExecute(); // undo stack changed
        StatusMessage = choice.Remove
            ? _loc.Format("Status.CropRemoved", crops.Count)
            : skipped == 0 ? _loc.Format("Status.Cropped", crops.Count) : _loc.Format("Status.CroppedSkipped", crops.Count, skipped);
    }

    // ── Page labels ──────────────────────────────────────────────────────────

    /// <summary>Labels a range of pages (style, prefix, first number) or clears every label, as one undo step.</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task EditPageLabelsAsync()
    {
        if (_session is not { } session || PromptPageLabelsAsync is null || Pages.Count == 0) return;
        var indices = TargetIndices();
        var (from, to) = indices.Count > 1 ? (indices[0], indices[^1]) : (indices.Count == 1 ? indices[0] : 0, Pages.Count - 1);
        var current = session.PageLabels.LastOrDefault(r => r.StartIndex <= from);
        var summary = string.Join(Environment.NewLine, session.PageLabels.Select((r, k) =>
        {
            var end = k + 1 < session.PageLabels.Count ? session.PageLabels[k + 1].StartIndex : session.Pages.Count;
            return _loc.Format("PageLabels.SummaryRow", r.StartIndex + 1, end, session.PageLabel(r.StartIndex), session.PageLabel(end - 1));
        }));
        var choice = await PromptPageLabelsAsync(new PageLabelPrompt(Pages.Count, from + 1, to + 1, summary, current,
            PageLabelRanges.NumberAt(session.PageLabels, from)));
        if (choice is null || !ReferenceEquals(_session, session)) return;

        session.SetPageLabels(choice.Clear ? [] : PageLabelRanges.Apply(session.PageLabels, session.Pages.Count,
            choice.From - 1, choice.To - 1, choice.Style, choice.Prefix, choice.FirstNumber));
        Renumber();
        RaiseCanExecute(); // undo stack changed
    }
}
