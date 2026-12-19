using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Hisui.Pdf.Mcp;

/// <summary>Tools that only read a PDF file: nothing on disk changes.</summary>
[McpServerToolType]
public sealed class PdfReadTools(
    PdfFiles files,
    IPdfRenderer renderer,
    IPdfTextExtractor text,
    IPdfMetadataService metadata,
    IPdfSecurityService security,
    IPdfNavigationService navigation,
    IPdfCommentService comments,
    IPdfFormService forms,
    IPdfOcrService ocr,
    IPdfCompareService compare,
    IPdfPageImageExporter images)
{
    private const string PathHelp = "Absolute path of the PDF file.";

    [McpServerTool(Name = "pdf_get_info", Title = "PDF: document info", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Summary of a PDF file: page count, page size, title/author, protection, and how many form fields, comments and bookmarks it has. Also lists the scanned pages (images without text), which need pdf_ocr before their text can be read. Start here.")]
    public Task<string> GetInfo([Description(PathHelp)] string path, CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var full = PdfFiles.RequireAbsolute(path, "path");
        var pdf = await files.ReadAsync(path, forEdit: false, ct);
        var onDisk = await File.ReadAllBytesAsync(full, ct); // the protection is read from the file as it is
        try
        {
            var state = await security.ReadSecurityInfoAsync(onDisk, ct: ct);
            var sizes = await renderer.GetPageSizesAsync(pdf, ct);
            var meta = await OrDefault(() => metadata.ReadAsync(pdf, ct));
            var scanned = await OrDefault(() => ocr.DetectScannedPagesAsync(pdf, ct));
            return PdfFiles.ToJson(new
            {
                path = full,
                sizeBytes = onDisk.LongLength,
                pageCount = sizes.Count,
                firstPageSizePoints = sizes.Count > 0 ? new { width = Math.Round(sizes[0].Width, 1), height = Math.Round(sizes[0].Height, 1) } : null,
                allPagesSameSize = sizes.All(s => Math.Abs(s.Width - sizes[0].Width) < 0.5 && Math.Abs(s.Height - sizes[0].Height) < 0.5),
                title = meta?.Title,
                author = meta?.Author,
                subject = meta?.Subject,
                keywords = meta?.Keywords,
                creator = meta?.Creator,
                protection = state.IsEncrypted ? new { permissions = state.Permissions.ToString() } : null,
                formFields = (await OrDefault(() => forms.ReadFieldsAsync(pdf, ct)))?.Count,
                comments = (await OrDefault(() => comments.ReadCommentsAsync(pdf, ct)))?.Count,
                bookmarks = (await OrDefault(() => navigation.ReadOutlineAsync(pdf, ct))) is { } outline ? CountBookmarks(outline) : (int?)null,
                scannedPages = scanned is { Count: > 0 } ? PageRanges.Format(scanned) : null,
            });
        }
        finally { files.Release(pdf); }
    });

    [McpServerTool(Name = "pdf_read_text", Title = "PDF: read text", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The text of a PDF, page by page, each page under a '--- Page N ---' line. For a long document read a few pages at a time. Scanned pages have no text: run pdf_ocr first.")]
    public Task<string> ReadText(
        [Description(PathHelp)] string path,
        [Description("Pages to read, 1-based, e.g. \"1-3, 5\". Omit for the whole document.")] string? pages = null,
        [Description("Stop after about this many characters (default 60000).")] int max_chars = 60_000,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var pdf = await files.ReadAsync(path, forEdit: false, ct);
        try
        {
            var count = await renderer.GetPageCountAsync(pdf, ct);
            return await PageTextAsync(index => text.ExtractTextAsync(pdf, index, ct), PdfFiles.Pages(pages, count), count, max_chars);
        }
        finally { files.Release(pdf); }
    });

    /// <summary>Pages of text under "--- Page N ---" lines, cut at about <paramref name="maxChars"/> with a note of what is left.</summary>
    public static async Task<string> PageTextAsync(Func<int, Task<string>> readPage, IReadOnlyList<int> indices, int pageCount, int maxChars)
    {
        maxChars = Math.Clamp(maxChars, 1_000, 2_000_000);
        var result = new StringBuilder();
        var empty = new List<int>();
        for (var i = 0; i < indices.Count; i++)
        {
            var pageText = (await readPage(indices[i])).Trim();
            if (pageText.Length == 0) empty.Add(indices[i]);
            result.Append("--- Page ").Append(indices[i] + 1).Append(" of ").Append(pageCount).AppendLine(" ---");
            if (result.Length + pageText.Length > maxChars)
            {
                result.AppendLine(pageText[..Math.Max(0, maxChars - result.Length)]);
                var left = indices.Skip(i + 1).ToList();
                result.AppendLine().Append("[Cut at ").Append(maxChars).Append(" characters in page ").Append(indices[i] + 1).Append('.');
                if (left.Count > 0) result.Append(" Not read: pages ").Append(PageRanges.Format(left)).Append('.');
                result.Append(" Ask for fewer pages at a time.]");
                return result.ToString();
            }
            result.AppendLine(pageText).AppendLine();
        }
        if (empty.Count > 0)
            result.Append("[No text on page(s) ").Append(PageRanges.Format(empty)).Append(": blank, or scanned images that need OCR (pdf_ocr).]");
        return result.ToString();
    }

    [McpServerTool(Name = "pdf_search", Title = "PDF: search text", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds text in a PDF and returns each match with its page number. Literal by default (a phrase matches across line breaks); set regex for a regular expression.")]
    public Task<string> Search(
        [Description(PathHelp)] string path,
        [Description("The text to find, or a .NET regular expression when regex is true.")] string query,
        [Description("Match upper/lower case exactly.")] bool match_case = false,
        [Description("Match whole words only (literal search).")] bool whole_word = false,
        [Description("Treat query as a regular expression.")] bool regex = false,
        [Description("Most matches to list (default 100).")] int max_results = 100,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(query)) throw new McpException("'query' is empty.");
        var pdf = await files.ReadAsync(path, forEdit: false, ct);
        try
        {
            IReadOnlyList<TextSearchResult> found;
            if (regex)
            {
                Regex pattern;
                try
                {
                    pattern = new Regex(query, match_case ? RegexOptions.None : RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
                }
                catch (ArgumentException ex) { throw new McpException("Invalid regular expression: " + ex.Message); }
                found = await text.SearchPatternAsync(pdf, pattern, ct);
            }
            else
            {
                found = await text.SearchAsync(pdf, query, new TextSearchOptions { MatchCase = match_case, WholeWord = whole_word }, ct);
            }

            max_results = Math.Clamp(max_results, 1, 5_000);
            return PdfFiles.ToJson(new
            {
                total = found.Count,
                listed = Math.Min(found.Count, max_results),
                matchesPerPage = found.GroupBy(m => m.PageIndex).OrderBy(g => g.Key).ToDictionary(g => (g.Key + 1).ToString(), g => g.Count()),
                matches = found.Take(max_results).Select(m => new { page = m.PageIndex + 1, text = m.MatchedText }),
            });
        }
        finally { files.Release(pdf); }
    });

    [McpServerTool(Name = "pdf_read_outline", Title = "PDF: bookmarks", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The bookmarks (outline / table of contents) of a PDF as a tree of titles with their page numbers.")]
    public Task<string> ReadOutline([Description(PathHelp)] string path, CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var pdf = await files.ReadAsync(path, forEdit: false, ct);
        try
        {
            var outline = await navigation.ReadOutlineAsync(pdf, ct);
            return PdfFiles.ToJson(new { bookmarks = outline.Select(Bookmark) });
        }
        finally { files.Release(pdf); }
    });

    private static object Bookmark(PdfBookmark b) => new
    {
        title = b.Title,
        page = b.PageIndex >= 0 ? b.PageIndex + 1 : (int?)null,
        children = b.Children.Count > 0 ? b.Children.Select(Bookmark) : null,
    };

    private static int CountBookmarks(IReadOnlyList<PdfBookmark> outline) => outline.Sum(b => 1 + CountBookmarks(b.Children));

    [McpServerTool(Name = "pdf_read_comments", Title = "PDF: comments", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The comments and markup annotations of a PDF (sticky notes, highlights, shapes, stamps) with page, author, date and text. Replies name the comment they answer.")]
    public Task<string> ReadComments([Description(PathHelp)] string path, CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var pdf = await files.ReadAsync(path, forEdit: false, ct);
        try
        {
            var all = await comments.ReadCommentsAsync(pdf, ct);
            return PdfFiles.ToJson(new
            {
                comments = all.Select(c => new
                {
                    page = c.PageIndex + 1,
                    id = c.AnnotIndex,
                    kind = c.Subtype,
                    text = c.Text,
                    author = c.Author,
                    modified = c.Modified?.ToString("yyyy-MM-dd HH:mm"),
                    replyTo = c.InReplyTo,
                }),
            });
        }
        finally { files.Release(pdf); }
    });

    [McpServerTool(Name = "pdf_read_form_fields", Title = "PDF: form fields", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The interactive form fields of a PDF: full name, type, current value, the choices of lists and radio groups, and whether a field is read-only or required. Use the names with pdf_fill_form.")]
    public Task<string> ReadFormFields([Description(PathHelp)] string path, CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var pdf = await files.ReadAsync(path, forEdit: false, ct);
        try
        {
            var fields = await forms.ReadFieldsAsync(pdf, ct);
            return PdfFiles.ToJson(new
            {
                fields = fields.Select(f => new
                {
                    name = f.Name,
                    type = f.Type.ToString(),
                    value = f.Value,
                    options = f.Options.Count > 0 ? f.Options : null,
                    readOnly = f.IsReadOnly ? true : (bool?)null,
                    required = f.IsRequired ? true : (bool?)null,
                }),
            });
        }
        finally { files.Release(pdf); }
    });

    [McpServerTool(Name = "pdf_render_page", Title = "PDF: page image", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("One page of a PDF as a PNG image, to look at its layout, figures, tables, stamps or handwriting. For the words alone, pdf_read_text is cheaper.")]
    public Task<ContentBlock> RenderPage(
        [Description(PathHelp)] string path,
        [Description("Page number, 1-based.")] int page = 1,
        [Description("Resolution, 36 to 300 (default 110; raise it to read small print).")] int dpi = 110,
        CancellationToken ct = default) => PdfFiles.RunAsync<ContentBlock>(async () =>
    {
        var pdf = await files.ReadAsync(path, forEdit: false, ct);
        try
        {
            var index = PdfFiles.Page(page, await renderer.GetPageCountAsync(pdf, ct));
            var png = await images.RenderPageAsync(pdf, index, PageImageFormat.Png, Math.Clamp(dpi, 36, 300), ct: ct);
            return ImageContentBlock.FromBytes(png, "image/png");
        }
        finally { files.Release(pdf); }
    });

    [McpServerTool(Name = "pdf_compare", Title = "PDF: compare two versions", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Compares the text of two versions of a document and lists, page by page, what was removed from the original and what was added in the revised one.")]
    public Task<string> Compare(
        [Description("Absolute path of the original (older) PDF.")] string original,
        [Description("Absolute path of the revised (newer) PDF.")] string revised,
        [Description("Stop after about this many characters of differences (default 40000).")] int max_chars = 40_000,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var a = await files.ReadAsync(original, forEdit: false, ct);
        byte[]? b = null;
        try
        {
            b = await files.ReadAsync(revised, forEdit: false, ct);
            var result = await compare.CompareAsync(a, b, ct);
            max_chars = Math.Clamp(max_chars, 1_000, 2_000_000);
            var listed = new List<PageChange>();
            var used = 0;
            foreach (var change in result.Pages) // the first changed page is always listed (cut if need be)
            {
                if (listed.Count > 0 && used + change.Removed.Length + change.Added.Length > max_chars) break;
                used += change.Removed.Length + change.Added.Length;
                listed.Add(change);
            }
            return PdfFiles.ToJson(new
            {
                identical = result.IsIdentical,
                changedPages = result.Pages.Count,
                listedPages = listed.Count,
                pages = listed.Select(p => new
                {
                    page = p.PageIndex + 1,
                    onlyIn = p.InOriginal && p.InRevised ? null : p.InOriginal ? "original" : "revised",
                    removed = Cut(p.Removed, max_chars),
                    added = Cut(p.Added, max_chars),
                }),
            });
        }
        finally
        {
            files.Release(a);
            files.Release(b);
        }
    });

    private static string? Cut(string value, int max) =>
        value.Length == 0 ? null : value.Length <= max ? value : value[..max] + " […]";

    /// <summary>A part of the summary that an unusual file fails to give is left out, not fatal.</summary>
    private static async Task<T?> OrDefault<T>(Func<Task<T>> read) where T : class
    {
        try { return await read(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
    }
}
