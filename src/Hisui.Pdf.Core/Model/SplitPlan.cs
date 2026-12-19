using System.Globalization;
using System.Text.RegularExpressions;

namespace Hisui.Pdf.Core.Model;

/// <summary>A run of consecutive pages, zero-based and inclusive: one file of a split.</summary>
public readonly record struct PageSpan(int First, int Last)
{
    public int Count => Last - First + 1;
}

/// <summary>One file of a split by size: the pages it holds and its bytes.</summary>
public sealed record SplitChunk(PageSpan Pages, byte[] Pdf);

/// <summary>A top-level bookmark as a split point: its title and the zero-based page it opens.</summary>
public readonly record struct SplitBookmark(string Title, int PageIndex);

/// <summary>
/// Which pages go to which file when a document is split (by typed ranges, every N pages, at the top-level bookmarks),
/// and what the files are called. Pure page arithmetic: the files themselves are made by
/// <see cref="Abstractions.IPdfPageService"/>.
/// </summary>
public static partial class SplitPlan
{
    [GeneratedRegex(@"\s*-\s*")]
    private static partial Regex DashWithSpaces();

    /// <summary>
    /// Parses "1-3, 4-10, 12" into one span per entry, in the order typed (1-based input; entries separated by comma,
    /// semicolon, space or line break; "5" is a one-page file; a reversed range such as "10-4" is read as "4-10";
    /// entries may overlap or repeat). Null when nothing is listed, an entry is not a number or a range, or it refers
    /// outside 1..<paramref name="pageCount"/>.
    /// </summary>
    public static IReadOnlyList<PageSpan>? ParseRanges(string? text, int pageCount)
    {
        if (string.IsNullOrWhiteSpace(text) || pageCount <= 0) return null;

        var spans = new List<PageSpan>();
        // "1 - 3" is one entry: the spaces around a dash go before the entries are told apart.
        foreach (var token in DashWithSpaces().Replace(text.Trim(), "-").Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var dash = token.IndexOf('-');
            int a, b;
            if (dash < 0)
            {
                if (!Number(token, out a)) return null;
                b = a;
            }
            else if (!Number(token[..dash], out a) || !Number(token[(dash + 1)..], out b)) return null;
            if (a > b) (a, b) = (b, a);
            if (a < 1 || b > pageCount) return null;
            spans.Add(new PageSpan(a - 1, b - 1));
        }

        return spans.Count > 0 ? spans : null;

        // Digits only: no sign, no thousands separator, whatever the culture.
        static bool Number(string s, out int value) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Spans of <paramref name="pagesPerFile"/> pages each (the last one may be shorter).</summary>
    public static IReadOnlyList<PageSpan> Every(int pageCount, int pagesPerFile)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pagesPerFile);
        var spans = new List<PageSpan>();
        for (var start = 0; start < pageCount; start += pagesPerFile)
            spans.Add(new PageSpan(start, Math.Min(start + pagesPerFile, pageCount) - 1));
        return spans;
    }

    /// <summary>
    /// One span per top-level bookmark, from its page to the page before the next bookmark's (the last one to the end of
    /// the document), with the bookmark's title. Bookmarks without a page (or outside the document) are skipped; of
    /// several on one page the first counts; they are taken in page order. Pages before the first bookmark make a
    /// leading span without a title. Empty when no bookmark has a page: there is nothing to split at.
    /// </summary>
    public static IReadOnlyList<(PageSpan Pages, string? Title)> ByBookmarks(IEnumerable<SplitBookmark> topLevel, int pageCount)
    {
        ArgumentNullException.ThrowIfNull(topLevel);
        var starts = new SortedDictionary<int, string>();
        foreach (var bookmark in topLevel)
            if (bookmark.PageIndex >= 0 && bookmark.PageIndex < pageCount)
                starts.TryAdd(bookmark.PageIndex, bookmark.Title);
        var parts = new List<(PageSpan, string?)>();
        if (starts.Count == 0) return parts;

        var ordered = starts.ToList();
        if (ordered[0].Key > 0) parts.Add((new PageSpan(0, ordered[0].Key - 1), null));
        for (var i = 0; i < ordered.Count; i++)
            parts.Add((new PageSpan(ordered[i].Key, (i + 1 < ordered.Count ? ordered[i + 1].Key : pageCount) - 1), ordered[i].Value));
        return parts;
    }

    /// <summary>
    /// The file name of each span, by its pages: "pagine-001-003.pdf" (1-based, zero-padded to the document's page count,
    /// three digits at least, so the files sort in page order); "pagina-004.pdf" when every span is one page, and
    /// "pagine-004.pdf" for a one-page span among longer ones (so they still sort by page). A span listed again gets
    /// "-2", "-3"… before the extension.
    /// </summary>
    public static IReadOnlyList<string> FileNames(IReadOnlyList<PageSpan> spans, int pageCount)
    {
        ArgumentNullException.ThrowIfNull(spans);
        var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(spans.Count);
        var allSingle = spans.All(s => s.Count == 1);
        foreach (var span in spans)
        {
            var stem = PagesStem(span, pageCount, allSingle);
            var seen = used[stem] = used.GetValueOrDefault(stem) + 1;
            names.Add((seen == 1 ? stem : $"{stem}-{seen}") + ".pdf");
        }
        return names;
    }

    /// <summary>
    /// The file name of each part of a split by bookmarks: its position (1-based, two digits at least) and the bookmark's
    /// title reduced to a safe file name ("02-Capitolo 1.pdf"); a part without a usable title is named by its pages
    /// ("01-pagine-001-002.pdf"). The position makes every name different.
    /// </summary>
    public static IReadOnlyList<string> BookmarkFileNames(IReadOnlyList<(PageSpan Pages, string? Title)> parts, int pageCount)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var digits = Math.Max(2, parts.Count.ToString(CultureInfo.InvariantCulture).Length);
        var names = new List<string>(parts.Count);
        for (var i = 0; i < parts.Count; i++)
        {
            var number = (i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
            // A slash in a title is part of the title, not a folder: kept as '_' (SafeFileName would drop what precedes it).
            var title = (parts[i].Title ?? "").Replace('/', '_').Replace('\\', '_').Trim();
            var stem = title.Length == 0 || title.All(c => c is '.' or '_' or ' ') ? PagesStem(parts[i].Pages, pageCount, false) : title;
            names.Add(AttachmentNames.SafeFileName($"{number}-{stem}.pdf", $"{number}.pdf"));
        }
        return names;
    }

    private static string PagesStem(PageSpan span, int pageCount, bool singular)
    {
        var digits = Math.Max(3, Math.Max(pageCount, span.Last + 1).ToString(CultureInfo.InvariantCulture).Length);
        string Page(int index) => (index + 1).ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
        if (span.Count == 1) return (singular ? "pagina-" : "pagine-") + Page(span.First);
        return $"pagine-{Page(span.First)}-{Page(span.Last)}";
    }
}
