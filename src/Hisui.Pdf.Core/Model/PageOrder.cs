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
