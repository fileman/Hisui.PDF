using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>What a batch run does to each file.</summary>
public enum BatchAction { Ocr, Compress, PdfA, Word, Excel, PowerPoint, Text }

/// <summary>Files, action and output folder chosen in the batch dialog.</summary>
public sealed record BatchRequest(IReadOnlyList<string> Files, BatchAction Action, string OutputFolder);

/// <summary>OCR language settings and batch processing of many files.</summary>
public partial class MainViewModel
{
    /// <summary>Set by the view: the OCR languages dialog; returns the languages to use (null = cancelled).</summary>
    public Func<IOcrLanguageStore, IReadOnlyList<string>, Task<IReadOnlyList<string>?>>? PromptOcrLanguagesAsync { get; set; }

    /// <summary>Set by the view: files, action and output folder for a batch run (null = cancelled); the dialog starts
    /// with the files passed.</summary>
    public Func<IReadOnlyList<string>, Task<BatchRequest?>>? PromptBatchAsync { get; set; }

    /// <summary>OCR languages in use, e.g. ["ita", "eng"]: only installed ones (falls back to the bundled pair).</summary>
    private IReadOnlyList<string> OcrLanguages
    {
        get
        {
            var installed = _ocrLanguages.List().Where(l => l.Installed).Select(l => l.Code).ToHashSet();
            var chosen = (_settings.Settings.OcrLanguages ?? "ita+eng").Split('+', StringSplitOptions.RemoveEmptyEntries).Where(installed.Contains).ToList();
            return chosen.Count > 0 ? chosen : installed.Intersect(["ita", "eng"]).ToList();
        }
    }

    private OcrOptions CurrentOcrOptions()
    {
        var langs = OcrLanguages;
        return new OcrOptions { Language = string.Join('+', langs), TessDataPath = langs.Count > 0 ? _ocrLanguages.DataPathFor(langs) : null };
    }

    [RelayCommand]
    private async Task ChooseOcrLanguagesAsync()
    {
        if (PromptOcrLanguagesAsync is null || await PromptOcrLanguagesAsync(_ocrLanguages, OcrLanguages) is not { Count: > 0 } chosen) return;
        _settings.Settings.OcrLanguages = string.Join('+', chosen);
        _settings.Save();
        StatusMessage = _loc.Format("Ocr.LanguagesSet", string.Join(", ", chosen));
    }

    /// <summary>Runs one action over many files, writing the results into a folder; a failure skips only that file.</summary>
    [RelayCommand]
    private Task BatchAsync() => BatchFilesAsync([]);

    /// <summary>The batch run with its dialog listing <paramref name="files"/> first (the command line's
    /// <c>--batch</c>).</summary>
    public async Task BatchFilesAsync(IReadOnlyList<string> files)
    {
        if (PromptBatchAsync is null || await PromptBatchAsync(files) is not { Files.Count: > 0 } request) return;
        var report = new StringBuilder();
        var done = 0;
        await RunBusyAsync(_loc["Batch.Running"], async ct =>
        {
            for (var i = 0; i < request.Files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = request.Files[i];
                var name = Path.GetFileNameWithoutExtension(file);
                StatusMessage = _loc.Format("Batch.Progress", i + 1, request.Files.Count, Path.GetFileName(file));
                try
                {
                    var (skip, output, ext, note, _) = await RunBatchFileAsync(request.Action, file, skipRestricted: false, ct);
                    if (skip != BatchFileSkip.None)
                    {
                        report.AppendLine("✖ " + Path.GetFileName(file) + ": " + _loc["Batch.Encrypted"]);
                        continue;
                    }
                    var target = UniquePath(Path.Combine(request.OutputFolder, name + ext));
                    // Not the open document's: each result carries its own input file's Mark of the Web (rebuilt).
                    var zone = await Task.Run(() => ReadZone(file), ct);
                    await WriteReplacingAsync(target, stream => stream.WriteAsync(output, ct).AsTask(), ct, temp => MarkFile(temp, zone));
                    report.AppendLine("✔ " + Path.GetFileName(file) + " → " + Path.GetFileName(target) + (note is null ? "" : "  (" + note + ")"));
                    done++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    report.AppendLine("✖ " + Path.GetFileName(file) + ": " + ex.Message);
                }
            }
        });
        StatusMessage = _loc.Format("Batch.Done", done, request.Files.Count);
        if (ShowReportAsync is not null && report.Length > 0) await ShowReportAsync(_loc["Batch.Title"], report.ToString());
    }

    /// <summary>Why <see cref="RunBatchFileAsync"/> left a file alone.</summary>
    private enum BatchFileSkip { None, Encrypted, Restricted }

    /// <summary>Reads <paramref name="file"/> and runs <paramref name="action"/> on it. Skipped, never prompted: a file
    /// that needs a password (<see cref="BatchFileSkip.Encrypted"/>), and with <paramref name="skipRestricted"/> one
    /// encrypted with permissions only that refuses something (<see cref="BatchFileSkip.Restricted"/>: its result would
    /// have none of its restrictions; a batch run writes it with a note instead). <c>Unchanged</c>: the output is the input as read
    /// (nothing to gain: Compress found no saving, OCR no scanned page).</summary>
    private async Task<(BatchFileSkip Skip, byte[] Output, string Extension, string? Note, bool Unchanged)> RunBatchFileAsync(
        BatchAction action, string file, bool skipRestricted, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(file, ct);
        // One read answers both: RequiresOpenPassword is what IsEncryptedAsync answers.
        var security = await _security.ReadSecurityInfoAsync(bytes, null, ct);
        if (security.RequiresOpenPassword) return (BatchFileSkip.Encrypted, [], "", null, false);
        // Restricted: encrypted and refusing something, or encrypted in a way not read (nothing known to grant all).
        if (skipRestricted && security.IsEncrypted && (!security.Known || security.Permissions != PdfPermissions.All))
            return (BatchFileSkip.Restricted, [], "", null, false);
        // As on open: permissions only, encrypted where PDFsharp does not apply it -> the tools get PDFium's
        // decrypted copy (they would read its content still encrypted), and the result has no restrictions.
        var decrypted = await _security.DecryptPermissionsOnlyAsync(bytes, ct);
        // Encrypted, yet its permissions were not read (PDFsharp saw no /Encrypt): restricted for all we know.
        if (skipRestricted && decrypted is not null && !security.IsEncrypted) return (BatchFileSkip.Restricted, [], "", null, false);
        // Permissions only, encrypted where PDFsharp applies it: it reads the file, but opens it for changes only with
        // the owner password, which Compress, PDF/A and OCR need. They get the copy decrypted with the empty open
        // password (PDFium's, the whole file), and the result has no restrictions either.
        if (decrypted is null && security.IsEncrypted && action is BatchAction.Ocr or BatchAction.Compress or BatchAction.PdfA)
            decrypted = await _security.DecryptAsync(bytes, "", ct);
        var input = decrypted ?? bytes;
        var (output, ext, note) = await RunBatchActionAsync(action, input, bytes.Length, ct);
        if (decrypted is not null) note = note is null ? _loc["Batch.RestrictionsRemoved"] : note + "; " + _loc["Batch.RestrictionsRemoved"];
        return (BatchFileSkip.None, output, ext, note, ReferenceEquals(output, input));
    }

    /// <param name="fileLength">Length of the input file (<paramref name="pdf"/> may be a decrypted copy of it): what
    /// Compress measures its gain against.</param>
    private async Task<(byte[] Output, string Extension, string? Note)> RunBatchActionAsync(BatchAction action, byte[] pdf, long fileLength, CancellationToken ct)
    {
        switch (action)
        {
            case BatchAction.Ocr:
                var scanned = await _ocr.DetectScannedPagesAsync(pdf, ct);
                return scanned.Count == 0
                    ? (pdf, "-ocr.pdf", _loc["Batch.NoScans"])
                    : (await _ocr.MakeSearchableAsync(pdf, CurrentOcrOptions(), ct), "-ocr.pdf", null);
            case BatchAction.Compress:
                var small = await _optimizer.OptimizeAsync(pdf, options: null, ct);
                return small.Length < fileLength ? (small, "-compresso.pdf", $"{100 * small.Length / fileLength}%") : (pdf, "-compresso.pdf", _loc["Batch.NoGain"]);
            case BatchAction.PdfA:
                var (pdfa, report) = await _conformance.ConvertAsync(pdf, PdfProfile.PdfA2b, new ConversionOptions(), ct);
                return (pdfa, "-PDFA2b.pdf", report.Passes ? null : _loc.Format("Batch.PdfAIssues", report.Issues.Count(x => x.Severity == IssueSeverity.Error)));
            case BatchAction.Word:
                var word = await _wordExporter.ExportAsync(pdf, new WordExportOptions { Ocr = CurrentOcrOptions() }, ct);
                return (word.Docx, ".docx", word.OcrUnavailableReason is { } reason ? _loc.Format("Status.OcrUnavailable", reason) : null);
            case BatchAction.Excel:
                return (await _office.ExportXlsxAsync(pdf, ct), ".xlsx", null);
            case BatchAction.PowerPoint:
                return (await _office.ExportPptxAsync(pdf, 150, ct), ".pptx", null);
            default:
                var text = await _textExtractor.ExtractTextAsync(pdf, null, ct);
                return (Encoding.UTF8.GetBytes(text.Replace("\f", "\r\n\r\n")), ".txt", null);
        }
    }

    /// <summary>"name.ext", or "name (2).ext"… when it exists, so a batch never overwrites.</summary>
    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var n = 2; ; n++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}
