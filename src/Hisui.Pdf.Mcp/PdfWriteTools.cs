using System.ComponentModel;
using System.Text;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Hisui.Pdf.Mcp;

/// <summary>
/// Tools that make a new file from a PDF. The input is never changed and an existing file is never replaced:
/// every result goes to a path that does not exist yet.
/// </summary>
[McpServerToolType]
public sealed class PdfWriteTools(
    PdfFiles files,
    McpHostOptions host,
    IPdfPageService pageService,
    IPdfTextExtractor text,
    IPdfMetadataService metadata,
    IPdfCommentService comments,
    IPdfFormService forms,
    IPdfOptimizer optimizer,
    IPdfOcrService ocr,
    IPdfWordExporter word,
    IPdfTextExporter html,
    IPdfPageImageExporter images)
{
    private const string PathHelp = "Absolute path of the PDF file to read (it is not changed).";
    private const string OutputHelp = "Absolute path of the new PDF to write. It must not exist yet.";

    [McpServerTool(Name = "pdf_merge", Title = "PDF: merge files", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Joins several PDF files into one new PDF, in the order given.")]
    public Task<string> Merge(
        [Description("Absolute paths of the PDF files, in order (at least two).")] string[] inputs,
        [Description(OutputHelp)] string output,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        if (inputs is not { Length: >= 2 }) throw new McpException("Give at least two files in 'inputs'.");
        var target = PdfFiles.NewOutput(output, "output", ".pdf");
        var documents = new List<byte[]>(inputs.Length);
        foreach (var input in inputs) documents.Add(await files.ReadAsync(input, forEdit: true, ct));
        var merged = await pageService.MergeAsync(documents, ct);
        await PdfFiles.WriteNewAsync(target, merged, ct);
        return PdfFiles.ToJson(new { output = target, pageCount = await pageService.GetPageCountAsync(merged, ct) });
    });

    [McpServerTool(Name = "pdf_extract_pages", Title = "PDF: extract pages", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Writes a new PDF with only the pages listed, in the order listed (so it also reorders or drops pages).")]
    public Task<string> ExtractPages(
        [Description(PathHelp)] string path,
        [Description("Pages to keep, 1-based, in the wanted order, e.g. \"3, 1-2\".")] string pages,
        [Description(OutputHelp)] string output,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var target = PdfFiles.NewOutput(output, "output", ".pdf");
        var pdf = await files.ReadAsync(path, forEdit: true, ct);
        if (string.IsNullOrWhiteSpace(pages)) throw new McpException("'pages' is required.");
        var indices = PdfFiles.Pages(pages, await pageService.GetPageCountAsync(pdf, ct));
        var result = await pageService.ExtractPagesAsync(pdf, indices, ct);
        await PdfFiles.WriteNewAsync(target, result, ct);
        return PdfFiles.ToJson(new { output = target, pageCount = indices.Count });
    });

    [McpServerTool(Name = "pdf_split", Title = "PDF: split into files", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Splits a PDF into several new files of a fixed number of pages each, written to a folder as <name>_001.pdf, <name>_002.pdf, ...")]
    public Task<string> Split(
        [Description(PathHelp)] string path,
        [Description("Pages in each new file (1 = one file per page).")] int pages_per_file,
        [Description("Absolute path of an existing folder for the new files.")] string output_directory,
        [Description("Name the new files start with. Default: the input file's name.")] string? base_name = null,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        if (pages_per_file < 1) throw new McpException("'pages_per_file' must be 1 or more.");
        var folder = ExistingFolder(output_directory);
        var pdf = await files.ReadAsync(path, forEdit: true, ct);
        var count = await pageService.GetPageCountAsync(pdf, ct);
        var parts = (count + pages_per_file - 1) / pages_per_file;
        if (parts > 2_000) throw new McpException($"That would make {parts} files; choose more pages per file.");

        var stem = SafeName(base_name, path);
        var targets = Enumerable.Range(1, parts).Select(n => PdfFiles.NewOutput(Path.Combine(folder, $"{stem}_{n:000}.pdf"), "output_directory", ".pdf")).ToList();
        var chunks = await pageService.SplitEveryAsync(pdf, pages_per_file, ct);
        for (var i = 0; i < chunks.Count; i++) await PdfFiles.WriteNewAsync(targets[i], chunks[i], ct);
        return PdfFiles.ToJson(new { files = targets.Take(chunks.Count) });
    });

    [McpServerTool(Name = "pdf_rotate_pages", Title = "PDF: rotate pages", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Writes a new PDF with pages turned clockwise by 90, 180 or 270 degrees.")]
    public Task<string> RotatePages(
        [Description(PathHelp)] string path,
        [Description("Clockwise turn: 90, 180 or 270.")] int degrees,
        [Description(OutputHelp)] string output,
        [Description("Pages to turn, 1-based, e.g. \"1-3, 5\". Omit for every page.")] string? pages = null,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        if (degrees is not (90 or 180 or 270)) throw new McpException("'degrees' must be 90, 180 or 270.");
        var target = PdfFiles.NewOutput(output, "output", ".pdf");
        var pdf = await files.ReadAsync(path, forEdit: true, ct);
        var (count, labels) = await pageService.ReadPageCountAndLabelsAsync(pdf, ct);
        var indices = PdfFiles.Pages(pages, count);

        var session = new PdfDocumentSession();
        var source = session.AddSource(pdf, count);
        session.SetInitialPageLabels(source, labels);
        foreach (var index in indices) session.Rotate(index, (PageRotation)degrees);
        var result = await pageService.BuildFromSessionAsync(session, ct);
        await PdfFiles.WriteNewAsync(target, result, ct);
        return PdfFiles.ToJson(new { output = target, rotatedPages = PageRanges.Format(indices) });
    });

    [McpServerTool(Name = "pdf_fill_form", Title = "PDF: fill form fields", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Fills interactive form fields and writes the result as a new PDF. Get the field names and choices from pdf_read_form_fields first. Check boxes take \"true\"/\"false\"; radio groups and lists take one of their options. Calculated fields are recomputed.")]
    public Task<string> FillForm(
        [Description(PathHelp)] string path,
        [Description("Field values by full field name, e.g. {\"Name\": \"Ada\", \"Accept\": \"true\"}. Fields left out keep their value.")] Dictionary<string, string> values,
        [Description(OutputHelp)] string output,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        if (values is not { Count: > 0 }) throw new McpException("'values' is empty.");
        var target = PdfFiles.NewOutput(output, "output", ".pdf");
        var pdf = await files.ReadAsync(path, forEdit: true, ct);

        var fields = await forms.ReadFieldsAsync(pdf, ct);
        if (fields.Count == 0) throw new McpException("The document has no form fields.");
        var known = fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var unknown = values.Keys.Where(name => !known.ContainsKey(name)).ToList();
        if (unknown.Count > 0)
            throw new McpException($"No such field(s): {string.Join(", ", unknown)}. Read the names with pdf_read_form_fields.");
        var readOnly = values.Keys.Where(name => known[name].IsReadOnly || known[name].Type == PdfFormFieldType.Signature).ToList();
        if (readOnly.Count > 0)
            throw new McpException($"Read-only or signature field(s), not filled: {string.Join(", ", readOnly)}.");

        var result = await forms.FillAndCalculateAsync(pdf, values, ct);
        await PdfFiles.WriteNewAsync(target, result.Pdf, ct);
        return PdfFiles.ToJson(new
        {
            output = target,
            filled = values.Count,
            recalculated = result.Updated,
            notCalculated = result.Overflowed.Concat(result.Unresolved).Concat(result.Locked).Distinct().ToList() is { Count: > 0 } skipped ? skipped : null,
        });
    });

    [McpServerTool(Name = "pdf_set_metadata", Title = "PDF: set properties", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Writes a new PDF with changed document properties (title, author, subject, keywords). Properties left out keep their value.")]
    public Task<string> SetMetadata(
        [Description(PathHelp)] string path,
        [Description(OutputHelp)] string output,
        string? title = null,
        string? author = null,
        string? subject = null,
        string? keywords = null,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        if (title is null && author is null && subject is null && keywords is null) throw new McpException("Give at least one property to change.");
        var target = PdfFiles.NewOutput(output, "output", ".pdf");
        var pdf = await files.ReadAsync(path, forEdit: true, ct);
        var result = await metadata.WriteAsync(pdf, new PdfMetadata { Title = title, Author = author, Subject = subject, Keywords = keywords }, ct);
        await PdfFiles.WriteNewAsync(target, result, ct);
        return PdfFiles.ToJson(new { output = target });
    });

    [McpServerTool(Name = "pdf_add_comment", Title = "PDF: add a comment", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Adds a sticky-note comment to a page and writes the result as a new PDF. The note is a real comment other PDF readers list and reply to; the page content is not changed. With anchor_text the note is placed beside that text; otherwise at the top left of the page.")]
    public Task<string> AddComment(
        [Description(PathHelp)] string path,
        [Description("Page number, 1-based.")] int page,
        [Description("The comment's text.")] string comment,
        [Description(OutputHelp)] string output,
        [Description("Text on that page to put the note beside (first match).")] string? anchor_text = null,
        [Description("Author shown on the comment (default \"AI assistant\").")] string author = "AI assistant",
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(comment)) throw new McpException("'comment' is empty.");
        var target = PdfFiles.NewOutput(output, "output", ".pdf");
        var pdf = await files.ReadAsync(path, forEdit: true, ct);
        try
        {
            var index = PdfFiles.Page(page, await pageService.GetPageCountAsync(pdf, ct));
            var at = new PdfRect(0.06, 0.05, 0.06, 0.05); // no size: the icon's top-left corner
            var anchored = false;
            if (!string.IsNullOrWhiteSpace(anchor_text))
            {
                var match = (await text.SearchAsync(pdf, anchor_text, ct: ct)).FirstOrDefault(m => m.PageIndex == index && m.Boxes.Count > 0)
                    ?? throw new McpException($"\"{anchor_text}\" was not found on page {page}. Check the page's text with pdf_read_text, or leave anchor_text out.");
                at = match.Boxes[0];
                anchored = true;
            }
            var result = await comments.AddCommentAsync(pdf, index, at, comment, string.IsNullOrWhiteSpace(author) ? "AI assistant" : author, ct);
            await PdfFiles.WriteNewAsync(target, result, ct);
            return PdfFiles.ToJson(new { output = target, page, placed = anchored ? "beside the anchor text" : "top left of the page" });
        }
        finally { files.Release(pdf); }
    });

    [McpServerTool(Name = "pdf_compress", Title = "PDF: reduce file size", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Writes a smaller copy of a PDF by recompressing and downscaling its images (the gain is large on scans, small on text-only files). Text and structure are kept.")]
    public Task<string> Compress(
        [Description(PathHelp)] string path,
        [Description(OutputHelp)] string output,
        [Description("JPEG quality 1-100 (default 60; lower is smaller).")] int jpeg_quality = 60,
        [Description("Images with a longer side above this many pixels are scaled down to it (default 1400; 0 = never scale).")] int max_image_edge = 1400,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var target = PdfFiles.NewOutput(output, "output", ".pdf");
        var pdf = await files.ReadAsync(path, forEdit: true, ct);
        var result = await optimizer.OptimizeAsync(pdf, new CompressionOptions
        {
            JpegQuality = Math.Clamp(jpeg_quality, 1, 100),
            MaxImageEdge = Math.Max(0, max_image_edge),
        }, ct);
        await PdfFiles.WriteNewAsync(target, result, ct);
        return PdfFiles.ToJson(new
        {
            output = target,
            originalBytes = pdf.LongLength,
            newBytes = result.LongLength,
            savedPercent = pdf.Length == 0 ? 0 : Math.Round(100.0 * (pdf.Length - result.Length) / pdf.Length, 1),
        });
    });

    [McpServerTool(Name = "pdf_ocr", Title = "PDF: recognize scanned text (OCR)", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Recognizes the text of scanned pages and writes a searchable copy of the PDF: the pages look the same, with an invisible text layer that pdf_read_text and pdf_search can then read. Pages that already have text are left alone. Slow on long documents.")]
    public Task<string> Ocr(
        [Description(PathHelp)] string path,
        [Description(OutputHelp)] string output,
        [Description("Languages of the text as Tesseract codes joined with '+', e.g. \"ita+eng\". Default: the languages chosen in the app.")] string? languages = null,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var target = PdfFiles.NewOutput(output, "output", ".pdf");
        var pdf = await files.ReadAsync(path, forEdit: true, ct);
        var options = OcrOptionsFor(languages);
        var scanned = await ocr.DetectScannedPagesAsync(pdf, ct);
        if (scanned.Count == 0) throw new McpException("No scanned pages found: every page with an image already has text. Nothing was written.");
        var result = await ocr.MakeSearchableAsync(pdf, options, ct);
        await PdfFiles.WriteNewAsync(target, result, ct);
        return PdfFiles.ToJson(new { output = target, recognizedPages = PageRanges.Format(scanned), languages = options.Language });
    });

    [McpServerTool(Name = "pdf_convert", Title = "PDF: convert to Word, HTML or text", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Converts a PDF to a new Word document (.docx, layout approximated, scanned pages through OCR), a simple HTML page (.html, text only) or a plain text file (.txt). The format follows the extension of 'output'.")]
    public Task<string> Convert(
        [Description(PathHelp)] string path,
        [Description("Absolute path of the new file, ending in .docx, .html or .txt. It must not exist yet.")] string output,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var target = PdfFiles.NewOutput(output, "output", ".docx", ".html", ".txt");
        var pdf = await files.ReadAsync(path, forEdit: false, ct);
        try
        {
            string? note = null;
            byte[] bytes;
            switch (Path.GetExtension(target).ToLowerInvariant())
            {
                case ".docx":
                    var exported = await word.ExportAsync(pdf, new WordExportOptions { Ocr = OcrOptionsFor(null, strict: false) }, ct);
                    bytes = exported.Docx;
                    note = exported.OcrUnavailableReason is { } reason ? "Scanned pages were kept as images, OCR not available: " + reason
                        : exported.OcrPages.Count > 0 ? "Scanned pages rebuilt with OCR: " + PageRanges.Format(exported.OcrPages) : null;
                    break;
                case ".html":
                    var page = await html.ExportHtmlAsync(pdf, new HtmlExportOptions(Path.GetFileNameWithoutExtension(path)), ct);
                    bytes = new UTF8Encoding(false).GetBytes(page);
                    break;
                default:
                    var all = await text.ExtractTextAsync(pdf, ct: ct);
                    bytes = new UTF8Encoding(false).GetBytes(all.Replace("\f", Environment.NewLine + Environment.NewLine));
                    break;
            }
            await PdfFiles.WriteNewAsync(target, bytes, ct);
            return PdfFiles.ToJson(new { output = target, bytes = bytes.LongLength, note });
        }
        finally { files.Release(pdf); }
    });

    [McpServerTool(Name = "pdf_export_page_images", Title = "PDF: save pages as images", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Saves pages of a PDF as PNG or JPEG image files in a folder, named <name>_p001.png, <name>_p002.png, ... To look at a page yourself use pdf_render_page instead.")]
    public Task<string> ExportPageImages(
        [Description(PathHelp)] string path,
        [Description("Absolute path of an existing folder for the image files.")] string output_directory,
        [Description("Pages to save, 1-based, e.g. \"1-3, 5\". Omit for every page.")] string? pages = null,
        [Description("\"png\" (default) or \"jpeg\".")] string format = "png",
        [Description("Resolution, 36 to 600 (default 150).")] int dpi = 150,
        [Description("Name the files start with. Default: the input file's name.")] string? base_name = null,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var jpeg = format.Trim().ToLowerInvariant() switch
        {
            "png" => false,
            "jpeg" or "jpg" => true,
            _ => throw new McpException("'format' must be \"png\" or \"jpeg\"."),
        };
        var folder = ExistingFolder(output_directory);
        var pdf = await files.ReadAsync(path, forEdit: false, ct);
        try
        {
            var indices = PdfFiles.Pages(pages, await pageService.GetPageCountAsync(pdf, ct));
            var stem = SafeName(base_name, path);
            var extension = jpeg ? ".jpg" : ".png";
            var targets = indices.Select(i => PdfFiles.NewOutput(Path.Combine(folder, $"{stem}_p{i + 1:000}{extension}"), "output_directory", extension)).ToList();
            await images.WritePagesAsync(pdf, indices, jpeg ? PageImageFormat.Jpeg : PageImageFormat.Png, Math.Clamp(dpi, 36, 600), 90,
                (position, bytes) => PdfFiles.WriteNewAsync(targets[position], bytes, ct), ct);
            return PdfFiles.ToJson(new { files = targets });
        }
        finally { files.Release(pdf); }
    });

    /// <summary>OCR options for the languages asked for (the app's own when none): their data must be installed.
    /// Not <paramref name="strict"/>: missing data is left for the engine to report (a conversion goes on without OCR).</summary>
    private OcrOptions OcrOptionsFor(string? languages, bool strict = true)
    {
        var codes = (string.IsNullOrWhiteSpace(languages) ? host.DefaultOcrLanguages : languages)
            .Split(['+', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).ToList();
        if (codes.Count == 0) codes.Add("eng");

        var bundled = Installed(host.BundledTessDataDir);
        var user = Installed(host.UserTessDataDir);
        var missing = codes.Where(c => !bundled.Contains(c) && !user.Contains(c)).ToList();
        if (missing.Count > 0)
        {
            if (!strict) return new OcrOptions { Language = string.Join('+', codes) };
            throw new McpException($"OCR language data not installed: {string.Join(", ", missing)}. Installed: {string.Join(", ", bundled.Union(user).Order())}. " +
                                   "More languages can be added in the Hisui PDF app (Preferences, OCR languages).");
        }
        // Tesseract reads one folder: the bundled one when it has them all, else the user's (which then needs them all).
        var folder = codes.All(bundled.Contains) ? host.BundledTessDataDir
            : codes.All(user.Contains) ? host.UserTessDataDir
            : throw new McpException($"The OCR languages {string.Join('+', codes)} are installed in two different folders; use them in the app once (it brings them together), or name fewer languages.");
        return new OcrOptions { Language = string.Join('+', codes), TessDataPath = folder };
    }

    private static HashSet<string> Installed(string folder) =>
        Directory.Exists(folder)
            ? [.. Directory.EnumerateFiles(folder, "*.traineddata").Select(f => Path.GetFileNameWithoutExtension(f))]
            : [];

    private static string ExistingFolder(string? folder)
    {
        var full = PdfFiles.RequireAbsolute(folder, "output_directory");
        return Directory.Exists(full) ? full : throw new McpException($"The folder does not exist: {full}");
    }

    /// <summary>A file-name stem: the one asked for, else the input's; never a path.</summary>
    private static string SafeName(string? baseName, string inputPath)
    {
        var stem = string.IsNullOrWhiteSpace(baseName) ? Path.GetFileNameWithoutExtension(inputPath) : baseName.Trim();
        if (stem.Length == 0 || stem.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || stem is "." or "..")
            throw new McpException("'base_name' is not a valid file name.");
        return stem;
    }
}
