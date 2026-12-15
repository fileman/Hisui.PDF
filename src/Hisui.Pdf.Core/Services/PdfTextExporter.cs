using System.Globalization;
using System.Net;
using System.Text;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Services;

/// <summary><see cref="IPdfTextExporter"/>: the extractor's words regrouped into lines and paragraphs per page.</summary>
internal sealed class PdfTextExporter(IPdfTextExtractor text) : IPdfTextExporter
{
    public async Task<string> ExportHtmlAsync(byte[] pdf, HtmlExportOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(options);
        var pages = await text.ExtractAllWordsAsync(pdf, ct).ConfigureAwait(false);
        return await Task.Run(() => Html(pages, options, ct), ct).ConfigureAwait(false);
    }

    internal static string Html(IReadOnlyList<IReadOnlyList<TextWord>> pages, HtmlExportOptions options, CancellationToken ct = default)
    {
        var lang = Clean(options.Language).Trim();
        if (lang.Length == 0 || lang.Length > 35 || !lang.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) lang = "en";
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html>\n<html lang=\"").Append(lang).Append("\">\n<head>\n<meta charset=\"utf-8\">\n<title>")
          .Append(Encode(options.Title)).Append("</title>\n")
          .Append("<style>body{font-family:sans-serif;max-width:48em;margin:2em auto;line-height:1.5}section{margin-bottom:2.5em}h2{font-size:1em;color:#666}</style>\n")
          .Append("</head>\n<body>\n");
        for (var p = 0; p < pages.Count; p++)
        {
            ct.ThrowIfCancellationRequested();
            sb.Append("<section id=\"page-").Append(p + 1).Append("\">\n<h2>")
              .Append(Encode(string.Format(CultureInfo.InvariantCulture, SafeFormat(options.PageHeading), p + 1))).Append("</h2>\n");
            foreach (var paragraph in Paragraphs(pages[p]))
                sb.Append("<p>").Append(Encode(paragraph)).Append("</p>\n");
            sb.Append("</section>\n");
        }
        sb.Append("</body>\n</html>\n");
        return sb.ToString();
    }

    // A heading format without exactly a {0} placeholder would throw (or print braces); fall back to "{0}".
    private static string SafeFormat(string format)
    {
        try
        {
            _ = string.Format(CultureInfo.InvariantCulture, format, 1);
            return format;
        }
        catch (FormatException) { return "{0}"; }
    }

    /// <summary>HTML-escaped text without the control characters HTML doesn't allow (PDF text can carry them).</summary>
    private static string Encode(string text) => WebUtility.HtmlEncode(Clean(text));

    // Also drops lone surrogates, which can't be written as UTF-8.
    private static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                sb.Append(c).Append(text[++i]);
                continue;
            }
            if (char.IsSurrogate(c) || c is '￾' or '￿' || char.IsControl(c) && c is not ('\t' or '\n')) continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    // ── Lines and paragraphs ─────────────────────────────────────────────────

    private sealed record Line(List<TextWord> Words, PdfRect Box, double Height);

    private const double RowTolerance = 0.4;   // centres closer than this (× the taller word) share a row
    private const double ColumnGap = 0.04;     // a wider horizontal gap (fraction of the page width) splits a row
    private const double ParagraphGap = 0.8;   // a blank wider than this (× the line height) between lines ends a paragraph

    /// <summary>
    /// A page's words as paragraphs in reading order: words grouped into rows by vertical centre, rows cut at wide gaps
    /// (columns), lines ordered by <see cref="ReadingOrder"/>, and a paragraph ended by a blank line, a jump back up (next
    /// column), or a clear change of text size. Lines join with a space; a word hyphenated at a line end is joined back.
    /// Rotated words come last, each line of them its own paragraph.
    /// </summary>
    internal static List<string> Paragraphs(IReadOnlyList<TextWord> words)
    {
        var result = new List<string>();
        var lines = Lines(words.Where(w => w.IsHorizontal && w.Text.Length > 0).ToList());

        var current = new StringBuilder();
        Line? prev = null;
        foreach (var line in lines)
        {
            if (prev is not null)
            {
                var gap = line.Box.Top - prev.Box.Bottom;
                var height = Math.Max(line.Height, prev.Height);
                var breaks = gap > ParagraphGap * height || line.Box.Top < prev.Box.Top - height * 0.25 ||
                             Math.Abs(line.Height - prev.Height) > 0.3 * height;
                if (breaks)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            foreach (var word in line.Words)
            {
                if (current.Length > 0)
                {
                    var newLine = ReferenceEquals(word, line.Words[0]);
                    if (newLine && current.Length > 1 && current[^1] == '-' && char.IsLetter(current[^2]) && char.IsLower(word.Text[0]))
                        current.Length--; // "organiz-" + "zazione"
                    else
                        current.Append(' ');
                }
                current.Append(word.Text);
            }
            prev = line;
        }
        if (current.Length > 0) result.Add(current.ToString());

        // Rotated text (margin stamps, vertical labels).
        foreach (var group in words.Where(w => !w.IsHorizontal && w.Text.Length > 0).GroupBy(w => Math.Round(w.BoundingBox.Left, 2)).OrderBy(g => g.Key))
            result.Add(string.Join(' ', group.OrderBy(w => w.BoundingBox.Bottom).Select(w => w.Text)));
        return result;
    }

    private static List<Line> Lines(List<TextWord> words)
    {
        var rows = new List<(double Centre, double Height, List<TextWord> Words)>();
        foreach (var w in words.OrderBy(Centre))
        {
            var c = Centre(w);
            var h = w.BoundingBox.Height;
            var i = rows.FindLastIndex(r => Math.Abs(c - r.Centre) < RowTolerance * Math.Max(r.Height, h));
            if (i < 0) { rows.Add((c, h, [w])); continue; }
            var row = rows[i];
            row.Words.Add(w);
            rows[i] = (row.Centre + (c - row.Centre) / row.Words.Count, Math.Max(row.Height, h), row.Words);
        }

        var lines = new List<Line>();
        foreach (var row in rows)
        {
            var sorted = row.Words.OrderBy(w => w.BoundingBox.Left).ToList();
            var part = new List<TextWord> { sorted[0] };
            for (var k = 1; k < sorted.Count; k++)
            {
                if (sorted[k].BoundingBox.Left - sorted[k - 1].BoundingBox.Right > ColumnGap)
                {
                    lines.Add(Make(part));
                    part = [];
                }
                part.Add(sorted[k]);
            }
            lines.Add(Make(part));
        }
        return ReadingOrder.Sort(lines, l => l.Box);

        static Line Make(List<TextWord> words)
        {
            var box = new PdfRect(words.Min(w => w.BoundingBox.Left), words.Min(w => w.BoundingBox.Top),
                words.Max(w => w.BoundingBox.Right), words.Max(w => w.BoundingBox.Bottom));
            var heights = words.Select(w => w.BoundingBox.Height).Order().ToList();
            return new Line(words, box, heights[heights.Count / 2]);
        }
    }

    private static double Centre(TextWord w) => (w.BoundingBox.Top + w.BoundingBox.Bottom) / 2;
}
