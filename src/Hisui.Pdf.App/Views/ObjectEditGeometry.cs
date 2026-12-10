using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// The arithmetic of the object-edit layer, kept apart from the control so it stays small and pure: rectangles are in
/// layer pixels (left, top, right, bottom; y down), the page is <c>width × height</c> pixels, and object bounds come
/// normalised (0..1, top-left origin, the page's /Rotate applied) as the service lists them. The session rotation and the
/// zoom are the layer's own layout transform and size, so nothing here turns or scales anything else.
/// </summary>
internal static class ObjectEditGeometry
{
    /// <summary>A rectangle in layer pixels.</summary>
    internal readonly record struct Box(double Left, double Top, double Right, double Bottom)
    {
        public double Width => Right - Left;
        public double Height => Bottom - Top;

        public bool Contains(double x, double y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
    }

    /// <summary><paramref name="r"/> on a page of <paramref name="width"/> × <paramref name="height"/> pixels.</summary>
    public static Box ToPixels(PdfRect r, double width, double height) =>
        new(r.Left * width, r.Top * height, r.Right * width, r.Bottom * height);

    /// <summary><paramref name="b"/> back in normalised page units.</summary>
    public static PdfRect ToNormalized(Box b, double width, double height) =>
        new(b.Left / width, b.Top / height, b.Right / width, b.Bottom / height);

    /// <summary><paramref name="b"/> grown about its centre to at least <paramref name="min"/> pixels on each side, so a
    /// hairline or a dot can still be pointed at and seen.</summary>
    public static Box AtLeast(Box b, double min)
    {
        var (l, r) = b.Width >= min ? (b.Left, b.Right) : ((b.Left + b.Right - min) / 2, (b.Left + b.Right + min) / 2);
        var (t, bo) = b.Height >= min ? (b.Top, b.Bottom) : ((b.Top + b.Bottom - min) / 2, (b.Top + b.Bottom + min) / 2);
        return new Box(l, t, r, bo);
    }

    /// <summary>
    /// The objects under (<paramref name="x"/>, <paramref name="y"/>), topmost first: objects are listed in drawing order,
    /// so a later one paints over an earlier one. Boxes thinner than twice <paramref name="tolerance"/> are grown to it.
    /// </summary>
    public static List<int> HitsAt(IReadOnlyList<PdfRect> bounds, double width, double height, double x, double y, double tolerance)
    {
        var hits = new List<int>();
        if (!(width > 0 && height > 0)) return hits;
        for (var i = bounds.Count - 1; i >= 0; i--)
            if (AtLeast(ToPixels(bounds[i], width, height), 2 * tolerance).Contains(x, y)) hits.Add(i);
        return hits;
    }

    /// <summary>
    /// What a click selects: the topmost object under the pointer, or, when the click lands on the object already selected,
    /// the one under it (after the bottom one, the topmost again). Null when nothing is under the pointer.
    /// </summary>
    public static int? Pick(IReadOnlyList<int> hitsTopmostFirst, int? selected)
    {
        if (hitsTopmostFirst.Count == 0) return null;
        if (selected is not { } current) return hitsTopmostFirst[0];
        var at = IndexOf(hitsTopmostFirst, current);
        return at < 0 ? hitsTopmostFirst[0] : hitsTopmostFirst[(at + 1) % hitsTopmostFirst.Count];
    }

    private static int IndexOf(IReadOnlyList<int> list, int value)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i] == value) return i;
        return -1;
    }

    /// <summary>Corners of a box, clockwise from the top left.</summary>
    public enum Corner { TopLeft, TopRight, BottomRight, BottomLeft }

    public static (double X, double Y) CornerPoint(Box b, Corner c) => c switch
    {
        Corner.TopLeft => (b.Left, b.Top),
        Corner.TopRight => (b.Right, b.Top),
        Corner.BottomRight => (b.Right, b.Bottom),
        _ => (b.Left, b.Bottom),
    };

    /// <summary>The corner handle of <paramref name="b"/> under (<paramref name="x"/>, <paramref name="y"/>), when one is
    /// within <paramref name="reach"/> pixels on both axes; the nearest one when handles overlap on a tiny box.</summary>
    public static Corner? CornerAt(Box b, double x, double y, double reach)
    {
        Corner? best = null;
        var bestDistance = double.MaxValue;
        foreach (var c in (ReadOnlySpan<Corner>)[Corner.TopLeft, Corner.TopRight, Corner.BottomRight, Corner.BottomLeft])
        {
            var (cx, cy) = CornerPoint(b, c);
            var (dx, dy) = (Math.Abs(x - cx), Math.Abs(y - cy));
            if (dx > reach || dy > reach) continue;
            var distance = dx * dx + dy * dy;
            if (distance < bestDistance) (best, bestDistance) = (c, distance);
        }
        return best;
    }

    /// <summary>
    /// <paramref name="origin"/> moved by (<paramref name="dx"/>, <paramref name="dy"/>), kept so that at least
    /// <paramref name="keep"/> pixels of it (or all of it, when smaller) stay on the page: an object entirely off the visible
    /// page is refused by the service, and could no longer be picked up again here.
    /// </summary>
    public static Box Moved(Box origin, double dx, double dy, double width, double height, double keep)
    {
        var kx = Math.Min(keep, origin.Width);
        var ky = Math.Min(keep, origin.Height);
        var left = Math.Clamp(origin.Left + dx, Math.Min(kx - origin.Width, origin.Left), Math.Max(width - kx, origin.Left));
        var top = Math.Clamp(origin.Top + dy, Math.Min(ky - origin.Height, origin.Top), Math.Max(height - ky, origin.Top));
        return new Box(left, top, left + origin.Width, top + origin.Height);
    }

    /// <summary>
    /// <paramref name="origin"/> resized by dragging its <paramref name="corner"/> by (<paramref name="dx"/>,
    /// <paramref name="dy"/>): the opposite corner stays where it is, the box never flips over it and keeps at least
    /// <paramref name="min"/> pixels a side. With <paramref name="keepAspect"/> both sides scale by the same factor: the
    /// one of the side the pointer changes more (in proportion), so a drag along either axis grows or shrinks the box.
    /// </summary>
    public static Box ResizedByCorner(Box origin, Corner corner, double dx, double dy, bool keepAspect, double min)
    {
        var right = corner is Corner.TopRight or Corner.BottomRight; // the dragged corner is on the right
        var bottom = corner is Corner.BottomRight or Corner.BottomLeft;
        var (fixedX, fixedY) = CornerPoint(origin, Opposite(corner));
        var (movedX, movedY) = CornerPoint(origin, corner);
        var w = Math.Max(min, (right ? 1 : -1) * (movedX + dx - fixedX));
        var h = Math.Max(min, (bottom ? 1 : -1) * (movedY + dy - fixedY));
        if (keepAspect && origin.Width > 0 && origin.Height > 0)
        {
            var (sx, sy) = (w / origin.Width, h / origin.Height);
            var scale = Math.Abs(sx - 1) >= Math.Abs(sy - 1) ? sx : sy;
            scale = Math.Max(scale, Math.Max(min / origin.Width, min / origin.Height));
            (w, h) = (origin.Width * scale, origin.Height * scale);
        }
        var left = right ? fixedX : fixedX - w;
        var top = bottom ? fixedY : fixedY - h;
        return new Box(left, top, left + w, top + h);
    }

    private static Corner Opposite(Corner c) => (Corner)(((int)c + 2) % 4);

    /// <summary>
    /// Which objects get an outline when there are more than <paramref name="cap"/>: the editable ones first, then the
    /// others, each in drawing order. Indices into <paramref name="editable"/>, ascending within each group.
    /// </summary>
    public static int[] OutlinesToDraw(IReadOnlyList<bool> editable, int cap)
    {
        if (editable.Count <= cap) return Enumerable.Range(0, editable.Count).ToArray();
        var drawn = new List<int>(cap);
        for (var pass = 0; pass < 2 && drawn.Count < cap; pass++)
            for (var i = 0; i < editable.Count && drawn.Count < cap; i++)
                if (editable[i] == (pass == 0)) drawn.Add(i);
        return drawn.ToArray();
    }
}
