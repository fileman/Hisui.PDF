using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.IO;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>What the page-image export dialog starts from: the page count, the current page and the selected pages
/// (1-based, as a range text such as "2-4, 7"; empty when only the current page is selected).</summary>
public sealed record PageImageExportPrompt(int PageCount, int CurrentPage, string Selection);

/// <summary>The page-image export dialog's answer: format, resolution, pages (0-based, in order) and JPEG quality.</summary>
public sealed record PageImageExportChoice(PageImageFormat Format, int Dpi, IReadOnlyList<int> Pages, int JpegQuality);

/// <summary>One row of the attachments panel: an embedded file of one of the document's sources, and its size and date
/// as shown.</summary>
public sealed record AttachmentRow(int SourceId, PdfAttachment Attachment, string Details)
{
    /// <summary>The name cleaned for display (no bidirectional overrides that could disguise a program).</summary>
    public string Name => Attachment.DisplayName;
    public string? Description => string.IsNullOrWhiteSpace(Attachment.Description) ? null : Attachment.Description;
    public bool HasDescription => Description is not null;

    /// <summary>"12 KB", "3.4 MB"; "—" when unknown.</summary>
    public static string SizeText(long? bytes) => bytes switch
    {
        null => "—",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes.Value / 1024.0).ToString("0.#", CultureInfo.CurrentCulture) + " KB",
        < 1024L * 1024 * 1024 => (bytes.Value / (1024.0 * 1024)).ToString("0.#", CultureInfo.CurrentCulture) + " MB",
        _ => (bytes.Value / (1024.0 * 1024 * 1024)).ToString("0.##", CultureInfo.CurrentCulture) + " GB",
    };
}

/// <summary>
/// Create and export: a PDF from image files (new document or pages inserted into this one), pages exported as images,
/// text exported as HTML, and the attachments panel (embedded files: list, add, extract, remove). Every edit is one undo
/// step in the session; long work runs off the UI thread and can be cancelled.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Set by the view: how images become pages (dialog title; null = cancelled).</summary>
    public Func<string, Task<ImageImportOptions?>>? PromptImageImportAsync { get; set; }

    /// <summary>Set by the view: format, resolution and pages of a page-image export (null = cancelled).</summary>
    public Func<PageImageExportPrompt, Task<PageImageExportChoice?>>? PromptPageImageExportAsync { get; set; }

    // ── Images to PDF ────────────────────────────────────────────────────────

    /// <summary>Makes a PDF from image files and shows it as a new unsaved document (in this tab when it is empty).</summary>
    [RelayCommand]
    private async Task CreatePdfFromImagesAsync()
    {
        if (PromptImageImportAsync is null) return;
        var paths = await _dialogs.OpenImagesAsync();
        if (paths.Count == 0) return;
        var options = await PromptImageImportAsync(_loc["Images.Create.Title"]);
        if (options is null) return;

        ImageImportResult? result = null;
        await RunBusyAsync(_loc["Status.ImagesConverting"], async ct => result = await ConvertImagesAsync(paths.Select(ImageInput.FromFile).ToList(), options, ct));
        if (result is null) return;
        // After the busy state ended: an empty tab that is busy is not taken for the new document.
        _windows.OpenUnsaved(result.Pdf, Path.GetFileNameWithoutExtension(paths[0]) + ".pdf");
    }

    /// <summary>Inserts image files as pages where chosen, as one undo step.</summary>
    [RelayCommand(CanExecute = nameof(CanInsertPages))]
    private async Task InsertImagesAsync()
    {
        if (_session is not { } session || PromptImageImportAsync is null || PromptPagePositionAsync is null) return;
        var paths = await _dialogs.OpenImagesAsync();
        if (paths.Count == 0) return;
        var options = await PromptImageImportAsync(_loc["Images.Insert.Title"]);
        if (options is null || !ReferenceEquals(_session, session)) return;
        var after = TargetIndices() is { Count: > 0 } selected ? selected[^1] + 1 : Pages.Count;
        var position = await PromptPagePositionAsync(new PagePositionPrompt(_loc["Images.Insert.Title"], null, 0, Pages.Count, after));
        if (position is null || !ReferenceEquals(_session, session)) return;

        await RunBusyAsync(_loc["Status.ImagesConverting"], async ct =>
        {
            if (await ConvertImagesAsync(paths.Select(ImageInput.FromFile).ToList(), options, ct) is not { } result || !ReferenceEquals(_session, session)) return;
            var at = Math.Clamp(position.InsertBefore, 0, session.Pages.Count);
            session.InsertSource(result.Pdf, result.PageCount, at);
            await ShowInsertedPagesAsync(Enumerable.Range(at, result.PageCount).ToList(), ct);
            StatusMessage = _loc.Format("Status.ImagesInserted", result.PageCount);
        });
    }

    /// <summary>The PDF made from <paramref name="images"/> (decoded and read off the UI thread), or null with the reason
    /// in the status line when an image can't be used.</summary>
    private async Task<ImageImportResult?> ConvertImagesAsync(IReadOnlyList<ImageInput> images, ImageImportOptions options, CancellationToken ct)
    {
        var progress = new Progress<ImageImportProgress>(p =>
        {
            if (IsBusy) StatusMessage = _loc.Format("Status.ImagesProgress", p.File, p.Files, p.Pages);
        });
        try
        {
            return await _imageImporter.CreatePdfAsync(images, options, progress, ct);
        }
        catch (ImageImportException ex)
        {
            StatusMessage = ex.Reason switch
            {
                ImageImportError.Unsupported => _loc.Format("Images.Error.Unsupported", ex.FileName, ex.Detail),
                ImageImportError.Corrupt => _loc.Format("Images.Error.Corrupt", ex.FileName, ex.Detail),
                ImageImportError.TooManyPixels => _loc.Format("Images.Error.TooManyPixels", ex.FileName, ex.Detail),
                ImageImportError.FileTooLarge => _loc.Format("Images.Error.FileTooLarge", ex.FileName, ex.Detail),
                ImageImportError.TooManyPages => _loc.Format("Images.Error.TooManyPages", ex.FileName, ImageImportLimits.MaxPages),
                ImageImportError.JobTooManyPixels => _loc.Format("Images.Error.JobTooManyPixels", ex.FileName),
                _ => _loc.Format("Images.Error.TotalTooLarge", ex.FileName),
            };
            return null;
        }
    }

    /// <summary>Replaces this tab's (empty) content with <paramref name="pdf"/>, made in the app: an unsaved document named
    /// <paramref name="title"/> that Save asks a name for, with recovery copies like any unsaved edit.</summary>
    internal async Task ShowUnsavedAsync(byte[] pdf, string title)
    {
        await RunBusyAsync(_loc["Status.Opening"], async ct =>
        {
            await ShowNewDocumentAsync(pdf, () =>
            {
                SetOpenedFromEncrypted(false);
                _savedVersion = long.MinValue; // nothing of it is on disk: unsaved whatever is undone
                _currentPath = null;
                _recoveredTitle = title; // the name Save As suggests and recovery copies carry
                Title = $"Hisui PDF — {title}";
            }, ct);
            OnPropertyChanged(nameof(HasUnsavedChanges));
            SelectedPage = Pages.FirstOrDefault();
            await RenderThumbnailsAsync(ct);
            StatusMessage = _loc.Format("Status.ImagesCreated", Pages.Count);
        });
    }

    /// <summary>
    /// Explorer's "Combine with Hisui PDF" (#86): opens <paramref name="paths"/>[0] in this (empty) tab, appends the
    /// others in order, and makes the result a new unsaved document, so Save asks for a name instead of writing the
    /// combination over the first file. One path just opens it. A file that is cancelled (password prompt) or fails is
    /// left out, as when files are dropped on the window.
    /// </summary>
    internal async Task CombineFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        await OpenPathAsync(paths[0]);
        if (paths.Count == 1 || _session is not { } session) return;
        for (var i = 1; i < paths.Count && ReferenceEquals(_session, session); i++)
            await AddExistingPathAsync(paths[i]);
        if (!ReferenceEquals(_session, session)) return; // another document replaced it meanwhile

        // No longer the first file: Save asks for a name, the signature bar and the Security view no longer describe it.
        var name = _loc.Format("Combine.Name", Path.GetFileNameWithoutExtension(paths[0]));
        ForgetRecoveryEntry(); // its copy, if any, was recorded as the first file's
        _currentPath = null;
        _openedSecurity = null;
        _recoveredTitle = name; // the name Save As suggests and recovery copies carry
        _savedVersion = long.MinValue; // nothing of it is on disk: unsaved whatever is undone
        ResetSignatureBar();
        Title = $"Hisui PDF — {name}";
        OnPropertyChanged(nameof(HasUnsavedChanges));
        StatusMessage = _loc.Format("Status.Combined", session.SourceCount, Pages.Count); // files left out (cancelled, failed) not counted
    }

    // ── Pages to images ──────────────────────────────────────────────────────

    /// <summary>Exports pages as PNG or JPEG files (one per page, into a folder) or as one multi-page TIFF, rendered as
    /// the document is (crop and rotation applied, no display colours).</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task ExportPageImagesAsync()
    {
        if (_session is not { } session || PromptPageImageExportAsync is null || Pages.Count == 0) return;
        var current = SelectedPage is null ? 1 : Math.Max(1, Pages.IndexOf(SelectedPage) + 1);
        var selected = TargetIndices();
        var selection = selected.Count > 1 ? PageRanges.Format(selected) : "";
        var choice = await PromptPageImageExportAsync(new PageImageExportPrompt(Pages.Count, current, selection));
        if (choice is null || choice.Pages.Count == 0 || !ReferenceEquals(_session, session)) return;

        var baseName = Path.GetFileNameWithoutExtension(SaveAsName);
        var tiff = choice.Format == PageImageFormat.Tiff;
        var target = tiff
            ? await _dialogs.SaveFileAsync(baseName + ".tif", ".tif", _loc["Picker.TiffType"])
            : await _dialogs.PickFolderAsync();
        if (target is null || !ReferenceEquals(_session, session)) return;

        var extension = choice.Format == PageImageFormat.Png ? "png" : "jpg";
        var files = tiff ? new List<string>() : choice.Pages.Select(i => Path.Combine(target, $"{baseName}-p{i + 1:D3}.{extension}")).ToList();
        if (files.Count > 0)
        {
            int existing;
            try { existing = await Task.Run(() => files.Count(File.Exists)); } // a network folder can take seconds
            catch (Exception ex) { StatusMessage = _loc.Format("Status.Error", ex.Message); return; }
            if (existing > 0 && (ChooseAsync is null ||
                await ChooseAsync(_loc.Format("Export.Images.Overwrite", existing, target), [_loc["Export.Images.OverwriteYes"], _loc["Dialog.Cancel"]]) != 0))
                return;
        }

        // Taken here, on the UI thread: the page callback below runs on a pool thread.
        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc["Status.ExportingImages"], async ct =>
        {
            var pdf = await _pageService.BuildFromSessionAsync(session, ct);
            var outcome = OutputProtection.AsBefore;
            try
            {
                if (tiff)
                {
                    var progress = new Progress<int>(done => { if (IsBusy) StatusMessage = _loc.Format("Status.ExportingPage", done, choice.Pages.Count); });
                    outcome = await WriteOutputAsync(target, zone, password, OutputKind.NotPdf,
                        stream => _pageImageExporter.WriteTiffAsync(pdf, choice.Pages, choice.Dpi, stream, progress, ct), ct);
                }
                else
                {
                    // Every page's size is checked before the first file is written.
                    var progress = new Progress<int>(done => { if (IsBusy) StatusMessage = _loc.Format("Status.ExportingPage", done, choice.Pages.Count); });
                    await _pageImageExporter.WritePagesAsync(pdf, choice.Pages, choice.Format, choice.Dpi, choice.JpegQuality, async (k, image) =>
                    {
                        outcome = await WriteOutputAsync(files[k], zone, password, OutputKind.NotPdf, image, ct);
                        ((IProgress<int>)progress).Report(k + 1);
                    }, ct);
                }
            }
            catch (PageTooLargeException ex)
            {
                StatusMessage = _loc.Format("Export.Images.TooLarge", ex.PageIndex + 1, ex.Dpi);
                return;
            }
            StatusMessage = OutputProtections.Notice(_loc, _loc.Format("Status.PagesExported", choice.Pages.Count, target), outcome);
        });
    }

    /// <summary>Writes <paramref name="path"/> through a temporary file beside it (<see cref="ReplacingFile"/>), off the UI
    /// thread: a failure or a cancel leaves neither a partial file nor a damaged earlier one, and an error names
    /// <paramref name="path"/>. <paramref name="beforeMove"/> sees the complete temporary file before it takes the final
    /// name (on a pool thread: it must not touch the view model's state).</summary>
    private static Task WriteReplacingAsync(string path, Func<Stream, Task> write, CancellationToken ct, Action<string>? beforeMove = null) =>
        Task.Run(() => ReplacingFile.WriteAsync(path, write, beforeMove, ct), ct);

    // ── Attachments ──────────────────────────────────────────────────────────

    /// <summary>Files embedded in the document (attachments panel), source by source in page order.</summary>
    [ObservableProperty] private IReadOnlyList<AttachmentRow> _attachmentRows = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExtractAttachmentCommand), nameof(RemoveAttachmentCommand))]
    private AttachmentRow? _selectedAttachment;

    public bool IsAttachmentsPanel => IsToolPanelOpen && RibbonTab == RibbonTab.Attachments;

    private PdfDocumentSession? _attachmentsSession;
    private long _attachmentsVersion = -1;
    private CancellationTokenSource? _attachmentsCts; // the read in progress; a newer one cancels it

    private bool HasSelectedAttachment => SelectedAttachment is not null && _session is not null;

    /// <summary>Re-reads the attachments when the panel shows and the document changed since the last read. Reading never
    /// changes a source, so an untouched (signed) file stays byte for byte what was opened.</summary>
    private async Task RefreshAttachmentsAsync()
    {
        if (_session is not { } session)
        {
            AttachmentRows = [];
            SelectedAttachment = null;
            return;
        }
        if (!ReferenceEquals(_attachmentsSession, session) && (AttachmentRows.Count > 0 || SelectedAttachment is not null))
        {
            // Another document: the rows were of the one before (their source ids mean nothing here), even when its own
            // read fails or waits for the panel.
            AttachmentRows = [];
            SelectedAttachment = null;
        }
        if (!IsAttachmentsPanel || (ReferenceEquals(_attachmentsSession, session) && _attachmentsVersion == session.Version)) return;
        var version = session.Version;
        _attachmentsSession = session;
        _attachmentsVersion = version;
        _attachmentsCts?.Cancel();
        var cts = _attachmentsCts = new CancellationTokenSource();
        try
        {
            var rows = new List<AttachmentRow>();
            // Only sources that still have pages: the others are not part of what is saved.
            foreach (var id in session.Pages.Select(p => p.SourceDocumentId).Distinct().ToList())
                foreach (var attachment in await _attachments.ListAsync(session.GetSource(id), cts.Token))
                    rows.Add(new AttachmentRow(id, attachment, AttachmentDetails(attachment)));
            if (cts.IsCancellationRequested || !ReferenceEquals(_session, session) || session.Version != version) return; // a newer read follows
            var keep = SelectedAttachment;
            AttachmentRows = rows;
            SelectedAttachment = keep is null ? null
                : rows.FirstOrDefault(r => r.SourceId == keep.SourceId && r.Attachment.Key == keep.Attachment.Key);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_attachmentsSession, session) && _attachmentsVersion == version) _attachmentsVersion = -1; // read again next time
            StatusMessage = _loc.Format("Status.Error", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_attachmentsCts, cts)) _attachmentsCts = null;
            cts.Dispose();
        }
    }

    /// <summary>"12 KB · 03/05/2026 10:12"; a size read from the stored (maybe compressed) data says so.</summary>
    private string AttachmentDetails(PdfAttachment attachment)
    {
        var size = AttachmentRow.SizeText(attachment.Size);
        if (attachment.SizeIsStored && attachment.Size is not null) size = _loc.Format("Attachments.StoredSize", size);
        return attachment.Modified is { } m ? $"{size} · {m.LocalDateTime:g}" : size;
    }

    /// <summary>Embeds a file in the document (its first page's source), as one undo step.</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task AddAttachmentAsync()
    {
        if (_session is not { } session || session.Pages.Count == 0) return;
        var path = await _dialogs.OpenFileAsync(_loc["Picker.AllFiles"], "*");
        if (path is null || !ReferenceEquals(_session, session) || session.Pages.Count == 0) return;
        var sourceId = session.Pages[0].SourceDocumentId;
        var name = Path.GetFileName(path);

        await RunBusyAsync(_loc.Format("Status.AttachmentAdding", name), async ct =>
        {
            var (content, modified, length, zone) = await Task.Run<(byte[]? Content, DateTimeOffset? Modified, long Length, int? Zone)>(() =>
            {
                var info = new FileInfo(path);
                if (info.Length > IPdfAttachmentService.MaxFileBytes) return (null, null, info.Length, null);
                return (File.ReadAllBytes(path), new DateTimeOffset(info.LastWriteTimeUtc), info.Length, ReadZone(path));
            }, ct);
            if (content is null)
            {
                StatusMessage = _loc.Format("Attachments.TooLarge", name, IPdfAttachmentService.MaxFileBytes / (1024 * 1024));
                return;
            }
            if (await EditAttachmentsAsync(session, sourceId, src => _attachments.AddAsync(src, name, content, null, modified, ct)))
            {
                // A downloaded file attached keeps its mark when it is saved out again.
                if (zone is not null && ReferenceEquals(_session, session))
                    _sourceZones[sourceId] = ZoneIdentifier.MostRestrictive([ZoneOfSource(sourceId), zone]);
                StatusMessage = _loc.Format("Status.AttachmentAdded", AttachmentNames.SafeFileName(name), AttachmentRow.SizeText(length));
            }
            else
            {
                StatusMessage = _loc["Attachments.Changed"];
            }
        }, edit: true);
    }

    /// <summary>Removes the selected attachment, as one undo step.</summary>
    [RelayCommand(CanExecute = nameof(HasSelectedAttachment))]
    private async Task RemoveAttachmentAsync()
    {
        if (_session is not { } session || SelectedAttachment is not { } row) return;
        await RunBusyAsync(_loc["Status.AttachmentRemoving"], async ct =>
        {
            if (await EditAttachmentsAsync(session, row.SourceId, src => _attachments.RemoveAsync(src, row.Attachment, ct)))
            {
                SelectedAttachment = null;
                StatusMessage = _loc.Format("Status.AttachmentRemoved", row.Name);
            }
            else
            {
                StatusMessage = _loc["Attachments.Changed"];
            }
        }, edit: true);
    }

    /// <summary>
    /// Saves the selected attachment's content to a file the user names (suggested: the attachment's name reduced to a
    /// safe file name, never a path). Executable types ask for an explicit confirmation first; the file is never opened
    /// or run. The content goes to the chosen file only (through a temporary file beside it), which gets the document's
    /// Mark of the Web (see <see cref="WriteOutputAsync(string, int?, OutputPassword, OutputKind, Func{Stream, Task}, CancellationToken)"/>), so a file out of
    /// a downloaded PDF counts as downloaded, also after that PDF was saved or merged into another.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasSelectedAttachment))]
    private async Task ExtractAttachmentAsync()
    {
        if (_session is not { } session || SelectedAttachment is not { } row) return;
        var safeName = row.Name; // already the safe display name
        var executable = AttachmentNames.IsExecutable(safeName);
        if (executable && !await ConfirmExecutableAsync(safeName)) return;
        var extension = Path.GetExtension(safeName);
        var typeName = extension.Length > 1 ? _loc.Format("Picker.ExtensionType", extension[1..].ToUpperInvariant()) : _loc["Picker.AllFiles"];
        var path = await _dialogs.SaveFileAsync(safeName, extension, typeName);
        if (path is null) return;
        // Renamed to a program type in the save dialog: same warning.
        if (!executable && AttachmentNames.IsExecutable(path) && !await ConfirmExecutableAsync(Path.GetFileName(path))) return;
        if (!ReferenceEquals(_session, session)) return;
        byte[] source;
        try { source = session.GetSource(row.SourceId); }
        catch (Exception ex) { StatusMessage = _loc.Format("Status.Error", ex.Message); return; }

        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc.Format("Status.AttachmentExtracting", safeName), async ct =>
        {
            long written = 0;
            // The embedded file as it is, byte for byte (a PDF among them too): not encrypted here.
            var outcome = await WriteOutputAsync(path, zone, password, OutputKind.Attachment,
                async stream => written = await _attachments.ExtractAsync(source, row.Attachment, stream, ct), ct);
            StatusMessage = OutputProtections.Notice(_loc,
                _loc.Format("Status.AttachmentExtracted", Path.GetFileName(path), AttachmentRow.SizeText(written)), outcome);
        });
    }

    // ── Mark of the Web ──────────────────────────────────────────────────────

    /// <summary>The Mark of the Web (zone number) read with a file, or null for none (a value of its own: "no zone" is
    /// known, not unknown).</summary>
    private readonly record struct SourceZone(int? Zone);

    /// <summary>Zone of the file each source was read from (null: it had none), read once when it was opened, inserted or
    /// (for a recovered document) found again; sources not read from a file (made in the app) are not in it: unknown.</summary>
    private readonly Dictionary<int, int?> _sourceZones = [];

    /// <summary>The source a new document (opened, restored, made in the app) starts with.</summary>
    private int _firstSourceId;

    /// <summary>The zone of source <paramref name="sourceId"/>'s file; when unknown, the most restrictive of the
    /// document's sources (a copy of pages carries what they came with).</summary>
    private int? ZoneOfSource(int sourceId) =>
        _sourceZones.TryGetValue(sourceId, out var zone) ? zone : MostRestrictiveSourceZone();

    /// <summary>The zone every file made from the document gets: the most restrictive of its sources'. UI thread only
    /// (the table changes there): a command takes it before its work starts and hands the value on.</summary>
    private int? MostRestrictiveSourceZone() => ZoneIdentifier.MostRestrictive(_sourceZones.Values);

    /// <summary>
    /// Writes a file made from the document's content (a PDF, an export, a rendering, an extracted attachment) through
    /// <see cref="WriteReplacingAsync"/>: the temporary file gets the Mark of the Web <paramref name="zone"/> (the
    /// document's <see cref="MostRestrictiveSourceZone"/>, taken by the command on the UI thread before its work started;
    /// rebuilt: no source URL travels) before it takes the final name, off the UI thread, best-effort. A PDF
    /// (<paramref name="kind"/> <see cref="OutputKind.Pdf"/>) whose content came from files with one open password
    /// (<paramref name="password"/>, the document's <see cref="DocumentOutputPassword"/> taken with the zone) is encrypted
    /// with it in memory first: no unprotected copy reaches the disk, not even the temporary file. The answer says how the
    /// file was protected, for the status line (<see cref="OutputProtections.Notice"/>). Every file a command writes from
    /// the document goes through here. Reads no view-model state: callable from a callback on any thread.
    /// </summary>
    private async Task<OutputProtection> WriteOutputAsync(string path, int? zone, OutputPassword password, OutputKind kind,
        Func<Stream, Task> write, CancellationToken ct)
    {
        var outcome = OutputProtections.Of(password, kind);
        if (outcome != OutputProtection.Protected)
        {
            await WriteReplacingAsync(path, write, ct, temp => MarkFile(temp, zone));
            return outcome;
        }
        byte[] plain;
        using (var buffer = new MemoryStream())
        {
            await Task.Run(() => write(buffer), ct);
            plain = buffer.ToArray();
        }
        return await WriteOutputAsync(path, zone, password, kind, plain, ct);
    }

    private async Task<OutputProtection> WriteOutputAsync(string path, int? zone, OutputPassword password, OutputKind kind,
        byte[] data, CancellationToken ct)
    {
        var outcome = OutputProtections.Of(password, kind);
        if (outcome == OutputProtection.Protected)
            data = await _security.EncryptWithSourcePasswordAsync(data, password.Password!, ct);
        await WriteReplacingAsync(path, stream => stream.WriteAsync(data, ct).AsTask(), ct, temp => MarkFile(temp, zone));
        return outcome;
    }

    // ── Password of the files written ────────────────────────────────────────

    /// <summary>
    /// The open password of each file the document's content was read from (opened, added, inserted, replacing pages),
    /// by source; null for a file that needed none (permissions only included). Sources made in the app (blank pages,
    /// images, copies of pages) are not in it. Kept while that content is the document's, for the files written from it
    /// (<see cref="WriteOutputAsync(string, int?, OutputPassword, OutputKind, byte[], CancellationToken)"/>), so the user
    /// does not type it again. Memory only (never in settings, recovery copies, the recent list, the log or a temporary
    /// file name); cleared when another document replaces this one (<see cref="ShowNewDocumentAsync"/>) and when the tab
    /// closes.
    /// </summary>
    private readonly Dictionary<int, SourcePassword?> _sourcePasswords = [];

    /// <summary>What the PDFs written from the document are protected with (see <see cref="OutputPassword.Of"/>). UI thread
    /// only (the table changes there): a command takes it with the zone, before its work starts.</summary>
    private OutputPassword DocumentOutputPassword() => OutputPassword.Of(DocumentFilePasswords());

    /// <summary>The <see cref="_sourcePasswords"/> that count for what the document is now: a file's password always, also
    /// once its pages are deleted or its insertion undone (pages copied from it are new sources that keep its content); a
    /// file without one only while it still has pages (else content that now comes from protected files alone would be
    /// written unprotected).</summary>
    private List<SourcePassword?> DocumentFilePasswords()
    {
        var withPages = _session is { } session ? session.Pages.Select(p => p.SourceDocumentId).ToHashSet() : [];
        return _sourcePasswords.Where(e => e.Value is not null || withPages.Contains(e.Key)).Select(e => e.Value).ToList();
    }

    /// <summary>The zone of <paramref name="path"/> (Windows only; blocking I/O). A failure is logged and taken as none:
    /// reading it never fails an open.</summary>
    private int? ReadZone(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return ZoneIdentifier.Read(path); }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Reading the zone of {Path} failed", path);
            return null;
        }
    }

    /// <summary>Gives <paramref name="file"/> the zone stream for <paramref name="zone"/> (Windows only; nothing when null).
    /// A failure is logged, never fatal: the file is complete either way.</summary>
    private void MarkFile(string file, int? zone)
    {
        if (zone is null || !OperatingSystem.IsWindows()) return;
        try { ZoneIdentifier.Write(file, zone.Value); }
        catch (Exception ex) { _log.LogWarning(ex, "Marking {File} with a zone failed", file); }
    }

    /// <summary>The status text for an attachment that can't be decoded or copied.</summary>
    private string AttachmentErrorText(AttachmentException ex) => ex.Reason switch
    {
        AttachmentError.UnsupportedEncoding => _loc.Format("Attachments.Error.Unsupported", ex.FileName),
        AttachmentError.TooLarge => _loc.Format("Attachments.Error.TooLarge", ex.FileName, ex.LimitMegabytes),
        AttachmentError.NoContent => _loc.Format("Attachments.Error.NoContent", ex.FileName),
        _ => _loc.Format("Attachments.Error.TotalTooLarge", ex.LimitMegabytes),
    };

    private async Task<bool> ConfirmExecutableAsync(string name) =>
        ChooseAsync is not null &&
        await ChooseAsync(_loc.Format("Attachments.ExecutableWarning", name), [_loc["Attachments.ExtractAnyway"], _loc["Dialog.Cancel"]]) == 0;

    /// <summary>Replaces source <paramref name="sourceId"/> with <paramref name="edit"/>'s result as one undo step, in turn
    /// with field and comment edits. False (nothing recorded) when the document or that source changed meanwhile; errors and
    /// cancellation go to the caller.</summary>
    private async Task<bool> EditAttachmentsAsync(PdfDocumentSession session, int sourceId, Func<byte[], Task<byte[]>> edit)
    {
        await _fieldGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(_session, session)) return false;
            var before = session.GetSource(sourceId);
            var after = await edit(before);
            if (!ReferenceEquals(_session, session) || !ReferenceEquals(session.GetSource(sourceId), before)) return false;
            session.UpdateSource(sourceId, after);
            RefreshSourceRenders(sourceId);
        }
        finally
        {
            _fieldGate.Release();
        }
        await RenderThumbnailsAsync();
        await UpdatePreviewAsync(SelectedPage);
        RaiseCanExecute(); // undo stack changed; also re-reads the panel
        return true;
    }

    /// <summary>The panel's commands and contents follow the document.</summary>
    private void RaiseCreateExportCanExecute()
    {
        InsertImagesCommand.NotifyCanExecuteChanged();
        ExportPageImagesCommand.NotifyCanExecuteChanged();
        AddAttachmentCommand.NotifyCanExecuteChanged();
        ExtractAttachmentCommand.NotifyCanExecuteChanged();
        RemoveAttachmentCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsAttachmentsPanel));
        _ = RefreshAttachmentsAsync(); // no-op unless the panel shows and the document changed
    }
}
