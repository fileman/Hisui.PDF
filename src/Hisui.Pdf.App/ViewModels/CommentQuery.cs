using System.Globalization;
using System.Text;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>Order of the comments panel.</summary>
public enum CommentSort
{
    /// <summary>By page, threads together (replies under their comment).</summary>
    Page,
    /// <summary>Newest first; comments with no date last.</summary>
    Date,
    /// <summary>By author's name; comments with no author last.</summary>
    Author,
}

/// <summary>
/// What the comments panel shows: every criterion that is set must hold. <paramref name="Author"/> is the exact
/// author ("" = comments with no author), <paramref name="Subtype"/> the annotation's PDF subtype,
/// <paramref name="Pages"/> the 1-based page numbers; null = any.
/// </summary>
public sealed record CommentFilter(string? Author = null, string? Subtype = null, IReadOnlySet<int>? Pages = null)
{
    public static CommentFilter None { get; } = new();

    public bool IsEmpty => Author is null && Subtype is null && Pages is null;

    public bool Matches(int pageNumber, PdfComment comment) =>
        (Author is null || string.Equals(comment.Author ?? "", Author, StringComparison.Ordinal))
        && (Subtype is null || string.Equals(comment.Subtype, Subtype, StringComparison.Ordinal))
        && (Pages is null || Pages.Contains(pageNumber));
}

/// <summary>One line of a comments summary (see <see cref="CommentQuery.ToCsv"/> and <see cref="CommentQuery.ToText"/>).</summary>
public sealed record CommentSummaryRow(int Page, string Type, string? Author, DateTime? Date, string Text);

/// <summary>Column names of a comments summary, in the user's language.</summary>
public sealed record CommentSummaryLabels(string Page, string Type, string Author, string Date, string Text);

/// <summary>Filtering, ordering and summary export of the comments panel, apart from the view model so that it can
/// be tested on plain comments.</summary>
public static class CommentQuery
{
    /// <summary>The items that <paramref name="filter"/> lets through, in the order <paramref name="sort"/> asks.
    /// Every order is stable, so comments that tie stay as listed (a thread's replies after their comment).</summary>
    public static IReadOnlyList<T> Apply<T>(IEnumerable<T> items, Func<T, int> pageOf, Func<T, PdfComment> commentOf,
        CommentFilter filter, CommentSort sort)
    {
        var shown = items.Where(i => filter.Matches(pageOf(i), commentOf(i)));
        return sort switch
        {
            CommentSort.Date => shown.OrderBy(i => commentOf(i).Modified is null)
                .ThenByDescending(i => commentOf(i).Modified).ToList(),
            CommentSort.Author => shown.OrderBy(i => string.IsNullOrEmpty(commentOf(i).Author))
                .ThenBy(i => commentOf(i).Author ?? "", StringComparer.CurrentCultureIgnoreCase).ToList(),
            _ => shown.OrderBy(pageOf).ToList(),
        };
    }

    /// <summary>
    /// Reads a page-range filter such as "1-3, 7" (see <see cref="PageRanges.Parse"/>). An empty text is no filter
    /// (<paramref name="pages"/> null, true); false when the text is not a range of the document's pages.
    /// </summary>
    public static bool TryParsePages(string? text, int pageCount, out IReadOnlySet<int>? pages)
    {
        pages = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (PageRanges.Parse(text, pageCount) is not { } indices) return false;
        pages = indices.Select(i => i + 1).ToHashSet();
        return true;
    }

    /// <summary>The date as written in a summary: the same in every language, and sortable as text.</summary>
    public static string FormatDate(DateTime? date) =>
        date is { } d ? d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "";

    /// <summary>
    /// The rows as CSV (RFC 4180: CRLF lines, fields quoted when needed) with a header line.
    /// <paramref name="separator"/> is the list separator of the user's culture, which is what a spreadsheet of that
    /// culture expects (";" in Italian).
    /// </summary>
    public static string ToCsv(IEnumerable<CommentSummaryRow> rows, CommentSummaryLabels labels, string separator = ",")
    {
        var csv = new StringBuilder();
        Line(labels.Page, labels.Type, labels.Author, labels.Date, labels.Text);
        foreach (var r in rows)
            Line(r.Page.ToString(CultureInfo.InvariantCulture), r.Type, r.Author ?? "", FormatDate(r.Date), r.Text);
        return csv.ToString();

        void Line(params string[] fields) =>
            csv.Append(string.Join(separator, fields.Select(f => Field(f, separator)))).Append("\r\n");
    }

    private static string Field(string value, string separator)
    {
        // The text comes from the document, and a spreadsheet runs a cell that starts like a formula: such a cell is
        // written as text (leading apostrophe).
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return value.Contains(separator, StringComparison.Ordinal) || value.IndexOfAny(['"', '\r', '\n']) >= 0
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;
    }

    /// <summary>The rows as plain text: <paramref name="heading"/> lines, then for each comment a line
    /// "Page 3 · type · author · date" and its text.</summary>
    public static string ToText(IEnumerable<CommentSummaryRow> rows, CommentSummaryLabels labels, params string[] heading)
    {
        var text = new StringBuilder();
        foreach (var line in heading) text.Append(line).Append("\r\n");
        foreach (var r in rows)
        {
            if (text.Length > 0) text.Append("\r\n");
            text.Append(labels.Page).Append(' ').Append(r.Page.ToString(CultureInfo.InvariantCulture))
                .Append(" · ").Append(r.Type)
                .Append(" · ").Append(string.IsNullOrEmpty(r.Author) ? "—" : r.Author);
            if (r.Date is not null) text.Append(" · ").Append(FormatDate(r.Date));
            text.Append("\r\n");
            if (r.Text.Length > 0) text.Append(r.Text.ReplaceLineEndings("\r\n")).Append("\r\n");
        }
        return text.ToString();
    }
}
