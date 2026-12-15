namespace Hisui.Pdf.Core.Model;

/// <summary>A point in normalised visual page coordinates (0..1, top-left origin), like <see cref="PdfRect"/>.</summary>
public readonly record struct PdfPoint(double X, double Y);

/// <summary>
/// The point geometry of a markup annotation in normalised visual page coordinates, compared by value: the two ends of a
/// line, the vertices of a polygon, each stroke of an ink drawing, or the four corners (top-left, top-right, bottom-left,
/// bottom-right) of each line a text markup covers.
/// </summary>
public sealed class PdfStrokes : IEquatable<PdfStrokes>
{
    public PdfStrokes(IEnumerable<IEnumerable<PdfPoint>> strokes) =>
        Strokes = strokes.Select(s => (IReadOnlyList<PdfPoint>)s.ToArray()).Where(s => s.Count > 0).ToArray();

    public IReadOnlyList<IReadOnlyList<PdfPoint>> Strokes { get; }

    public IEnumerable<PdfPoint> Points => Strokes.SelectMany(s => s);

    /// <summary>The smallest rect holding every point (zero width or height for a straight horizontal or vertical line).</summary>
    public PdfRect Bounds => Strokes.Count == 0
        ? default
        : new PdfRect(Points.Min(p => p.X), Points.Min(p => p.Y), Points.Max(p => p.X), Points.Max(p => p.Y));

    /// <summary>
    /// Maps every point from <paramref name="from"/> to <paramref name="to"/> (a move, or a move and resize). Along an axis
    /// where <paramref name="from"/> has no extent the points only shift with the rect's edge.
    /// </summary>
    public PdfStrokes Map(PdfRect from, PdfRect to) =>
        new(Strokes.Select(s => s.Select(p => new PdfPoint(
            PdfRect.MapAxis(p.X, from.Left, from.Width, to.Left, to.Width),
            PdfRect.MapAxis(p.Y, from.Top, from.Height, to.Top, to.Height)))));

    /// <summary>
    /// Text-markup quads for a drag from <paramref name="from"/> to <paramref name="to"/> over <paramref name="words"/>
    /// (reading order, as extracted): like a text selection, every word from the one nearest the start to the one nearest
    /// the end, one quad (top-left, top-right, bottom-left, bottom-right) per line. Null when no word comes within
    /// <paramref name="slopX"/>/<paramref name="slopY"/> of the dragged rectangle, so a drag over empty space marks nothing.
    /// </summary>
    public static PdfStrokes? ForWords(IReadOnlyList<TextWord> words, PdfPoint from, PdfPoint to, double slopX = 0, double slopY = 0)
    {
        double l = Math.Min(from.X, to.X) - slopX, r = Math.Max(from.X, to.X) + slopX;
        double t = Math.Min(from.Y, to.Y) - slopY, b = Math.Max(from.Y, to.Y) + slopY;
        if (!words.Any(w => w.BoundingBox.Right >= l && w.BoundingBox.Left <= r && w.BoundingBox.Bottom >= t && w.BoundingBox.Top <= b))
            return null;

        int Nearest(PdfPoint p)
        {
            var (best, bestDist) = (0, double.MaxValue);
            for (var i = 0; i < words.Count; i++)
            {
                var box = words[i].BoundingBox;
                var dx = p.X < box.Left ? box.Left - p.X : p.X > box.Right ? p.X - box.Right : 0;
                var dy = p.Y < box.Top ? box.Top - p.Y : p.Y > box.Bottom ? p.Y - box.Bottom : 0;
                var d = dy * 4 + dx; // vertical distance dominates: the pointer stays on its own line
                if (d < bestDist) (best, bestDist) = (i, d);
            }
            return best;
        }

        var (a, z) = (Nearest(from), Nearest(to));
        var lines = new List<PdfRect>();
        for (var i = Math.Min(a, z); i <= Math.Max(a, z); i++)
        {
            var box = words[i].BoundingBox;
            if (lines.Count > 0)
            {
                var line = lines[^1];
                var overlap = Math.Min(line.Bottom, box.Bottom) - Math.Max(line.Top, box.Top);
                if (overlap >= 0.5 * Math.Min(line.Height, box.Height))
                {
                    lines[^1] = new PdfRect(Math.Min(line.Left, box.Left), Math.Min(line.Top, box.Top), Math.Max(line.Right, box.Right), Math.Max(line.Bottom, box.Bottom));
                    continue;
                }
            }
            lines.Add(box);
        }
        return new PdfStrokes(lines.Select(q => new[] { new PdfPoint(q.Left, q.Top), new PdfPoint(q.Right, q.Top), new PdfPoint(q.Left, q.Bottom), new PdfPoint(q.Right, q.Bottom) }));
    }

    public bool Equals(PdfStrokes? other) =>
        other is not null && Strokes.Count == other.Strokes.Count && Strokes.Zip(other.Strokes).All(p => p.First.SequenceEqual(p.Second));

    public override bool Equals(object? obj) => Equals(obj as PdfStrokes);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var p in Points) hash.Add(p);
        return hash.ToHashCode();
    }
}
