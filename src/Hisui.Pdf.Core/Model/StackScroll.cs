namespace Hisui.Pdf.Core.Model;

/// <summary>
/// Where the top of the viewport sits in a stack of pages (or two-page rows): before the first item
/// (<see cref="Index"/> -1, <see cref="Within"/> = pixels into the leading margin), inside item <see cref="Index"/>
/// (<see cref="Within"/> = the fraction of its height above the viewport top), or in the gap after it
/// (<see cref="InGap"/>, <see cref="Within"/> = pixels into the gap).
/// </summary>
public readonly record struct StackAnchor(int Index, double Within, bool InGap);

/// <summary>
/// Keeps the reading position of a vertically scrolled stack when its zoom changes. Each item is
/// <c>height x zoom</c> tall and followed by a fixed <c>gap</c>; a fixed <c>leading</c> margin comes first. Neither the
/// gap nor the margin zoom, so scaling the scroll offset by new / old zoom drifts by one gap per item above the viewport:
/// the anchor is found at the old zoom and put back at the new one instead.
/// </summary>
public static class StackScroll
{
    /// <summary>The anchor at scroll offset <paramref name="offset"/>; <paramref name="heights"/> are the items' unzoomed
    /// heights in order.</summary>
    public static StackAnchor Find(double offset, double zoom, IReadOnlyList<double> heights, double leading, double gap)
    {
        if (offset < leading || zoom <= 0) return new StackAnchor(-1, Math.Clamp(offset, 0, leading), false);
        var y = leading;
        for (var i = 0; i < heights.Count; i++)
        {
            var h = Math.Max(0, heights[i]) * zoom;
            if (offset < y + h) return new StackAnchor(i, h > 0 ? (offset - y) / h : 0, false);
            if (offset < y + h + gap || i == heights.Count - 1) return new StackAnchor(i, offset - y - h, true);
            y += h + gap;
        }
        return new StackAnchor(-1, leading, false); // no items
    }

    /// <summary>The scroll offset that puts <paramref name="anchor"/> at the top of the viewport at <paramref name="zoom"/>.</summary>
    public static double OffsetOf(StackAnchor anchor, double zoom, IReadOnlyList<double> heights, double leading, double gap)
    {
        if (anchor.Index < 0 || anchor.Index >= heights.Count) return Math.Max(0, Math.Min(anchor.Within, leading));
        var y = leading;
        for (var i = 0; i < anchor.Index; i++) y += Math.Max(0, heights[i]) * zoom + gap;
        var h = Math.Max(0, heights[anchor.Index]) * zoom;
        return anchor.InGap ? y + h + anchor.Within : y + anchor.Within * h;
    }

    /// <summary>How far below the top of item <see cref="StackAnchor.Index"/> the anchor lies at <paramref name="zoom"/>.</summary>
    public static double OffsetInItem(StackAnchor anchor, double height, double zoom) =>
        anchor.InGap ? Math.Max(0, height) * zoom + anchor.Within : anchor.Within * Math.Max(0, height) * zoom;

    /// <summary>The offset at <paramref name="newZoom"/> showing what <paramref name="offset"/> showed at
    /// <paramref name="oldZoom"/>.</summary>
    public static double Rescale(double offset, double oldZoom, double newZoom, IReadOnlyList<double> heights, double leading, double gap) =>
        OffsetOf(Find(offset, oldZoom, heights, leading, gap), newZoom, heights, leading, gap);
}
