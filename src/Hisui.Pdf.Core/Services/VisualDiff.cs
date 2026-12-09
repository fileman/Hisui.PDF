using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Pixel comparison of two pages rendered at the same resolution, on their union box (both anchored top-left; outside a
/// page counts as white paper).
/// <para>A pixel changed when its colour can't be explained by the other image around it: each channel must lie within
/// the other image's 3×3 neighbourhood range widened by <see cref="Tolerance"/>, both ways. Anti-aliased edges moved by
/// less than a pixel (the same content placed a fraction of a point apart, re-encoded, or rendered by another producer)
/// stay within that range; ink that appears or disappears does not. A pixel outside that range still passes when the
/// 3×3 means of both images agree within the tolerance (the ink is there, spread over the next pixel: a thin line
/// straddling two pixels).</para>
/// <para>Changed pixels are counted in <see cref="CellPixels"/>-pixel cells; a cell with at least
/// <see cref="MinPixelsPerCell"/> changed pixels is changed. Changed cells up to one empty cell apart merge into one
/// region (letters of a word, words of a line); past <c>maxRegions</c> the grid is coarsened (2×) until they fit.</para>
/// </summary>
internal static class VisualDiff
{
    /// <summary>Per-channel tolerance (of 255) beyond the neighbourhood range.</summary>
    internal const int Tolerance = 40;

    /// <summary>Cell size in pixels (at 100 DPI about 2 mm).</summary>
    internal const int CellPixels = 8;

    /// <summary>Changed pixels a cell needs to count as changed (a lone pixel is noise).</summary>
    internal const int MinPixelsPerCell = 2;

    /// <summary>Changed regions (in points: pixels / <paramref name="pixelsPerPoint"/>) and the changed share of the union box.</summary>
    public static (List<DiffRegion> Regions, double ChangedRatio) Compare(RenderedPage a, RenderedPage b, double pixelsPerPoint, int maxRegions,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        var width = Math.Max(a.Width, b.Width);
        var height = Math.Max(a.Height, b.Height);
        var gw = (width + CellPixels - 1) / CellPixels;
        var gh = (height + CellPixels - 1) / CellPixels;
        var counts = new int[gw * gh];

        for (var y = 0; y < height; y++)
        {
            if ((y & 31) == 0) ct.ThrowIfCancellationRequested();
            // Identical rows (most of an unchanged page) hold no changed pixel: one vectorised compare instead of each pixel.
            if (a.Width == width && b.Width == width && y < a.Height && y < b.Height
                && a.Bgra.AsSpan(y * a.Stride, width * 4).SequenceEqual(b.Bgra.AsSpan(y * b.Stride, width * 4)))
                continue;
            var rowCell = y / CellPixels * gw;
            for (var x = 0; x < width; x++)
            {
                var pa = Pixel(a, x, y);
                var pb = Pixel(b, x, y);
                if (Close(pa, pb)) continue;
                if (Explained(pa, b, x, y) && Explained(pb, a, x, y)) continue;
                if (MeansClose(a, b, x, y)) continue;
                counts[rowCell + x / CellPixels]++;
            }
        }

        var changed = new bool[gw * gh];
        var changedCount = 0;
        for (var k = 0; k < counts.Length; k++)
            if (counts[k] >= MinPixelsPerCell) { changed[k] = true; changedCount++; }
        if (changedCount == 0) return ([], 0);

        var cell = CellPixels;
        var boxes = Label(changed, gw, gh);
        while (boxes.Count > Math.Max(1, maxRegions))
        {
            ct.ThrowIfCancellationRequested();
            (changed, gw, gh) = Coarsen(changed, gw, gh);
            cell *= 2;
            boxes = Label(changed, gw, gh);
        }

        var scale = 1 / pixelsPerPoint;
        var (maxX, maxY) = (width * scale, height * scale);
        var regions = boxes
            .Select(r => new DiffRegion(
                r.X0 * cell * scale, r.Y0 * cell * scale,
                Math.Min(maxX, (r.X1 + 1) * cell * scale), Math.Min(maxY, (r.Y1 + 1) * cell * scale)))
            .OrderBy(r => r.Top).ThenBy(r => r.Left)
            .ToList();
        return (regions, (double)changedCount / counts.Length);
    }

    /// <summary>The pixel as 0x00RRGGBB; white outside the image.</summary>
    private static int Pixel(RenderedPage page, int x, int y)
    {
        if (x >= page.Width || y >= page.Height) return 0xFFFFFF;
        var i = y * page.Stride + x * 4;
        var p = page.Bgra;
        return (p[i + 2] << 16) | (p[i + 1] << 8) | p[i];
    }

    private static bool Close(int p, int q) =>
        Math.Abs((p >> 16) - (q >> 16)) <= Tolerance
        && Math.Abs(((p >> 8) & 0xFF) - ((q >> 8) & 0xFF)) <= Tolerance
        && Math.Abs((p & 0xFF) - (q & 0xFF)) <= Tolerance;

    /// <summary>Each channel of <paramref name="p"/> lies within the range of <paramref name="other"/>'s 3×3 neighbourhood
    /// around (x, y), widened by <see cref="Tolerance"/>.</summary>
    private static bool Explained(int p, RenderedPage other, int x, int y)
    {
        int minR = 255, minG = 255, minB = 255, maxR = 0, maxG = 0, maxB = 0;
        for (var dy = -1; dy <= 1; dy++)
        {
            var yy = y + dy;
            if (yy < 0) continue;
            for (var dx = -1; dx <= 1; dx++)
            {
                var xx = x + dx;
                if (xx < 0) continue;
                var q = Pixel(other, xx, yy);
                int r = q >> 16, g = (q >> 8) & 0xFF, bl = q & 0xFF;
                if (r < minR) minR = r;
                if (r > maxR) maxR = r;
                if (g < minG) minG = g;
                if (g > maxG) maxG = g;
                if (bl < minB) minB = bl;
                if (bl > maxB) maxB = bl;
            }
        }
        int pr = p >> 16, pg = (p >> 8) & 0xFF, pb = p & 0xFF;
        return pr >= minR - Tolerance && pr <= maxR + Tolerance
            && pg >= minG - Tolerance && pg <= maxG + Tolerance
            && pb >= minB - Tolerance && pb <= maxB + Tolerance;
    }

    /// <summary>The 3×3 means around (x, y) agree within <see cref="Tolerance"/> per channel: ink moved by a fraction of a
    /// pixel is still there. Catches what <see cref="Explained"/> misses: a thin line whose one fully covered pixel
    /// becomes two half-covered ones.</summary>
    private static bool MeansClose(RenderedPage a, RenderedPage b, int x, int y)
    {
        int ra = 0, ga = 0, ba = 0, rb = 0, gb = 0, bb = 0;
        for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                int xx = x + dx, yy = y + dy;
                var p = xx < 0 || yy < 0 ? 0xFFFFFF : Pixel(a, xx, yy);
                var q = xx < 0 || yy < 0 ? 0xFFFFFF : Pixel(b, xx, yy);
                ra += p >> 16; ga += (p >> 8) & 0xFF; ba += p & 0xFF;
                rb += q >> 16; gb += (q >> 8) & 0xFF; bb += q & 0xFF;
            }
        const int Limit = 9 * Tolerance;
        return Math.Abs(ra - rb) <= Limit && Math.Abs(ga - gb) <= Limit && Math.Abs(ba - bb) <= Limit;
    }

    /// <summary>Bounding boxes (in cells) of the groups of changed cells, a cell joining a group within 2 cells of it.</summary>
    private static List<(int X0, int Y0, int X1, int Y1)> Label(bool[] changed, int gw, int gh)
    {
        const int Reach = 2;
        var seen = new bool[changed.Length];
        var boxes = new List<(int, int, int, int)>();
        var queue = new Queue<int>();
        for (var start = 0; start < changed.Length; start++)
        {
            if (!changed[start] || seen[start]) continue;
            seen[start] = true;
            queue.Enqueue(start);
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
            while (queue.Count > 0)
            {
                var k = queue.Dequeue();
                int cx = k % gw, cy = k / gw;
                x0 = Math.Min(x0, cx); y0 = Math.Min(y0, cy); x1 = Math.Max(x1, cx); y1 = Math.Max(y1, cy);
                for (var ny = Math.Max(0, cy - Reach); ny <= Math.Min(gh - 1, cy + Reach); ny++)
                    for (var nx = Math.Max(0, cx - Reach); nx <= Math.Min(gw - 1, cx + Reach); nx++)
                    {
                        var n = ny * gw + nx;
                        if (changed[n] && !seen[n]) { seen[n] = true; queue.Enqueue(n); }
                    }
            }
            boxes.Add((x0, y0, x1, y1));
        }
        return boxes;
    }

    private static (bool[] Grid, int Width, int Height) Coarsen(bool[] grid, int gw, int gh)
    {
        var (w, h) = ((gw + 1) / 2, (gh + 1) / 2);
        var result = new bool[w * h];
        for (var y = 0; y < gh; y++)
            for (var x = 0; x < gw; x++)
                if (grid[y * gw + x]) result[y / 2 * w + x / 2] = true;
        return (result, w, h);
    }
}
