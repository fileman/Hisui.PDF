namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Aligns the pages of two versions of a document. <see cref="Align"/> matches pages with equal signatures in order
/// (longest common subsequence), so one inserted or deleted page leaves every later page matched; <see cref="PairGap"/>
/// then pairs the unmatched pages between two matches by similarity (changed pages), leaving the rest inserted or deleted.
/// A step is (older index, newer index), zero-based; null on the side a page is missing from.
/// </summary>
internal static class PageAligner
{
    /// <summary>Largest LCS table (cells = differing older pages × differing newer pages, after the common prefix and
    /// suffix are taken off): one byte each, so at most 4 MB. Past it, pages whose signature is unique on both sides
    /// anchor the alignment (patience diff) and the stretches between anchors get the LCS when they fit, else are paired
    /// by position.</summary>
    internal const long MaxLcsCells = 4_000_000;

    /// <summary>Largest stretch of unmatched pages (per side) paired by similarity; a longer one is paired by position.</summary>
    internal const int MaxGapForSimilarity = 32;

    /// <summary>Least similarity (0..1) for two unmatched pages to count as one changed page rather than a deletion and an
    /// insertion.</summary>
    internal const double MinPairSimilarity = 0.3;

    public static List<(int? A, int? B)> Align(IReadOnlyList<ulong> a, IReadOnlyList<ulong> b, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        var steps = new List<(int? A, int? B)>(Math.Max(a.Count, b.Count));
        AlignRange(a, 0, a.Count, b, 0, b.Count, steps, allowAnchors: true, ct);
        return steps;
    }

    private static void AlignRange(IReadOnlyList<ulong> a, int aLo, int aHi, IReadOnlyList<ulong> b, int bLo, int bHi,
        List<(int? A, int? B)> steps, bool allowAnchors, CancellationToken ct)
    {
        while (aLo < aHi && bLo < bHi && a[aLo] == b[bLo]) steps.Add((aLo++, bLo++));
        var suffix = 0;
        while (aHi - suffix > aLo && bHi - suffix > bLo && a[aHi - 1 - suffix] == b[bHi - 1 - suffix]) suffix++;
        var n = aHi - suffix - aLo;
        var m = bHi - suffix - bLo;

        if (n == 0 || m == 0) Unmatched(aLo, aLo + n, bLo, bLo + m, steps);
        else if ((long)n * m <= MaxLcsCells) Lcs(a, aLo, n, b, bLo, m, steps, ct);
        else if (allowAnchors) Anchored(a, aLo, aLo + n, b, bLo, bLo + m, steps, ct);
        else Positional(aLo, aLo + n, bLo, bLo + m, steps);

        for (var k = suffix; k > 0; k--) steps.Add((aHi - k, bHi - k));
    }

    private static void Unmatched(int aLo, int aHi, int bLo, int bHi, List<(int? A, int? B)> steps)
    {
        for (var i = aLo; i < aHi; i++) steps.Add((i, null));
        for (var j = bLo; j < bHi; j++) steps.Add((null, j));
    }

    /// <summary>Index-by-index pairs, then the longer side's rest unmatched.</summary>
    private static void Positional(int aLo, int aHi, int bLo, int bHi, List<(int? A, int? B)> steps)
    {
        var pairs = Math.Min(aHi - aLo, bHi - bLo);
        for (var k = 0; k < pairs; k++) steps.Add((aLo + k, bLo + k));
        Unmatched(aLo + pairs, aHi, bLo + pairs, bHi, steps);
    }

    private static void Lcs(IReadOnlyList<ulong> a, int aLo, int n, IReadOnlyList<ulong> b, int bLo, int m,
        List<(int? A, int? B)> steps, CancellationToken ct)
    {
        // Suffix lengths row by row (two rows), the choice per cell kept: 0 = match, 1 = skip the older page, 2 = skip the newer.
        var choice = new byte[n * m];
        var below = new int[m + 1];
        var row = new int[m + 1];
        for (var i = n - 1; i >= 0; i--)
        {
            if ((i & 63) == 0) ct.ThrowIfCancellationRequested();
            row[m] = 0;
            for (var j = m - 1; j >= 0; j--)
            {
                if (a[aLo + i] == b[bLo + j]) { row[j] = below[j + 1] + 1; choice[i * m + j] = 0; }
                else if (below[j] >= row[j + 1]) { row[j] = below[j]; choice[i * m + j] = 1; }
                else { row[j] = row[j + 1]; choice[i * m + j] = 2; }
            }
            (below, row) = (row, below);
        }

        var (x, y) = (0, 0);
        while (x < n && y < m)
        {
            switch (choice[x * m + y])
            {
                case 0: steps.Add((aLo + x++, bLo + y++)); break;
                case 1: steps.Add((aLo + x++, null)); break;
                default: steps.Add((null, bLo + y++)); break;
            }
        }
        Unmatched(aLo + x, aLo + n, bLo + y, bLo + m, steps);
    }

    /// <summary>Patience diff: signatures that occur once on each side, kept in increasing order on both (longest
    /// increasing subsequence), anchor the alignment; each stretch between anchors is aligned without further anchoring.</summary>
    private static void Anchored(IReadOnlyList<ulong> a, int aLo, int aHi, IReadOnlyList<ulong> b, int bLo, int bHi,
        List<(int? A, int? B)> steps, CancellationToken ct)
    {
        var countA = new Dictionary<ulong, (int Count, int Index)>();
        for (var i = aLo; i < aHi; i++)
            countA[a[i]] = countA.TryGetValue(a[i], out var c) ? (c.Count + 1, c.Index) : (1, i);
        var countB = new Dictionary<ulong, (int Count, int Index)>();
        for (var j = bLo; j < bHi; j++)
            countB[b[j]] = countB.TryGetValue(b[j], out var c) ? (c.Count + 1, c.Index) : (1, j);
        ct.ThrowIfCancellationRequested();

        var candidates = countA.Where(kv => kv.Value.Count == 1 && countB.TryGetValue(kv.Key, out var cb) && cb.Count == 1)
            .Select(kv => (A: kv.Value.Index, B: countB[kv.Key].Index))
            .OrderBy(p => p.A)
            .ToList();
        var anchors = LongestIncreasing(candidates);
        if (anchors.Count == 0)
        {
            Positional(aLo, aHi, bLo, bHi, steps);
            return;
        }

        var (pa, pb) = (aLo, bLo);
        foreach (var (ia, ib) in anchors)
        {
            ct.ThrowIfCancellationRequested();
            AlignRange(a, pa, ia, b, pb, ib, steps, allowAnchors: false, ct);
            steps.Add((ia, ib));
            (pa, pb) = (ia + 1, ib + 1);
        }
        AlignRange(a, pa, aHi, b, pb, bHi, steps, allowAnchors: false, ct);
    }

    /// <summary>The longest subsequence of <paramref name="pairs"/> (sorted by A) whose B increases (n log n).</summary>
    private static List<(int A, int B)> LongestIncreasing(List<(int A, int B)> pairs)
    {
        var tails = new List<int>(); // index into pairs of the smallest tail of each length
        var previous = new int[pairs.Count];
        for (var k = 0; k < pairs.Count; k++)
        {
            int lo = 0, hi = tails.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (pairs[tails[mid]].B < pairs[k].B) lo = mid + 1; else hi = mid;
            }
            previous[k] = lo > 0 ? tails[lo - 1] : -1;
            if (lo == tails.Count) tails.Add(k); else tails[lo] = k;
        }
        var result = new List<(int A, int B)>(tails.Count);
        for (var k = tails.Count == 0 ? -1 : tails[^1]; k >= 0; k = previous[k]) result.Add(pairs[k]);
        result.Reverse();
        return result;
    }

    /// <summary>
    /// Pairs the unmatched <paramref name="older"/> and <paramref name="newer"/> pages of one stretch (each in page order)
    /// so that the total <paramref name="similarity"/> is highest, order kept, pairing only pages at least
    /// <see cref="MinPairSimilarity"/> alike; the others stay deleted / inserted. A stretch longer than
    /// <see cref="MaxGapForSimilarity"/> on either side is paired by position without measuring.
    /// </summary>
    public static List<(int? A, int? B)> PairGap(IReadOnlyList<int> older, IReadOnlyList<int> newer, Func<int, int, double> similarity,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(older);
        ArgumentNullException.ThrowIfNull(newer);
        ArgumentNullException.ThrowIfNull(similarity);
        var steps = new List<(int? A, int? B)>(older.Count + newer.Count);
        var (n, m) = (older.Count, newer.Count);
        if (n == 0 || m == 0 || n > MaxGapForSimilarity || m > MaxGapForSimilarity)
        {
            var pairs = n > MaxGapForSimilarity || m > MaxGapForSimilarity ? Math.Min(n, m) : 0;
            for (var k = 0; k < pairs; k++) steps.Add((older[k], newer[k]));
            for (var i = pairs; i < n; i++) steps.Add((older[i], null));
            for (var j = pairs; j < m; j++) steps.Add((null, newer[j]));
            return steps;
        }

        var sim = new double[n, m];
        for (var i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            for (var j = 0; j < m; j++)
                sim[i, j] = similarity(older[i], newer[j]);
        }
        var best = new double[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
            {
                var skip = Math.Max(best[i + 1, j], best[i, j + 1]);
                best[i, j] = sim[i, j] >= MinPairSimilarity ? Math.Max(skip, sim[i, j] + best[i + 1, j + 1]) : skip;
            }

        var (x, y) = (0, 0);
        while (x < n && y < m)
        {
            if (sim[x, y] >= MinPairSimilarity && best[x, y] == sim[x, y] + best[x + 1, y + 1]) steps.Add((older[x++], newer[y++]));
            else if (best[x, y] == best[x + 1, y]) steps.Add((older[x++], null));
            else steps.Add((null, newer[y++]));
        }
        for (; x < n; x++) steps.Add((older[x], null));
        for (; y < m; y++) steps.Add((null, newer[y]));
        return steps;
    }
}
