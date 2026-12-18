namespace Hisui.Pdf.Core.IO;

/// <summary>
/// The order files chosen together are combined in (Explorer's "Combine with Hisui PDF", #86). Explorer starts one
/// launch per selected file in no reliable order, so the files are put in the order Explorer lists them by name:
/// digits compare as numbers ("2.pdf" before "10.pdf"), letters ignore case. The same file named twice is kept once.
/// </summary>
public static class CombineOrder
{
    /// <summary><paramref name="paths"/> without repeats (same full path, case ignored), by file name, then folder.</summary>
    public static IReadOnlyList<string> Of(IEnumerable<string> paths) =>
        paths.DistinctBy(Normalize, StringComparer.OrdinalIgnoreCase)
            .OrderBy(Path.GetFileName, NaturalComparer.Instance)
            .ThenBy(p => Path.GetDirectoryName(p) ?? "", NaturalComparer.Instance)
            .ToList();

    private static string Normalize(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    /// <summary>Compares runs of digits by value and the rest case-insensitively, like Explorer's name sort.</summary>
    public sealed class NaturalComparer : IComparer<string?>
    {
        public static readonly NaturalComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
                {
                    var si = i; while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                    var sj = j; while (j < y.Length && char.IsAsciiDigit(y[j])) j++;
                    var a = x.AsSpan(si, i - si).TrimStart('0');
                    var b = y.AsSpan(sj, j - sj).TrimStart('0');
                    if (a.Length != b.Length) return a.Length.CompareTo(b.Length); // more significant digits: larger
                    var digits = a.CompareTo(b, StringComparison.Ordinal);
                    if (digits != 0) return Math.Sign(digits);
                    continue; // equal values ("01" and "1"): decided by what follows, then the tie-break below
                }
                var c = string.Compare(x, i, y, j, 1, StringComparison.CurrentCultureIgnoreCase);
                if (c != 0) return c;
                i++; j++;
            }
            var rest = (x.Length - i).CompareTo(y.Length - j);
            return rest != 0 ? rest : string.Compare(x, y, StringComparison.Ordinal);
        }
    }
}
