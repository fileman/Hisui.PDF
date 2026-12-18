using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

public partial class MainViewModel
{
    /// <summary>
    /// Finds the blanks, tick boxes and empty table cells of the open document and turns them into fillable
    /// form fields. One undo step for the whole document.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task DetectFormFieldsAsync()
    {
        if (_session is null) return;

        var session = _session;
        await RunBusyAsync(_loc["Status.DetectingFields"], async ct =>
        {
            // Fields live in the source documents, so detect per source (a merged document has several).
            var updates = new List<(int Id, byte[] Read, byte[] Bytes)>();
            var total = 0;
            foreach (var id in session.Pages.Select(p => p.SourceDocumentId).Distinct().ToList())
            {
                ct.ThrowIfCancellationRequested();
                var source = session.GetSource(id);
                var specs = await _formDetector.DetectFieldsAsync(source, ct);
                if (specs.Count == 0) continue;
                updates.Add((id, source, await _forms.AddFieldsAsync(source, specs, ct)));
                total += specs.Count;
            }

            if (updates.Count == 0)
            {
                StatusMessage = _loc["Status.NoFieldsFound"];
                return;
            }
            // Another edit (fields, comments, outline) replaced a source meanwhile: nothing is kept.
            if (updates.Any(u => !IsCurrentSource(session, u.Id, u.Read))) { StatusMessage = _loc["Status.EditStale"]; return; }

            using (session.BeginTransaction())
                foreach (var (id, _, bytes) in updates)
                    session.UpdateSource(id, bytes);

            foreach (var (id, _, _) in updates) RefreshSourceRenders(id);
            foreach (var page in Pages) page.Thumbnail = null;
            await RenderThumbnailsAsync(ct);
            await UpdatePreviewAsync(SelectedPage);
            RaiseCanExecute(); // the new fields just became undoable
            StatusMessage = _loc.Format("Status.FieldsCreated", total);
        }, edit: true);
    }

    // ── Fill and lay out existing fields ──────────────────────────────────────

    /// <summary>Forms panel open with no creation tool: fields are laid out (move/resize/align/delete) instead of filled.</summary>
    public bool IsFormLayoutMode => IsToolPanelOpen && RibbonTab == RibbonTab.Forms && !IsAnnotationActive;

    /// <summary>Layout mode shows each field's position in the tab order.</summary>
    [ObservableProperty] private bool _showTabOrder;

    partial void OnIsToolPanelOpenChanged(bool value) => RaiseFormLayoutModeChanged();

    private void RaiseFormLayoutModeChanged()
    {
        OnPropertyChanged(nameof(IsFormLayoutMode));
        RaisePlacedLayerChanged();
        OnPropertyChanged(nameof(IsCommentsPanel));
        OnPropertyChanged(nameof(IsBookmarksPanel));
        _ = RefreshCommentsAsync();
        _ = RefreshBookmarksAsync();
        OnPropertyChanged(nameof(IsAttachmentsPanel));
        _ = RefreshAttachmentsAsync();
        if (!IsFormLayoutMode) ClearFieldSelection();
    }

    /// <summary>Set by the view: edits field properties in a dialog for the given number of selected fields, offering the
    /// given text fields as calculation operands (null = cancelled).</summary>
    public Func<FormFieldProperties, int, IReadOnlyList<string>, Task<FormFieldProperties?>>? ShowFieldPropertiesDialog { get; set; }

    /// <summary>Copies onto <paramref name="target"/> only what changed from <paramref name="before"/> to
    /// <paramref name="after"/>; the name stays the target's own (field names are unique).</summary>
    internal static FormFieldProperties ApplyChanges(FormFieldProperties before, FormFieldProperties after, FormFieldProperties target)
    {
        T Pick<T>(Func<FormFieldProperties, T> get) => EqualityComparer<T>.Default.Equals(get(before), get(after)) ? get(target) : get(after);
        return target with
        {
            Tooltip = Pick(p => p.Tooltip),
            Required = Pick(p => p.Required),
            ReadOnly = Pick(p => p.ReadOnly),
            Multiline = Pick(p => p.Multiline),
            MaxLength = Pick(p => p.MaxLength),
            FontName = Pick(p => p.FontName),
            FontSize = Pick(p => p.FontSize),
            Alignment = Pick(p => p.Alignment),
            Format = Pick(p => p.Format),
            Decimals = Pick(p => p.Decimals),
            DatePattern = Pick(p => p.DatePattern),
            Options = before.Options.SequenceEqual(after.Options) ? target.Options : after.Options,
        };
    }

    /// <summary>Set by the view: a message with choices; returns the chosen index or -1.</summary>
    public Func<string, string[], Task<int>>? ChooseAsync { get; set; }

    // Field edits rewrite the source without the busy overlay (it would steal focus while typing); the gate keeps
    // them in order.
    private readonly SemaphoreSlim _fieldGate = new(1, 1);
    private (PageItemViewModel Page, PdfFormWidget Field, string Value)? _pendingFieldEdit;

    /// <summary>Loads <paramref name="item"/>'s widgets, keeping the current list (and live editors) when unchanged.</summary>
    // Widgets of every page of a source, valid while the source bytes are the same array. One parse per source version:
    // reading a single page's widgets parses the whole PDF anyway, so a per-page read cost a full parse per page scrolled.
    private readonly Dictionary<int, (byte[] Bytes, Task<IReadOnlyList<IReadOnlyList<PdfFormWidget>>> Widgets)> _fieldCache = [];

    private async Task LoadFieldsAsync(PageItemViewModel item)
    {
        if (_session is null) return;
        var bytes = _session.GetSource(item.SourceDocumentId);
        // Unreadable form structure: the page stays view-only.
        var all = await CachedReadAsync(_fieldCache, item.SourceDocumentId, bytes, () => _forms.ReadAllWidgetsAsync(bytes, _closing.Token));
        var widgets = (uint)item.SourcePageIndex < (uint)all.Count ? all[item.SourcePageIndex] : [];
        if (!widgets.SequenceEqual(item.Fields, FieldEquality.Instance)) ApplyFields(item, widgets);
        item.FieldsReadFrom = bytes; // the list is these bytes' (equal or applied)
        await LoadPlacedAsync(item, bytes);
        await LoadLinksAsync(item);
    }

    /// <summary>Records typed text; written into the PDF by <see cref="FlushFieldEditAsync"/> (focus leaves, Enter,
    /// or before any document operation).</summary>
    public void SetPendingFieldEdit(PageItemViewModel page, PdfFormWidget field, string value) =>
        _pendingFieldEdit = (page, field, value);

    /// <returns>False when a value was being typed and was not written (refused, failed, overtaken, or not a
    /// field the fill reaches): the status bar says why, the editors show the source's value, and a caller about to
    /// save, cut, redact or close must not go on as if it had been written. Also false when a field write
    /// already running (a flush started by focus leaving the field, as a ribbon button takes it, or a check box or list
    /// choice) is not written: every such write is awaited, so a save never builds from the source before it.</returns>
    public async Task<bool> FlushFieldEditAsync()
    {
        var written = true;
        while (true)
        {
            if (_pendingFieldEdit is { } edit)
            {
                _pendingFieldEdit = null;
                var started = SetFieldValueAsync(edit.Page, edit.Field, edit.Value); // tracked in _fieldWrites unless done
                if (started.IsCompleted && !started.Result) written = false;
            }
            if (_fieldWrites.Count == 0) return written;
            foreach (var write in _fieldWrites.ToList())
            {
                if (!await write) written = false;
                _fieldWrites.Remove(write); // done (its own removal may run after this)
            }
        }
    }

    /// <summary>Field value writes running (each removes itself when done), awaited by
    /// <see cref="FlushFieldEditAsync"/>.</summary>
    private readonly List<Task<bool>> _fieldWrites = [];

    /// <returns>Whether the value is in the source now.</returns>
    public Task<bool> SetFieldValueAsync(PageItemViewModel page, PdfFormWidget field, string value)
    {
        var write = WriteFieldValueAsync(page, field, value);
        if (write.IsCompleted) return write;
        _fieldWrites.Add(write);
        return Forget(write);

        async Task<bool> Forget(Task<bool> running)
        {
            try { return await running; }
            finally { _fieldWrites.Remove(running); }
        }
    }

    private async Task<bool> WriteFieldValueAsync(PageItemViewModel page, PdfFormWidget field, string value)
    {
        if (_session is not { } session) return false; // the document the value was typed in
        // "unchanged" is what the source holds for that widget now, read under the gate (after
        // any write queued before this one), not the value the editor was built with: a value written since (typed,
        // then cleared) is cleared too.
        var wrote = false;
        IReadOnlyList<IReadOnlyList<PdfFormWidget>>? before = null; // the source's widgets before the write
        var kept = await EditFieldsAsync(page, async src =>
            {
                // Not when the field also holds a copy beside /V (a value cleared by an
                // older release, its appearance left): written, so the copy is dropped.
                var listed = before = await CachedReadAsync(_fieldCache, page.SourceDocumentId, src, () => _forms.ReadAllWidgetsAsync(src, _closing.Token));
                // A listing cancelled by the tab closing reads as empty; nothing is written from it (the check
                // after the write would have no "before" to compare with).
                _closing.Token.ThrowIfCancellationRequested();
                if (Holds(listed, page, field, value) && !HoldsCopies(listed, page, field))
                    return src; // already so: nothing to write
                var result = await _forms.FillAndCalculateAsync(src, new Dictionary<string, string> { [field.Name] = value });
                ReportCalculation(result);
                // No field of that name in the form's /Fields tree (a widget only listed in /Annots), or no
                // form: nothing written, so nothing kept (the editor would show a value the file does not hold).
                if (result.NotFilled.Count > 0) throw new FieldNotWrittenException();
                wrote = true;
                return result.Pdf;
            },
            // Text keeps its editor (rebuilding would drop the caret); buttons rebuild so a radio group re-syncs.
            // Calculated fields are recomputed in the same rewrite: one undo step with the edit.
            rebuild: field.Type is PdfFormFieldType.CheckBox or PdfFormFieldType.RadioButton,
            // The widget edited holds the value now, as the panel reads it; else nothing is kept
            // (a name the fill wrote elsewhere, a widget of the same name outside the tree). And no copy of
            // its old value is left beside /V (an appearance, a rich value, XFA data). Nor by
            // a widget of a field above it that showed a value before (a parent's /V, gone with the write).
            written: pages => Holds(pages, page, field, value) && !HoldsCopies(pages, page, field) && !AboveHoldsCopies(pages, before, field),
            keepsIndices: true);
        // A value not written is unsaved intent (closing asks); another value written later into that widget, it
        // no longer is (nits 4, 5). Not a value the source already held: an editor rebuilt from the source reports its
        // text as typed (Avalonia raises TextChanged for it), which says nothing of what the user meant.
        if (!kept) RecordUnappliedFieldEdit(session, page, field.AnnotIndex);
        else if (wrote) ForgetUnappliedFieldEdit(session, page, field.AnnotIndex);
        return kept;
    }

    /// <summary>Whether <paramref name="field"/>'s widget, in <paramref name="pages"/> (a source's widgets as the
    /// panel lists them), holds <paramref name="value"/> as its editor shows it.</summary>
    private static bool Holds(IReadOnlyList<IReadOnlyList<PdfFormWidget>> pages, PageItemViewModel page, PdfFormWidget field, string value) =>
        Widget(pages, page, field) is { } widget && (widget.Value ?? "") == value;

    /// <summary>Whether <paramref name="field"/>'s widget, in <paramref name="pages"/>, still holds a value beside
    /// /V (<see cref="PdfFormWidget.HoldsValueCopies"/>). Or any other widget of that field, on
    /// any page of the source (one its /Kids do not list, too).</summary>
    private static bool HoldsCopies(IReadOnlyList<IReadOnlyList<PdfFormWidget>> pages, PageItemViewModel page, PdfFormWidget field) =>
        Widget(pages, page, field) is not { HoldsValueCopies: false } ||
        pages.Any(widgets => widgets.Any(w => w.Name == field.Name && w.HoldsValueCopies));

    /// <summary>Whether a widget of a field above <paramref name="field"/> (its name a prefix
    /// of the field's, up to a dot) that showed a value in <paramref name="before"/> still holds a copy of one in
    /// <paramref name="pages"/>: an unnamed widget of a parent whose /V the write took away, its appearance left.
    /// The widgets that showed a value are gathered once per page, so the check is linear in
    /// the widgets (100 000 widgets under one parent, each looked up among the page's, was 10^10 steps on the UI thread).</summary>
    private static bool AboveHoldsCopies(IReadOnlyList<IReadOnlyList<PdfFormWidget>> pages,
        IReadOnlyList<IReadOnlyList<PdfFormWidget>>? before, PdfFormWidget field)
    {
        if (before is null) return false;
        for (var p = 0; p < pages.Count && p < before.Count; p++)
        {
            HashSet<(int, string)>? showed = null; // this page's widgets (index, name) that showed a value before
            foreach (var w in pages[p])
            {
                if (!w.HoldsValueCopies || field.Name.Length <= w.Name.Length || field.Name[w.Name.Length] != '.' ||
                    !field.Name.StartsWith(w.Name, StringComparison.Ordinal))
                    continue;
                showed ??= before[p].Where(b => !string.IsNullOrEmpty(b.Value)).Select(b => (b.AnnotIndex, b.Name)).ToHashSet();
                if (showed.Contains((w.AnnotIndex, w.Name))) return true;
            }
        }
        return false;
    }

    /// <summary>The widget at <paramref name="field"/>'s /Annots index on <paramref name="page"/>, when it is still that
    /// field (same name and type).</summary>
    private static PdfFormWidget? Widget(IReadOnlyList<IReadOnlyList<PdfFormWidget>> pages, PageItemViewModel page, PdfFormWidget field) =>
        (uint)page.SourcePageIndex < (uint)pages.Count &&
        pages[page.SourcePageIndex].FirstOrDefault(w => w.AnnotIndex == field.AnnotIndex) is { } widget &&
        widget.Name == field.Name && widget.Type == field.Type ? widget : null;

    /// <summary>A field value the fill did not write (<see cref="FormCalculationResult.NotFilled"/>, or not in
    /// the widget edited): told as <c>Status.FieldNotWritten</c>, nothing kept.</summary>
    private sealed class FieldNotWrittenException : Exception;

    /// <summary>A field edit while a busy operation runs: told as <c>Status.FieldBusy</c>,
    /// nothing kept.</summary>
    private sealed class FieldBusyException : Exception;

    private void ReportCalculation(FormCalculationResult result) => ReportCalculation([result]);

    /// <summary>Tells what the recalculations (one per source edited) could not do: out of range, unknown field, over the
    /// limits, locked by a signature. Nothing to tell leaves the status as it is, except a message of this kind left by
    /// an earlier pass: it is cleared, as the field it named has been recalculated.</summary>
    private void ReportCalculation(IReadOnlyCollection<FormCalculationResult> results)
    {
        List<string> Names(Func<FormCalculationResult, IReadOnlyList<string>> get) => results.SelectMany(get).Distinct(StringComparer.Ordinal).ToList();
        var (overflowed, unresolved, locked) = (Names(r => r.Overflowed), Names(r => r.Unresolved), Names(r => r.Locked));
        string? message = null;
        // A dropped appearance or XFA data another part of the document still refers to.
        if (results.Any(r => r.MayRetainRemovedData))
            message = _loc["Status.FieldCopyMayRemain"];
        else if (overflowed.Count > 0)
            message = _loc.Format("Status.CalcOverflow", CalcNames(overflowed));
        else if (unresolved.Count > 0)
            message = _loc.Format("Status.CalcUnresolved", CalcNames(unresolved));
        else if (results.Any(r => r.LimitReached))
            message = _loc["Status.CalcLimit"];
        else if (locked.Count > 0)
            message = _loc.Format("Status.CalcLocked", CalcNames(locked));

        if (message is not null)
            StatusMessage = _calculationStatus = message;
        else if (_calculationStatus is not null)
        {
            if (StatusMessage == _calculationStatus) StatusMessage = _loc["Status.Ready"];
            _calculationStatus = null;
        }
    }

    /// <summary>The last status set by <see cref="ReportCalculation(IReadOnlyCollection{FormCalculationResult})"/>.</summary>
    private string? _calculationStatus;

    /// <summary>The first three names, then how many more.</summary>
    private string CalcNames(IReadOnlyList<string> names) =>
        names.Count <= 3 ? string.Join(", ", names) : string.Join(", ", names.Take(3)) + " " + _loc.Format("Status.CalcMore", names.Count - 3);

    /// <summary>Set by the view: picks a handwritten signature image from the library (null = cancelled).</summary>
    public Func<Task<byte[]?>>? PickSignatureImageAsync { get; set; }

    /// <summary>
    /// Signs an empty signature field. Handwritten: the image from the library is drawn in the field's box and the
    /// field, now filled, is removed (one undo step). Digital: a certificate (PAdES) signature fills the field itself.
    /// </summary>
    public async Task SignFieldAsync(PageItemViewModel page, PdfFormWidget field)
    {
        if (ChooseAsync is null) return;
        var how = await ChooseAsync(_loc["Sign.FieldHow"], [_loc["Dialog.Cancel"], _loc["Sign.Handwritten"], _loc["Sign.Digital"]]);
        if (how == 2)
        {
            await SignIntoFieldAsync(field.Name);
            return;
        }
        if (how != 1 || PickSignatureImageAsync is null || await PickSignatureImageAsync() is not { } image) return;
        await EditFieldsAsync(page, async src =>
        {
            var signed = await _annotations.AddImageOverlayAsync(src, page.SourcePageIndex, image, field.Rect);
            return await _forms.DeleteWidgetsAsync(signed, page.SourcePageIndex, [field.AnnotIndex]);
        }, rebuild: true, listed: page.FieldsReadFrom ?? NotListed);
    }

    public Task MoveFieldsAsync(PageItemViewModel page, IReadOnlyDictionary<int, PdfRect> rects) =>
        MoveFieldsAsync(page, rects, page.FieldsReadFrom ?? NotListed);

    private Task MoveFieldsAsync(PageItemViewModel page, IReadOnlyDictionary<int, PdfRect> rects, byte[] listed) =>
        rects.Count == 0 ? Task.CompletedTask
            : EditFieldsAsync(page, src => _forms.SetWidgetRectsAsync(src, page.SourcePageIndex, rects), rebuild: true, listed: listed, keepsIndices: true);

    /// <summary>Stands for "no list": never a source, so an edit by index given it is refused as stale.</summary>
    private static readonly byte[] NotListed = [];

    /// <param name="written">Given the source's widgets after the edit (as the panel lists them), whether the
    /// edit did what was asked; false: nothing is kept (<c>Status.FieldNotWritten</c>).</param>
    /// <param name="listed">The bytes the widgets an edit names by index were listed from (the page's list, or
    /// the selection's); another source now: nothing is done (<c>Status.EditStale</c>), as an object edit.</param>
    /// <param name="keepsIndices">The edit leaves every widget at its /Annots index (a move, a resize, a value,
    /// properties): a selection listed from the source edited stays valid on the result.</param>
    /// <returns>Whether the edit was kept (or changed nothing, the source returned as it was).</returns>
    private async Task<bool> EditFieldsAsync(PageItemViewModel page, Func<byte[], Task<byte[]>> edit, bool rebuild,
        Func<IReadOnlyList<IReadOnlyList<PdfFormWidget>>, bool>? written = null, byte[]? listed = null, bool keepsIndices = false)
    {
        if (_session is not { } session) return false;
        await _fieldGate.WaitAsync();
        var kept = false;
        try
        {
            // Not while a busy operation runs (an extract, a split or an export building from
            // the sources, Enter or a click reaching a field under the overlay): its output could hold the value before
            // the edit while the window shows the edit made. Nothing kept; the field shows the source's value.
            if (IsBusy) throw new FieldBusyException();
            var id = page.SourceDocumentId;
            var source = session.GetSource(id);
            // The list (or selection) the edit names widgets of by index is of other bytes: it could name others.
            if (listed is not null && !ReferenceEquals(listed, source)) { StatusMessage = _loc["Status.EditStale"]; return false; }
            var updated = await edit(source);
            // A busy edit (a redaction) replaced the source meanwhile: this one would undo it.
            if (!IsCurrentSource(session, id, source)) { StatusMessage = _loc["Status.EditStale"]; return false; }
            // Nothing to change (a value the source already holds): nothing to keep or show anew.
            if (ReferenceEquals(updated, source)) return kept = true;
            Task<IReadOnlyList<IReadOnlyList<PdfFormWidget>>>? all = null;
            if (written is not null)
            {
                all = _forms.ReadAllWidgetsAsync(updated, _closing.Token);
                if (!written(await all)) throw new FieldNotWrittenException();
                if (!IsCurrentSource(session, id, source)) { StatusMessage = _loc["Status.EditStale"]; return false; }
            }
            session.UpdateSource(id, updated);
            kept = true;
            RefreshSourceRenders(id); // every page of the source drawn again

            all ??= _forms.ReadAllWidgetsAsync(updated, _closing.Token);
            _fieldCache[id] = (updated, all);
            var pages = await all;
            var widgets = (uint)page.SourcePageIndex < (uint)pages.Count ? pages[page.SourcePageIndex] : [];
            if (rebuild) page.Fields = widgets;
            else page.SetFieldValues(widgets); // the live editors stay; only calculated values are shown anew
            page.FieldsReadFrom = updated;
            // The selection was listed from the bytes edited and the edit kept every index: it is
            // the result's (align twice, nudge then delete); else it stays of the old bytes and is refused as stale.
            if (keepsIndices && ReferenceEquals(_fieldSelectionReadFrom, source)) _fieldSelectionReadFrom = updated;
            // Calculated fields (or another widget of the edited field) on other pages of this source changed too.
            foreach (var other in Pages)
            {
                if (ReferenceEquals(other, page) || other.SourceDocumentId != id || other.Fields.Count == 0) continue;
                var otherWidgets = (uint)other.SourcePageIndex < (uint)pages.Count ? pages[other.SourcePageIndex] : [];
                if (!otherWidgets.SequenceEqual(other.Fields, FieldEquality.Instance))
                {
                    InvalidatePageCache(id, other.SourcePageIndex);
                    ApplyFields(other, otherWidgets);
                }
                other.FieldsReadFrom = updated;
            }
            await RenderThumbnailsAsync();
            await UpdatePreviewAsync(SelectedPage);
            if (!ReferenceEquals(page, SelectedPage)) EnsurePagePreview(page);
            RaiseCanExecute(); // the edit just became undoable
        }
        catch (FieldNotWrittenException)
        {
            StatusMessage = _loc["Status.FieldNotWritten"];
        }
        catch (FieldBusyException)
        {
            StatusMessage = _loc["Status.FieldBusy"];
        }
        catch (FieldValueRetainedException)
        {
            StatusMessage = _loc["Status.FieldDeleteRetained"];
        }
        catch (Exception ex)
        {
            StatusMessage = EditErrorText(ex);
        }
        finally
        {
            _fieldGate.Release();
        }
        // Refused, failed or overtaken: the editors show what the source holds (what a save keeps), not the value
        // typed, the box moved or the field deleted.
        if (!kept && ReferenceEquals(_session, session)) await ShowSourceFieldsAsync(session, page);
        return kept;
    }

    /// <summary>The widgets <paramref name="page"/>'s source holds now, its editors rebuilt; the other pages of
    /// the source get theirs as after an edit. Unreadable: no editors, as when a page is loaded.</summary>
    private async Task ShowSourceFieldsAsync(PdfDocumentSession session, PageItemViewModel page)
    {
        var id = page.SourceDocumentId;
        var bytes = session.GetSource(id);
        var pages = await CachedReadAsync(_fieldCache, id, bytes, () => _forms.ReadAllWidgetsAsync(bytes, _closing.Token));
        if (!ReferenceEquals(_session, session) || !ReferenceEquals(session.GetSource(id), bytes)) return;
        IReadOnlyList<PdfFormWidget> On(PageItemViewModel p) => (uint)p.SourcePageIndex < (uint)pages.Count ? pages[p.SourcePageIndex] : [];
        page.Fields = [.. On(page)]; // a new list: the editors are rebuilt even when the widgets read are the ones shown
        page.FieldsReadFrom = bytes;
        foreach (var other in Pages)
        {
            if (ReferenceEquals(other, page) || other.SourceDocumentId != id) continue;
            if (!On(other).SequenceEqual(other.Fields, FieldEquality.Instance)) ApplyFields(other, On(other));
            other.FieldsReadFrom = bytes;
        }
    }

    /// <summary>Shows a page's new widgets: in place when only calculated values changed (a field being typed in elsewhere
    /// on the page keeps its editor), otherwise by rebuilding the page's editors.</summary>
    private static void ApplyFields(PageItemViewModel item, IReadOnlyList<PdfFormWidget> widgets)
    {
        var current = item.Fields;
        var valuesOnly = current.Count == widgets.Count && current.Zip(widgets).All(p =>
            FieldEquality.Instance.Equals(p.First, p.Second with { Value = p.First.Value }) &&
            (p.First.Value == p.Second.Value || p.Second.Calculation != FieldCalculationKind.None));
        if (valuesOnly) item.SetFieldValues(widgets);
        else item.Fields = widgets;
    }

    /// <summary>Text fields of the source that a calculation of <paramref name="self"/> can use, in page order.</summary>
    private async Task<IReadOnlyList<string>> CalculationCandidatesAsync(int sourceId, byte[] bytes, string self)
    {
        var all = await CachedReadAsync(_fieldCache, sourceId, bytes, () => _forms.ReadAllWidgetsAsync(bytes, _closing.Token));
        return all.SelectMany(p => p).Where(w => w.Type == PdfFormFieldType.Text && w.Name != self)
            .Select(w => w.Name).Distinct(StringComparer.Ordinal).ToList();
    }

    // ── Selection (layout mode) ───────────────────────────────────────────────

    /// <summary>Page of the selected fields (selection never spans pages).</summary>
    public PageItemViewModel? SelectionPage { get; private set; }

    /// <summary>/Annots indices of the selected widgets, in selection order.</summary>
    public IReadOnlyList<int> SelectedFields { get; private set; } = [];

    /// <summary>Alignment follows the last selected field instead of the first (remembered across sessions).</summary>
    [ObservableProperty] private bool _alignToLast;

    partial void OnAlignToLastChanged(bool value)
    {
        _settings.Settings.AlignToLastSelected = value;
        _settings.Save();
        OnPropertyChanged(nameof(AlignAnchor));
    }

    /// <summary>The field that alignment and sizing follow: the first or the last selected.</summary>
    public int? AlignAnchor => SelectedFields.Count == 0 ? null : AlignToLast ? SelectedFields[^1] : SelectedFields[0];

    public bool HasFieldSelection => SelectedFields.Count > 0;
    public bool HasMultiFieldSelection => SelectedFields.Count > 1;

    /// <summary>The bytes the selected widgets were listed from (the page's <see cref="PageItemViewModel.FieldsReadFrom"/>
    /// when they were selected); an edit of the selection on another source is refused as stale.</summary>
    private byte[]? _fieldSelectionReadFrom;

    /// <summary>The selection kept when <paramref name="page"/>'s widgets are added to it: none when it is of another page
    /// or of another listing of this one (a selection is of one list).</summary>
    private List<int> KeptSelection(PageItemViewModel page) =>
        ReferenceEquals(page, SelectionPage) && ReferenceEquals(_fieldSelectionReadFrom, page.FieldsReadFrom) ? SelectedFields.ToList() : [];

    /// <summary>What a selection edit gives <see cref="EditFieldsAsync"/> as listed.</summary>
    private byte[] SelectionListed => _fieldSelectionReadFrom ?? NotListed;

    public void SelectField(PageItemViewModel page, int annotIndex, bool toggle)
    {
        var current = KeptSelection(page);
        if (!toggle) current = [annotIndex];
        else if (!current.Remove(annotIndex)) current.Add(annotIndex);
        SetSelection(current.Count > 0 ? page : null, current);
    }

    /// <summary>Selects <paramref name="annotIndices"/> (in page order), replacing the selection or adding to it.</summary>
    public void SelectFields(PageItemViewModel page, IEnumerable<int> annotIndices, bool add)
    {
        var current = add ? KeptSelection(page) : [];
        current.AddRange(annotIndices.Where(i => !current.Contains(i)));
        SetSelection(current.Count > 0 ? page : null, current);
    }

    public void SelectAllFields(PageItemViewModel page) => SelectFields(page, page.Fields.Select(f => f.AnnotIndex), add: false);

    /// <summary>Selects every field of the current page (layout mode).</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private void SelectAllPageFields()
    {
        if (IsFormLayoutMode && (SelectionPage ?? SelectedPage) is { } page) SelectAllFields(page);
    }

    public void ClearFieldSelection()
    {
        if (SelectedFields.Count > 0) SetSelection(null, []);
    }

    private void SetSelection(PageItemViewModel? page, IReadOnlyList<int> fields)
    {
        SelectionPage = page;
        SelectedFields = fields;
        _fieldSelectionReadFrom = page?.FieldsReadFrom;
        OnPropertyChanged(nameof(SelectedFields));
        OnPropertyChanged(nameof(AlignAnchor));
        OnPropertyChanged(nameof(HasFieldSelection));
        OnPropertyChanged(nameof(HasMultiFieldSelection));
        AlignFieldsCommand.NotifyCanExecuteChanged();
        DeleteSelectedFieldsCommand.NotifyCanExecuteChanged();
        MoveTabOrderCommand.NotifyCanExecuteChanged();
        EditFieldPropertiesCommand.NotifyCanExecuteChanged();
    }

    private bool CanAlign(string? mode) => HasMultiFieldSelection;

    /// <summary>Aligns / sizes the selection to its anchor (<see cref="AlignAnchor"/>): left, right, top, bottom,
    /// hcenter, vcenter, width, height, size.</summary>
    [RelayCommand(CanExecute = nameof(CanAlign))]
    private async Task AlignFieldsAsync(string mode)
    {
        if (SelectionPage is not { } page || SelectedFields.Count < 2 || AlignAnchor is not { } anchor) return;
        var byIndex = page.Fields.ToDictionary(f => f.AnnotIndex);
        if (!byIndex.TryGetValue(anchor, out var anchorField)) return;
        var a = anchorField.Rect;
        var rects = new Dictionary<int, PdfRect>();
        foreach (var index in SelectedFields.Where(i => i != anchor))
        {
            if (!byIndex.TryGetValue(index, out var f)) continue;
            var r = f.Rect;
            rects[index] = mode switch
            {
                "left" => PdfRect.FromLTWH(a.Left, r.Top, r.Width, r.Height),
                "right" => PdfRect.FromLTWH(a.Right - r.Width, r.Top, r.Width, r.Height),
                "top" => PdfRect.FromLTWH(r.Left, a.Top, r.Width, r.Height),
                "bottom" => PdfRect.FromLTWH(r.Left, a.Bottom - r.Height, r.Width, r.Height),
                "hcenter" => PdfRect.FromLTWH((a.Left + a.Right - r.Width) / 2, r.Top, r.Width, r.Height),
                "vcenter" => PdfRect.FromLTWH(r.Left, (a.Top + a.Bottom - r.Height) / 2, r.Width, r.Height),
                "width" => PdfRect.FromLTWH(r.Left, r.Top, a.Width, r.Height),
                "height" => PdfRect.FromLTWH(r.Left, r.Top, r.Width, a.Height),
                _ => PdfRect.FromLTWH(r.Left, r.Top, a.Width, a.Height),
            };
        }
        await MoveFieldsAsync(page, rects, SelectionListed);
    }

    [RelayCommand(CanExecute = nameof(HasFieldSelection))]
    private async Task DeleteSelectedFieldsAsync()
    {
        if (SelectionPage is not { } page || SelectedFields.Count == 0) return;
        var indices = SelectedFields.ToList();
        var listed = SelectionListed;
        ClearFieldSelection();
        await EditFieldsAsync(page, src => _forms.DeleteWidgetsAsync(src, page.SourcePageIndex, indices), rebuild: true, listed: listed);
    }

    private bool CanMoveTabOrder(string? direction) => SelectedFields.Count == 1;

    /// <summary>Moves the selected field one step earlier ("up") or later ("down") in the page's tab order.</summary>
    [RelayCommand(CanExecute = nameof(CanMoveTabOrder))]
    private async Task MoveTabOrderAsync(string direction)
    {
        if (SelectionPage is not { } page || SelectedFields.Count != 1) return;
        var order = page.Fields.Select(f => f.AnnotIndex).ToList();
        var at = order.IndexOf(SelectedFields[0]);
        var to = at + (direction == "up" ? -1 : 1);
        if (at < 0 || to < 0 || to >= order.Count) return;
        (order[at], order[to]) = (order[to], order[at]);
        await ReorderAsync(page, order, SelectionListed);
        // Widgets fill the same /Annots slots in the new order, so the moved field now sits in slot number "to".
        if (to < page.Fields.Count) SelectField(page, page.Fields[to].AnnotIndex, toggle: false);
    }

    /// <summary>Sets the tab order of the current page to reading order: rows top to bottom, left to right.</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task SortTabOrderAsync()
    {
        if ((SelectionPage ?? SelectedPage) is not { Fields.Count: > 1 } page) return;
        var rowTolerance = page.Fields.Min(f => f.Rect.Height) / 2;
        var order = page.Fields
            .OrderBy(f => Math.Round(f.Rect.Top / Math.Max(rowTolerance, 0.002)))
            .ThenBy(f => f.Rect.Left)
            .Select(f => f.AnnotIndex).ToList();
        ClearFieldSelection();
        await ReorderAsync(page, order, page.FieldsReadFrom ?? NotListed);
        ShowTabOrder = true;
    }

    private Task ReorderAsync(PageItemViewModel page, List<int> order, byte[] listed) =>
        EditFieldsAsync(page, src => _forms.ReorderWidgetsAsync(src, page.SourcePageIndex, order), rebuild: true, listed: listed);

    /// <summary>Opens the properties of the first selected field (double-click or the panel button). With several
    /// fields selected, what the user changes is applied to all of them — one undo step.</summary>
    [RelayCommand(CanExecute = nameof(HasFieldSelection))]
    private async Task EditFieldPropertiesAsync() => await EditFieldPropertiesCoreAsync();

    private async Task EditFieldPropertiesCoreAsync()
    {
        if (_session is null || SelectionPage is not { } page || SelectedFields.Count == 0 || ShowFieldPropertiesDialog is null) return;
        var index = SelectedFields[0];
        var indices = SelectedFields.ToList();
        var listed = SelectionListed;
        try
        {
            var source = _session.GetSource(page.SourceDocumentId);
            // Selected on another listing: the index may name another widget now.
            if (!ReferenceEquals(source, listed)) { StatusMessage = _loc["Status.EditStale"]; return; }
            var props = await _forms.ReadPropertiesAsync(source, page.SourcePageIndex, index);
            // A calculation belongs to one field: offered only when a single text field is edited.
            IReadOnlyList<string> operands = indices.Count == 1 && props.Type == PdfFormFieldType.Text
                ? await CalculationCandidatesAsync(page.SourceDocumentId, source, props.Name)
                : [];
            if (await ShowFieldPropertiesDialog(props, indices.Count, operands) is not { } edited || edited == props) return;
            if (indices.Count == 1)
            {
                await EditFieldsAsync(page, async src =>
                {
                    var result = await _forms.SetPropertiesAndCalculateAsync(src, page.SourcePageIndex, index, edited);
                    ReportCalculation(result);
                    return result.Pdf;
                }, rebuild: true, listed: listed, keepsIndices: true);
                return;
            }
            await EditFieldsAsync(page, async src =>
            {
                FormCalculationResult? last = null; // each edit recomputes everything: the last pass tells the final state
                foreach (var i in indices)
                {
                    var target = await _forms.ReadPropertiesAsync(src, page.SourcePageIndex, i);
                    last = await _forms.SetPropertiesAndCalculateAsync(src, page.SourcePageIndex, i, ApplyChanges(props, edited, target));
                    src = last.Pdf;
                }
                if (last is not null) ReportCalculation(last);
                return src;
            }, rebuild: true, listed: listed, keepsIndices: true);
        }
        catch (Exception ex)
        {
            StatusMessage = EditErrorText(ex);
        }
    }

    // ── Form data (whole document) ────────────────────────────────────────────

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task ExportFormDataAsync()
    {
        if (_session is null || ChooseAsync is null) return;
        var choice = await ChooseAsync(_loc["FormData.ExportTitle"], ["XFDF", "FDF", "CSV"]);
        if (choice < 0) return;
        var (format, ext) = choice switch { 0 => (FormDataFormat.Xfdf, ".xfdf"), 1 => (FormDataFormat.Fdf, ".fdf"), _ => (FormDataFormat.Csv, ".csv") };
        var baseName = _currentPath is null ? "modulo" : Path.GetFileNameWithoutExtension(_currentPath);
        var path = await _dialogs.SaveFileAsync(baseName + ext, ext, _loc["FormData.FileType"]);
        if (path is null) return;

        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc["Status.Saving"], async ct =>
        {
            var current = await _pageService.BuildFromSessionAsync(_session, ct);
            var data = await _forms.ExportDataAsync(current, format, ct);
            var outcome = await WriteOutputAsync(path, zone, password, OutputKind.NotPdf, data, ct);
            StatusMessage = OutputProtections.Notice(_loc, _loc.Format("Status.Saved", Path.GetFileName(path)), outcome);
        });
    }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task ImportFormDataAsync()
    {
        if (_session is null) return;
        var path = await _dialogs.OpenFileAsync(_loc["FormData.FileType"], "*.xfdf", "*.fdf", "*.csv", "*.txt");
        if (path is null) return;
        var format = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".xfdf" => FormDataFormat.Xfdf, ".fdf" => FormDataFormat.Fdf, _ => FormDataFormat.Csv,
        };
        var data = await File.ReadAllBytesAsync(path);
        await EditAllSourcesAndCalculateAsync(_loc["FormData.Importing"], (src, ct) => _forms.ImportDataAndCalculateAsync(src, data, format, ct));
    }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task ResetFormAsync()
    {
        if (ChooseAsync is not null && await ChooseAsync(_loc["FormData.ResetConfirm"], [_loc["Dialog.Cancel"], _loc["FormData.Reset"]]) != 1) return;
        await EditAllSourcesAndCalculateAsync(_loc["FormData.Resetting"], (src, ct) => _forms.ResetAndCalculateAsync(src, null, ct));
    }

    /// <summary><see cref="EditAllSourcesAsync"/> for an edit that recomputes the calculated fields: what the
    /// recalculations of all sources could not do is reported together.</summary>
    private Task EditAllSourcesAndCalculateAsync(string status, Func<byte[], CancellationToken, Task<FormCalculationResult>> edit)
    {
        var results = new List<FormCalculationResult>();
        return EditAllSourcesAsync(status, async (_, src, ct) =>
        {
            var result = await edit(src, ct);
            results.Add(result);
            ReportCalculation(results); // kept by the busy runner when it is not the busy status
            return result.Pdf;
        });
    }

    /// <summary>Burns field values into the pages: the selected fields, or (after confirmation) all of them.</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task FlattenFieldsAsync()
    {
        if (SelectionPage is { } page && SelectedFields.Count > 0)
        {
            var names = page.Fields.Where(f => SelectedFields.Contains(f.AnnotIndex)).Select(f => f.Name).ToHashSet();
            var listed = SelectionListed;
            ClearFieldSelection();
            await EditFieldsAsync(page, src => _forms.FlattenFieldsAsync(src, names), rebuild: true, listed: listed);
            return;
        }
        if (ChooseAsync is not null && await ChooseAsync(_loc["FormData.FlattenConfirm"], [_loc["Dialog.Cancel"], _loc["FormData.Flatten"]]) != 1) return;
        await EditAllSourcesAsync(_loc["FormData.Flattening"], (_, src, ct) => _forms.FlattenFieldsAsync(src, null, ct));
    }

    /// <summary>Applies <paramref name="edit"/> to every source document as one undo step and refreshes everything.</summary>
    /// <returns>Whether the edit ran to its end and was kept (or changed nothing); false when it was cancelled, failed, was
    /// refused or overtaken by another edit (the status bar then says so) or did not start, and the document is as it
    /// was.</returns>
    /// <param name="after">Run in the same busy operation once the edit is in the document (a check of the
    /// result), so no other edit comes between.</param>
    /// <param name="imagePages">Filled by <paramref name="edit"/>, by source id: the pages of its result that are images
    /// of their page (redaction, IPdfRedactionService's imagePages). Such a page is the old page as shown (its visible
    /// box, turned), upright at 0,0, so a crop pending on it, in the old page's raw coordinates, is moved onto the image
    /// (<see cref="CropOnImage"/>), in the same undo step: it keeps showing the same part of the page.</param>
    private async Task<bool> EditAllSourcesAsync(string status, Func<int, byte[], CancellationToken, Task<byte[]>> edit,
        Func<CancellationToken, Task>? after = null, IReadOnlyDictionary<int, HashSet<int>>? imagePages = null)
    {
        if (_session is not { } session) return false;
        var kept = false;
        await RunBusyAsync(status, async ct =>
        {
            var updates = new List<(int Id, byte[] Read, byte[] Bytes)>();
            foreach (var id in session.Pages.Select(p => p.SourceDocumentId).Distinct().ToList())
            {
                var source = session.GetSource(id);
                var updated = await edit(id, source, ct);
                if (!ReferenceEquals(updated, source)) updates.Add((id, source, updated));
            }
            // The old geometry of the sources with pages made images that have a crop (read before the check below,
            // so nothing comes between it and the update).
            var geometries = new Dictionary<int, IReadOnlyList<SourcePageGeometry>>();
            foreach (var (id, read, _) in updates)
                if (imagePages?.GetValueOrDefault(id) is { Count: > 0 } images &&
                    session.Pages.Any(p => p.SourceDocumentId == id && p.Crop is not null && images.Contains(p.SourcePageIndex)))
                    geometries[id] = await _pageService.GetPageGeometryAsync(read, ct);
            // A field, comment or outline edit (not busy) may have replaced a source meanwhile: all or nothing.
            if (updates.Any(u => !IsCurrentSource(session, u.Id, u.Read))) { StatusMessage = _loc["Status.EditStale"]; return; }
            var crops = new List<(int, PageBox?)>();
            for (var i = 0; i < session.Pages.Count; i++)
                if (session.Pages[i] is { Crop: { } crop } p && geometries.TryGetValue(p.SourceDocumentId, out var geometry) &&
                    imagePages![p.SourceDocumentId].Contains(p.SourcePageIndex) && p.SourcePageIndex < geometry.Count)
                    crops.Add((i, CropOnImage(crop, geometry[p.SourcePageIndex])));
            if (updates.Count == 0)
            {
                kept = true;
                if (after is not null) await after(ct);
                return;
            }
            using (session.BeginTransaction())
            {
                foreach (var (id, _, bytes) in updates) session.UpdateSource(id, bytes);
                if (crops.Count > 0) session.SetCrops(crops);
            }
            kept = true; // in the document: a cancel from here on only stops the refresh
            foreach (var (id, _, _) in updates) RefreshSourceRenders(id);
            foreach (var page in Pages) { page.Thumbnail = null; page.Fields = []; page.FieldsReadFrom = null; }
            await RenderThumbnailsAsync(ct);
            await UpdatePreviewAsync(SelectedPage);
            RaiseCanExecute();
            if (after is not null) await after(ct);
        }, edit: true);
        return kept;
    }

    /// <summary>Widget identity + value (the record would compare <see cref="PdfFormWidget.Options"/> by reference).</summary>
    private sealed class FieldEquality : IEqualityComparer<PdfFormWidget>
    {
        public static readonly FieldEquality Instance = new();
        public bool Equals(PdfFormWidget? a, PdfFormWidget? b) =>
            a is not null && b is not null && a.Name == b.Name && a.AnnotIndex == b.AnnotIndex && a.Rect == b.Rect &&
            a.Type == b.Type && a.Value == b.Value && a.IsRequired == b.IsRequired && a.IsReadOnly == b.IsReadOnly &&
            a.Format == b.Format && a.MaxLength == b.MaxLength && a.IsMultiline == b.IsMultiline && a.Alignment == b.Alignment &&
            a.Calculation == b.Calculation && a.Options.SequenceEqual(b.Options);
        public int GetHashCode(PdfFormWidget w) => HashCode.Combine(w.Name, w.AnnotIndex);
    }
}
