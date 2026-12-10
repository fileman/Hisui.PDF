using System.Globalization;
using System.Text;

namespace Hisui.Pdf.Core.Model;

/// <summary>Numbering style of a page label range (the /S entry of a /PageLabels range; None = prefix only).</summary>
public enum PageLabelStyle
{
    None,
    Decimal,
    RomanUpper,
    RomanLower,
    LettersUpper,
    LettersLower,
}

/// <summary>
/// One page label range: from the page at <paramref name="StartIndex"/> (0-based, position in the document) up to the
/// next range, pages are labelled <paramref name="Prefix"/> followed by their number in <paramref name="Style"/>,
/// counting from <paramref name="FirstNumber"/>.
/// </summary>
public sealed record PageLabelRange(int StartIndex, PageLabelStyle Style, string Prefix = "", int FirstNumber = 1);

/// <summary>
/// Page label ranges as a list sorted by start: formatting, normalization and upkeep under page edits. Ranges are
/// positional, as in the PDF /PageLabels tree: they label positions, not pages. Moving pages leaves them as they are;
/// deleting pages closes the numbering up (a range keeps starting at the first surviving position from its start);
/// inserted pages take the numbering of the range before them (at the very start, of the first range); replaced pages
/// take the labels of the positions they occupy. A range that starts after the edited pages keeps starting on the same
/// page. An empty list means plain page numbers (1, 2, 3 …).
/// </summary>
public static class PageLabelRanges
{
    /// <summary>The longest prefix kept from a file's /PageLabels (a longer /P is cut): every page carries its label.</summary>
    public const int MaxPrefixLength = 64;

    /// <summary>The number the page at <paramref name="index"/> carries: its range's numbering continued (whatever the
    /// style), or its page number when no range covers it. Where a new range starting there continues the labels.</summary>
    public static long NumberAt(IReadOnlyList<PageLabelRange> ranges, int index)
    {
        var range = ranges.LastOrDefault(r => r.StartIndex <= index);
        return range is null ? index + 1L : (long)range.FirstNumber + (index - range.StartIndex);
    }

    /// <summary>The label of the page at <paramref name="index"/>.</summary>
    public static string Format(IReadOnlyList<PageLabelRange> ranges, int index)
    {
        PageLabelRange? range = null;
        foreach (var r in ranges)
        {
            if (r.StartIndex > index) break;
            range = r;
        }
        if (range is null) return (index + 1).ToString(CultureInfo.InvariantCulture);
        return range.Prefix + FormatNumber(range.Style, (long)range.FirstNumber + (index - range.StartIndex));
    }

    // Roman numerals and letters grow with the number (a file's /St can make one label millions of characters long):
    // past these they are written in decimal. 3999 = MMMCMXCIX, the largest standard numeral; 260 = ZZZZZZZZZZ.
    private const long MaxRoman = 3999;
    private const long MaxLetters = 260;

    /// <summary><paramref name="number"/> (1 or more) in <paramref name="style"/>: 4 → "4", "IV", "iv", "D", "d";
    /// letters run A…Z, AA…ZZ, AAA… as the PDF specification has it. Roman numerals past 3999 and letters past 260
    /// (ten letters) come out in decimal.</summary>
    public static string FormatNumber(PageLabelStyle style, long number)
    {
        number = Math.Max(1, number);
        var decimalText = number.ToString(CultureInfo.InvariantCulture);
        return style switch
        {
            PageLabelStyle.Decimal => decimalText,
            PageLabelStyle.RomanUpper => number > MaxRoman ? decimalText : Roman((int)number),
            PageLabelStyle.RomanLower => number > MaxRoman ? decimalText : Roman((int)number).ToLowerInvariant(),
            PageLabelStyle.LettersUpper => number > MaxLetters ? decimalText : Letters((int)number),
            PageLabelStyle.LettersLower => number > MaxLetters ? decimalText : Letters((int)number).ToLowerInvariant(),
            _ => "",
        };
    }

    private static string Roman(int number)
    {
        ReadOnlySpan<int> values = [1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1];
        string[] digits = ["M", "CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I"];
        var sb = new StringBuilder();
        for (var i = 0; i < values.Length; i++)
            while (number >= values[i])
            {
                sb.Append(digits[i]);
                number -= values[i];
            }
        return sb.ToString();
    }

    private static string Letters(int number) =>
        new((char)('A' + (number - 1) % 26), (number - 1) / 26 + 1);

    /// <summary>
    /// The ranges as they are kept and written: those starting inside a document of <paramref name="pageCount"/> pages,
    /// sorted, one per start (the later one wins), numbers from 1, a range at the first page (plain numbers when the
    /// input had none there), and no range that merely continues the one before it. Plain numbering throughout comes
    /// back as an empty list.
    /// </summary>
    public static IReadOnlyList<PageLabelRange> Normalize(IEnumerable<PageLabelRange> ranges, int pageCount)
    {
        if (pageCount <= 0) return [];
        var byStart = new SortedDictionary<int, PageLabelRange>();
        foreach (var r in ranges)
            if (r.StartIndex >= 0 && r.StartIndex < pageCount)
                byStart[r.StartIndex] = r with { Prefix = r.Prefix ?? "", FirstNumber = Math.Max(1, r.FirstNumber) };
        if (byStart.Count == 0) return [];
        if (!byStart.ContainsKey(0)) byStart[0] = new PageLabelRange(0, PageLabelStyle.Decimal);

        var result = new List<PageLabelRange>();
        foreach (var r in byStart.Values)
        {
            if (result.Count > 0 && Continues(result[^1], r)) continue;
            result.Add(r);
        }
        return result is [{ Style: PageLabelStyle.Decimal, Prefix: "", FirstNumber: 1 }] ? [] : result;

        static bool Continues(PageLabelRange prev, PageLabelRange r) =>
            r.Style == prev.Style && r.Prefix == prev.Prefix &&
            (r.Style == PageLabelStyle.None || r.FirstNumber == (long)prev.FirstNumber + (r.StartIndex - prev.StartIndex));
    }

    /// <summary>
    /// Labels pages <paramref name="from"/>..<paramref name="to"/> (0-based, inclusive) with a new range; the pages
    /// after <paramref name="to"/> keep the labels they had.
    /// </summary>
    public static IReadOnlyList<PageLabelRange> Apply(IReadOnlyList<PageLabelRange> ranges, int pageCount,
        int from, int to, PageLabelStyle style, string prefix, int firstNumber)
    {
        if (pageCount <= 0) return [];
        from = Math.Clamp(from, 0, pageCount - 1);
        to = Math.Clamp(to, from, pageCount - 1);
        var list = Normalize(ranges, pageCount).ToList();
        if (list.Count == 0) list.Add(new PageLabelRange(0, PageLabelStyle.Decimal));

        var next = to + 1;
        if (next < pageCount && list.All(r => r.StartIndex != next))
        {
            var cover = list.Last(r => r.StartIndex <= next);
            var first = Math.Min((long)cover.FirstNumber + (next - cover.StartIndex), int.MaxValue - 1); // a hostile /St
            list.Add(cover with { StartIndex = next, FirstNumber = (int)first });
        }
        list.RemoveAll(r => r.StartIndex >= from && r.StartIndex <= to);
        list.Add(new PageLabelRange(from, style, prefix ?? "", firstNumber));
        return Normalize(list, pageCount);
    }

    /// <summary>The ranges after the pages at <paramref name="removed"/> (indices before the removal) leave a document
    /// of <paramref name="pageCount"/> pages.</summary>
    public static IReadOnlyList<PageLabelRange> AfterRemove(IReadOnlyList<PageLabelRange> ranges, IEnumerable<int> removed, int pageCount)
    {
        if (ranges.Count == 0) return ranges;
        var gone = removed.Where(i => i >= 0 && i < pageCount).Distinct().ToList();
        var shifted = ranges.Select(r => r with { StartIndex = r.StartIndex - gone.Count(i => i < r.StartIndex) });
        return Normalize(shifted, pageCount - gone.Count);
    }

    /// <summary>The ranges after <paramref name="count"/> pages are inserted at <paramref name="at"/> into a document of
    /// <paramref name="pageCount"/> pages.</summary>
    public static IReadOnlyList<PageLabelRange> AfterInsert(IReadOnlyList<PageLabelRange> ranges, int at, int count, int pageCount)
    {
        if (ranges.Count == 0 || count <= 0) return ranges;
        var shifted = ranges.Select(r => r.StartIndex > 0 && r.StartIndex >= at ? r with { StartIndex = r.StartIndex + count } : r);
        return Normalize(shifted, pageCount + count);
    }

    /// <summary>The ranges after the <paramref name="removed"/> pages from <paramref name="start"/> are replaced by
    /// <paramref name="inserted"/> pages in a document of <paramref name="pageCount"/> pages: the new pages take the
    /// labels of the positions they occupy (an equal count leaves every label as it was); a range that started after the
    /// replaced pages still starts on the same page; one that started inside them and no longer fits starts right after
    /// the new pages, as for a delete.</summary>
    public static IReadOnlyList<PageLabelRange> AfterReplace(IReadOnlyList<PageLabelRange> ranges, int start, int removed, int inserted, int pageCount)
    {
        if (ranges.Count == 0) return ranges;
        var delta = inserted - removed;
        var kept = new List<PageLabelRange>();
        foreach (var r in ranges)
        {
            if (r.StartIndex <= start) kept.Add(r);
            else if (r.StartIndex >= start + removed) kept.Add(r with { StartIndex = r.StartIndex + delta });
            else kept.Add(r with { StartIndex = Math.Min(r.StartIndex, start + inserted) });
        }
        return Normalize(kept, pageCount + delta);
    }
}
