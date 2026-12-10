namespace Hisui.Pdf.Core.Model;

/// <summary>Page-range input shared by the print dialog and the export dialogs ("1-5, 8, 11-13").</summary>
public static class PageRanges
{
    /// <summary>
    /// Parses a page-range string such as "1-5, 8, 11-13" into ordered, de-duplicated zero-based indices (in the order
    /// first typed). 1-based input; tokens separated by comma / semicolon / space; reversed ranges are tolerated.
    /// Returns null if any token is malformed or refers outside 1..<paramref name="pageCount"/>, or nothing is listed.
    /// </summary>
    public static IReadOnlyList<int>? Parse(string? text, int pageCount)
    {
        if (string.IsNullOrWhiteSpace(text) || pageCount <= 0) return null;

        var pages = new List<int>();
        var seen = new HashSet<int>();

        foreach (var raw in text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim();
            var dash = token.IndexOf('-');
            if (dash < 0)
            {
                if (!int.TryParse(token, out var n) || !Add(n)) return null;
            }
            else
            {
                var left = token[..dash].Trim();
                var right = token[(dash + 1)..].Trim();
                if (!int.TryParse(left, out var a) || !int.TryParse(right, out var b)) return null;
                if (a > b) (a, b) = (b, a);
                // Checked before the loop: "1-2000000000" on a short document fails at once instead of counting up.
                if (a < 1 || b > pageCount) return null;
                for (var n = a; n <= b; n++) Add(n);
            }
        }

        return pages.Count > 0 ? pages : null;

        bool Add(int oneBased)
        {
            if (oneBased < 1 || oneBased > pageCount) return false;
            var index = oneBased - 1;
            if (seen.Add(index)) pages.Add(index);
            return true;
        }
    }

    /// <summary>Zero-based indices as 1-based range text ("1-3, 5"), runs collapsed, in ascending order; what
    /// <see cref="Parse"/> reads back.</summary>
    public static string Format(IEnumerable<int> indices)
    {
        var sorted = indices.Distinct().Order().ToList();
        var parts = new List<string>();
        for (var i = 0; i < sorted.Count;)
        {
            var start = i;
            while (i + 1 < sorted.Count && sorted[i + 1] == sorted[i] + 1) i++;
            parts.Add(i == start ? $"{sorted[start] + 1}" : $"{sorted[start] + 1}-{sorted[i] + 1}");
            i++;
        }
        return string.Join(", ", parts);
    }
}
