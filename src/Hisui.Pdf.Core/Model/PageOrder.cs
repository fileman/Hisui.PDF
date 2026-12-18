namespace Hisui.Pdf.Core.Model;

/// <summary>Page permutations for moving a selection of pages (indices are positions in the document).</summary>
public static class PageOrder
{
    /// <summary>
    /// The order that moves the pages at <paramref name="indices"/> (in document order, as one block) to just before
    /// the page now at <paramref name="insertBefore"/> (<paramref name="count"/> = after the last page), and the block's
    /// indices in that order. <c>Order[i]</c> is the current index of the page that ends up at i.
    /// </summary>
    public static (IReadOnlyList<int> Order, IReadOnlyList<int> Moved) MoveBlock(int count, IReadOnlyList<int> indices, int insertBefore)
    {
        var selected = Validate(count, indices);
        insertBefore = Math.Clamp(insertBefore, 0, count);
        var chosen = selected.ToHashSet();
        var rest = Enumerable.Range(0, count).Where(i => !chosen.Contains(i)).ToList();
        var at = rest.Count(i => i < insertBefore);
        var order = rest.Take(at).Concat(selected).Concat(rest.Skip(at)).ToList();
        return (order, Enumerable.Range(at, selected.Count).ToList());
    }

    /// <summary>
    /// The order that moves each page at <paramref name="indices"/> one place up (<paramref name="offset"/> -1) or
    /// down (+1) past its unselected neighbour; a page already against the edge, or against a selected page that
    /// cannot move, stays. Returns the order and the selection's new indices.
    /// </summary>
    public static (IReadOnlyList<int> Order, IReadOnlyList<int> Moved) Shift(int count, IReadOnlyList<int> indices, int offset)
    {
        if (offset is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(offset), "Shift by one place: -1 or +1.");
        var chosen = Validate(count, indices).ToHashSet();
        var order = Enumerable.Range(0, count).ToArray();
        if (offset < 0)
        {
            for (var pos = 1; pos < count; pos++)
                if (chosen.Contains(order[pos]) && !chosen.Contains(order[pos - 1])) (order[pos], order[pos - 1]) = (order[pos - 1], order[pos]);
        }
        else
        {
            for (var pos = count - 2; pos >= 0; pos--)
                if (chosen.Contains(order[pos]) && !chosen.Contains(order[pos + 1])) (order[pos], order[pos + 1]) = (order[pos + 1], order[pos]);
        }
        var moved = Enumerable.Range(0, count).Where(pos => chosen.Contains(order[pos])).ToList();
        return (order, moved);
    }

    /// <summary>True when <paramref name="order"/> leaves every page where it is.</summary>
    public static bool IsIdentity(IReadOnlyList<int> order)
    {
        for (var i = 0; i < order.Count; i++)
            if (order[i] != i) return false;
        return true;
    }

    /// <summary>
    /// The fewest list moves that put a list in <paramref name="order"/> (<c>Order[i]</c> = current index of the item that
    /// ends up at i). Each move is applied in turn as <c>ObservableCollection.Move(From, To)</c>: remove at From, then
    /// insert at To. The pages of the longest run already in order stay where they are, and every other page moves once.
    /// Moving a block of k pages therefore takes at most k moves, however many pages it passes. Putting every page
    /// where it belongs from the top down took one move per page passed: moving the first page to the end of a
    /// 500-page document raised 499 move notifications.
    /// </summary>
    public static IReadOnlyList<(int From, int To)> Moves(IReadOnlyList<int> order)
    {
        ArgumentNullException.ThrowIfNull(order);
        var n = order.Count;
        var stays = LongestIncreasingRun(order);
        var current = Enumerable.Range(0, n).ToList(); // current[k]: the original index of the item now at k
        var moves = new List<(int From, int To)>();
        // In final-position order: everything before position f is then already in its final relative order (stayed, or
        // moved earlier), so the item for f goes just after the item for f - 1. Items not yet moved are in between
        // anywhere, as each of them moves later.
        for (var f = 0; f < n; f++)
        {
            if (stays[f]) continue;
            var from = current.IndexOf(order[f]);
            current.RemoveAt(from);
            var to = f == 0 ? 0 : current.IndexOf(order[f - 1]) + 1;
            current.Insert(to, order[f]);
            moves.Add((from, to));
        }
        return moves;
    }

    // Marks (by final position) one longest increasing subsequence of order: O(n log n), patience sorting.
    private static bool[] LongestIncreasingRun(IReadOnlyList<int> order)
    {
        var n = order.Count;
        var tails = new List<int>(); // tails[len - 1]: final position ending the best run of that length so far
        var previous = new int[n];
        for (var f = 0; f < n; f++)
        {
            int lo = 0, hi = tails.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (order[tails[mid]] < order[f]) lo = mid + 1; else hi = mid;
            }
            previous[f] = lo == 0 ? -1 : tails[lo - 1];
            if (lo == tails.Count) tails.Add(f); else tails[lo] = f;
        }
        var stays = new bool[n];
        for (var f = tails.Count == 0 ? -1 : tails[^1]; f >= 0; f = previous[f]) stays[f] = true;
        return stays;
    }

    /// <summary>The distinct indices in ascending order; throws when one is outside the document.</summary>
    internal static List<int> Validate(int count, IReadOnlyList<int> indices)
    {
        ArgumentNullException.ThrowIfNull(indices);
        var sorted = indices.Distinct().Order().ToList();
        if (sorted.Count > 0 && (sorted[0] < 0 || sorted[^1] >= count))
            throw new ArgumentOutOfRangeException(nameof(indices), $"Page indices must be within 0..{count - 1}.");
        return sorted;
    }
}
