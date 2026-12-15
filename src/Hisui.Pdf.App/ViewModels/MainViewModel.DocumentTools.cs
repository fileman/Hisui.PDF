using System.IO;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>
/// Document-level tools that bring the app closer to Acrobat: export embedded images, edit document
/// properties (metadata), and password-protect / open encrypted PDFs. Dialog-driven tools expose
/// read/apply methods the view calls around its dialog; image export needs only a folder picker.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Set by the view: prompts for a password (e.g. to open an encrypted PDF). Returns null if cancelled.</summary>
    public Func<Task<string?>>? RequestPasswordAsync { get; set; }

    // ── Extract images ──────────────────────────────────────────────────────

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task ExtractImagesAsync()
    {
        if (!HasDocument) return;

        var folder = await _dialogs.PickFolderAsync();
        if (folder is null) return;

        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc["Status.ExtractingImages"], async ct =>
        {
            var current = await _pageService.BuildFromSessionAsync(_session!, ct);
            var images = await _imageExtractor.ExtractImagesAsync(current, pageIndex: null, ct);

            var count = 0;
            var outcome = OutputProtection.AsBefore;
            foreach (var image in images)
            {
                ct.ThrowIfCancellationRequested();
                var ext = image.Format.ToLowerInvariant() switch { "jpeg" => "jpg", "png" => "png", _ => "bin" };
                var file = Path.Combine(folder, $"immagine-p{image.PageIndex + 1:D3}-{++count:D3}.{ext}");
                outcome = await WriteOutputAsync(file, zone, password, OutputKind.NotPdf, image.Bytes, ct);
            }

            StatusMessage = count > 0
                ? OutputProtections.Notice(_loc, _loc.Format("Status.ImagesExtracted", count, folder), outcome)
                : _loc["Status.NoImages"];
        });
    }

    // ── Convert (PDF to Word / text / images) ───────────────────────────────

    /// <summary>Exports the open document: "docx" (Word), "txt" (plain text), "html" (the text as simple HTML, a section
    /// per page) or "png" (one image per page at 150 DPI, into a folder: the command-line export; the app's menu uses the
    /// page-image export with its options).</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    public async Task ConvertAsync(string format)
    {
        if (!HasDocument) return;

        var baseName = Path.GetFileNameWithoutExtension(_currentPath ?? "documento.pdf");
        string? target = format switch
        {
            "docx" => await _dialogs.SaveFileAsync(baseName + ".docx", ".docx", _loc["Picker.WordType"]),
            "txt" => await _dialogs.SaveFileAsync(baseName + ".txt", ".txt", _loc["Picker.TextType"]),
            "html" => await _dialogs.SaveFileAsync(baseName + ".html", ".html", _loc["Picker.HtmlType"]),
            "xlsx" => await _dialogs.SaveFileAsync(baseName + ".xlsx", ".xlsx", _loc["Picker.ExcelType"]),
            "pptx" => await _dialogs.SaveFileAsync(baseName + ".pptx", ".pptx", _loc["Picker.PowerPointType"]),
            "png" => await _dialogs.PickFolderAsync(),
            _ => null,
        };
        if (target is null) return;

        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc["Status.Converting"], async ct =>
        {
            var current = await _pageService.BuildFromSessionAsync(_session!, ct);
            // None of these formats can carry the document's password.
            var outcome = OutputProtection.AsBefore;
            switch (format)
            {
                case "docx":
                    var word = await _wordExporter.ExportAsync(current, new WordExportOptions { Ocr = CurrentOcrOptions() }, ct);
                    outcome = await WriteOutputAsync(target, zone, password, OutputKind.NotPdf, word.Docx, ct);
                    if (word.OcrUnavailableReason is { } reason)
                    {
                        StatusMessage = OutputProtections.Notice(_loc, _loc.Format("Status.OcrUnavailable", reason), outcome);
                        return;
                    }
                    break;
                case "xlsx":
                    outcome = await WriteOutputAsync(target, zone, password, OutputKind.NotPdf, await _office.ExportXlsxAsync(current, ct), ct);
                    break;
                case "pptx":
                    outcome = await WriteOutputAsync(target, zone, password, OutputKind.NotPdf, await _office.ExportPptxAsync(current, 150, ct), ct);
                    break;
                case "txt":
                    var text = await _textExtractor.ExtractTextAsync(current, null, ct);
                    outcome = await WriteOutputAsync(target, zone, password, OutputKind.NotPdf,
                        new System.Text.UTF8Encoding(false).GetBytes(text.Replace("\f", "\r\n\r\n")), ct);
                    break;
                case "html":
                    var html = await _textExporter.ExportHtmlAsync(current,
                        new HtmlExportOptions(baseName, CurrentLanguage, _loc["Export.Html.PageHeading"]), ct);
                    outcome = await WriteOutputAsync(target, zone, password, OutputKind.NotPdf, new System.Text.UTF8Encoding(false).GetBytes(html), ct);
                    break;
                case "png":
                    var count = await _renderer.GetPageCountAsync(current, ct);
                    for (var i = 0; i < count; i++)
                    {
                        var png = await _renderer.RenderPageToPngAsync(current, i, 150, ct);
                        outcome = await WriteOutputAsync(Path.Combine(target, $"{baseName}-p{i + 1:D3}.png"), zone, password, OutputKind.NotPdf, png, ct);
                    }
                    break;
            }
            StatusMessage = OutputProtections.Notice(_loc, _loc.Format("Status.Converted", target), outcome);
        });
    }

    // ── Document properties (metadata) — view shows the dialog around these ───

    public async Task<PdfMetadata?> ReadMetadataAsync()
    {
        if (!HasDocument) return null;
        var current = await _pageService.BuildFromSessionAsync(_session!);
        return await _metadata.ReadAsync(current);
    }

    public async Task ApplyMetadataAsync(PdfMetadata metadata)
    {
        if (!HasDocument) return;

        var path = await _dialogs.SavePdfAsync("documento.pdf");
        if (path is null) return;
        if (await ConfirmOverwriteSignedAsync(path) is not { } lossAccepted) return;

        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc["Status.SavingMetadata"], async ct =>
        {
            var leftOut = new LeftOutContentReport(); // deleted pages
            var current = await _pageService.BuildFromSessionAsync(_session!, ct, leftOut);
            var updated = await _metadata.WriteAsync(current, metadata, ct);
            var outcome = await WriteOutputAsync(path, zone, password, OutputKind.Pdf, updated, ct);
            NoteSignatureLoss(lossAccepted);
            StatusMessage = LeftOutNotice(OutputProtections.Notice(_loc, _loc.Format("Status.Saved", Path.GetFileName(path)), outcome), leftOut);
        });
    }

    // ── Remove password (unlock) ──────────────────────────────────────────────

    /// <summary>True when the open document came from an encrypted file, so "remove password" applies.</summary>
    private bool _openedFromEncrypted;

    /// <summary>Records whether the just-opened document was encrypted and refreshes the unlock command.</summary>
    internal void SetOpenedFromEncrypted(bool value)
    {
        _openedFromEncrypted = value;
        RemovePasswordCommand.NotifyCanExecuteChanged();
    }

    private bool CanRemovePassword => HasDocument && _openedFromEncrypted;

    /// <summary>
    /// Saves an unprotected copy of the open document. The session already holds the decrypted bytes
    /// (<see cref="OpenPathAsync"/> prompts for the password and decrypts on load), so rebuilding it
    /// writes a copy with no encryption — the "remove password" operation.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRemovePassword))]
    private async Task RemovePasswordAsync()
    {
        if (!CanRemovePassword) return;

        var path = await _dialogs.SavePdfAsync("documento-sbloccato.pdf");
        if (path is null) return;
        // Onto the open (encrypted, possibly signed) file itself: the rebuilt copy drops its signatures.
        if (await ConfirmOverwriteSignedAsync(path) is not { } lossAccepted) return;

        var zone = MostRestrictiveSourceZone();
        await RunBusyAsync(_loc["Status.Unlocking"], async ct =>
        {
            var leftOut = new LeftOutContentReport(); // deleted pages
            var current = await _pageService.BuildFromSessionAsync(_session!, ct, leftOut);
            // Without a password: what this command is for.
            await WriteOutputAsync(path, zone, OutputPassword.None, OutputKind.PdfAsChosen, current, ct);
            NoteSignatureLoss(lossAccepted);
            StatusMessage = LeftOutNotice(_loc.Format("Status.Unlocked", Path.GetFileName(path)), leftOut);
        });
    }

    // Password protection with permissions: see MainViewModel.Security.cs.
}
