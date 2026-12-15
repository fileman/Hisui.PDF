using System.Globalization;
using System.Text;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using PigRect = UglyToad.PdfPig.Core.PdfRectangle;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Heuristic form-field detection over PdfPig letters and paths. Works in raw page space (y up, /Rotate
/// removed) and rotates the resulting rects back to the rendered orientation.
/// Rules: underscore runs → text fields; symbol-font box glyphs → check boxes; grids of small painted boxes
/// (≥ 6 on a page) → white or unpainted cells holding no data become text fields named from row label + rotated column
/// header, unless their table is data (every column mostly filled in).
/// </summary>
internal sealed class PdfFormDetector : IPdfFormDetector
{
    private const double LineTolerance = 2.5;      // pt: letters within this baseline distance share a line
    private const double MinUnderscoreRun = 24;    // pt
    private const double MaxUnderscoreGap = 6;     // pt between "__ __" groups
    private const double MaxLabelGap = 14;         // pt between label letters
    private const int MinCellsForGrid = 6;

    public Task<IReadOnlyList<FormFieldSpec>> DetectFieldsAsync(byte[] pdf, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run<IReadOnlyList<FormFieldSpec>>(() =>
        {
            var (flat, rotations) = PageGeometry.Unrotate(pdf);
            var (existingRects, usedNames) = ReadExisting(flat);

            var result = new List<FormFieldSpec>();
            using var doc = UglyToad.PdfPig.PdfDocument.Open(flat);
            foreach (var page in doc.GetPages())
            {
                ct.ThrowIfCancellationRequested();
                var pageIndex = page.Number - 1;
                var turn = pageIndex < rotations.Length ? rotations[pageIndex] : 0;
                var taken = existingRects.TryGetValue(pageIndex, out var r) ? r : [];

                var candidates = new List<Candidate>();
                var letters = page.Letters.Select((l, i) => new L(l, i)).ToList();
                DetectUnderscores(letters, candidates);
                DetectCheckBoxes(letters, candidates);
                DetectGridCells(page, letters, candidates, ct);
                DetectRuledCells(page, letters, candidates);

                // A field lies on the page: cells reaching past its edge are clipped artwork.
                var pageSpecs = candidates
                    .Where(c => c.Rect.Left >= -1 && c.Rect.Bottom >= -1 && c.Rect.Right <= page.Width + 1 && c.Rect.Top <= page.Height + 1)
                    .Where(c => !Overlaps(c.Rect, taken))
                    .Select(c => (Candidate: c,
                                  Rect: Normalize(c.Rect, page.Width, page.Height).RotateClockwise(turn),
                                  Extent: Normalize(c.Extent, page.Width, page.Height).RotateClockwise(turn)));

                // Tab order = reading order of the page as rendered: columns first, then rows left to right.
                foreach (var (c, rect, _) in ReadingOrder.Sort(pageSpecs, x => x.Extent, x => x.Rect))
                    result.Add(new FormFieldSpec
                    {
                        PageIndex = pageIndex,
                        Rect = rect,
                        Type = c.Type,
                        Name = Unique(usedNames, c.Name),
                        Tooltip = c.Tooltip,
                    });
            }
            return result;
        }, ct);
    }

    // ── detection rules ──────────────────────────────────────────────────────

    private static void DetectUnderscores(List<L> letters, List<Candidate> output)
    {
        foreach (var line in Lines(letters.Where(l => l.Horizontal)))
        {
            var visible = line.Where(l => !l.IsSpace).ToList();
            for (var i = 0; i < visible.Count;)
            {
                if (visible[i].Value != "_") { i++; continue; }
                var start = i;
                while (i + 1 < visible.Count && visible[i + 1].Value == "_" &&
                       visible[i + 1].Left - visible[i].Right <= MaxUnderscoreGap) i++;
                var run = visible.GetRange(start, i - start + 1);
                i++;

                var left = run[0].Left;
                var right = run[^1].Right;
                if (run.Count < 3 || right - left < MinUnderscoreRun) continue;

                var fs = run[0].FontSize;
                var bottom = run.Min(l => l.Bottom) - 2;
                var rect = new PigRect(left, bottom, right, bottom + Math.Clamp(fs * 1.1, 9, 16));

                var label = LabelBefore(line, run[0], out var labelLeft);
                var extent = rect;
                if (label.Length > 0) extent = new PigRect(Math.Min(labelLeft, rect.Left), rect.Bottom, rect.Right, rect.Top);
                else label = LabelAbove(letters, run[0].BaselineY, fs, left, right);
                output.Add(new Candidate(rect, PdfFormFieldType.Text, Sanitize(label, "Campo"), label.Length > 0 ? label : null, extent));
            }
        }
    }

    private static void DetectCheckBoxes(List<L> letters, List<Candidate> output)
    {
        var lines = Lines(letters.Where(l => l.Horizontal)).ToList();
        foreach (var box in letters.Where(l => l.IsCheckGlyph))
        {
            var side = Math.Clamp(Math.Max(box.Width, box.Height) + 2, 8, 14);
            var cx = (box.Left + box.Right) / 2;
            var cy = (box.Bottom + box.Top) / 2;
            var rect = new PigRect(cx - side / 2, cy - side / 2, cx + side / 2, cy + side / 2);

            var line = lines.FirstOrDefault(ln => Math.Abs(ln[0].BaselineY - box.BaselineY) <= LineTolerance && ln.Contains(box));
            var after = line is null
                ? []
                : line.Where(l => l.Left >= box.Right - 1 && !l.IsCheckGlyph).ToList();
            var chain = TakeChain(after).ToList();
            var text = BuildText(chain);
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var shortName = string.Join(' ', words.Take(3));
            var extent = chain.Count > 0
                ? new PigRect(rect.Left, rect.Bottom, Math.Max(rect.Right, chain.Max(l => l.Right)), rect.Top)
                : rect;
            output.Add(new Candidate(rect, PdfFormFieldType.CheckBox, "chk_" + Sanitize(shortName, "casella"),
                text.Length > 0 ? Truncate(text, 90) : null, extent));
        }
    }

    private static void DetectGridCells(Page page, List<L> letters, List<Candidate> output, CancellationToken ct)
    {
        // Painted cells: white fills are fields; other non-black fills (grey = "not fillable") only shape the grid.
        // A cell is a painted box: curved or slanted fills (glyphs drawn as outlines, icons, printer's marks) are artwork.
        var painted = new List<(PigRect Rect, bool White)>();
        foreach (var path in page.Paths)
        {
            if (!path.IsFilled || FillRgb(path) is not (var r, var g, var b)) continue;
            if (r + g + b < 1.5) continue; // black grid lines, dark fills
            foreach (var sub in path)
            {
                if (Box(sub) is not { } bb) continue;
                if (bb.Width is < 8 or > 70 || bb.Height is < 5 or > 30) continue;
                painted.Add((bb, r >= 0.98 && g >= 0.98 && b >= 0.98));
            }
        }

        // The same cell is often painted twice (outer + inset); keep the outer one.
        var kept = new List<(PigRect Rect, bool White)>();
        foreach (var c in painted.OrderByDescending(c => c.Rect.Width * c.Rect.Height))
        {
            var cx = (c.Rect.Left + c.Rect.Right) / 2;
            var cy = (c.Rect.Bottom + c.Rect.Top) / 2;
            if (!kept.Any(k => cx >= k.Rect.Left && cx <= k.Rect.Right && cy >= k.Rect.Bottom && cy <= k.Rect.Top)) kept.Add(c);
        }
        // A grid of grey cells alone qualifies: its white cells are often left unpainted.
        if (kept.Count < MinCellsForGrid) return;
        var horizontal = letters.Where(l => l.Horizontal && !l.IsSpace).ToList();
        var visible = letters.Where(l => !l.IsSpace).ToList();
        // Fillable-looking cells: painted white, or blank (below). Holding data marks a data cell, not a blank to fill.
        var open = kept.Where(c => c.White).Select(c => c.Rect).ToList();

        // Blank (unpainted) cells are the white of the page: recover them from the row × column lattice
        // spanned by the painted cells.
        var columns = Cluster(kept.Select(c => (c.Rect.Left, c.Rect.Right)));
        var rowsLattice = Cluster(kept.Select(c => (c.Rect.Bottom, c.Rect.Top)));
        // Side-by-side tables ("halves"): runs of lattice columns separated by a wide gutter. A row label sits
        // between the previous half and this one, however many grey columns precede the first white cell.
        var halfOf = new int[columns.Count];
        var halfLeft = new List<double>();
        var halfRight = new List<double>();
        for (var ci = 0; ci < columns.Count; ci++)
        {
            if (ci == 0 || columns[ci].Lo - columns[ci - 1].Hi > 30)
            {
                halfLeft.Add(columns[ci].Lo);
                halfRight.Add(columns[ci].Hi);
            }
            else halfRight[^1] = columns[ci].Hi;
            halfOf[ci] = halfLeft.Count - 1;
        }

        var occupied = new HashSet<(int, int)>();
        var rowsInHalf = new HashSet<(int Half, int Row)>();
        foreach (var (rect, _) in kept)
        {
            var (ci, ri) = (NearestIndex(columns, rect.Left), NearestIndex(rowsLattice, rect.Bottom));
            occupied.Add((ci, ri));
            if (ci >= 0) rowsInHalf.Add((halfOf[ci], ri));
        }
        // A blank lattice cell counts only where its table half has painted cells on that row: a shorter
        // side-by-side table must not inherit the taller one's rows.
        for (var ci = 0; ci < columns.Count; ci++)
            for (var ri = 0; ri < rowsLattice.Count; ri++)
                if (!occupied.Contains((ci, ri)) && rowsInHalf.Contains((halfOf[ci], ri)))
                    open.Add(new PigRect(columns[ci].Lo, rowsLattice[ri].Lo, columns[ci].Hi, rowsLattice[ri].Hi));

        var cells = FormCells(open, open.Select(c => HoldsData(c, visible)).ToList(),
            open.Select(c => NearestIndex(columns, c.Left) is var ci and >= 0 ? (ci, 0) : (-1, (int)Math.Round(c.Left))).ToList(),
            kept.Select(k => k.Rect), ct);

        var rotated = letters.Where(l => !l.Horizontal).ToList();
        var headers = new Dictionary<int, string>();

        // Rows by vertical centre, split into segments wherever there is a wide gap (side-by-side tables).
        var rows = new List<List<PigRect>>();
        foreach (var cell in cells.OrderByDescending(c => (c.Bottom + c.Top) / 2))
        {
            var cy = (cell.Bottom + cell.Top) / 2;
            var row = rows.FirstOrDefault(rw => Math.Abs((rw[0].Bottom + rw[0].Top) / 2 - cy) <= 2);
            if (row is null) rows.Add(row = []);
            row.Add(cell);
        }

        foreach (var row in rows)
        {
            row.Sort((x, y) => x.Left.CompareTo(y.Left));
            var labels = new Dictionary<int, string>(); // half → row label
            foreach (var cell in row)
            {
                var ci = NearestIndex(columns, cell.Left);
                var half = ci >= 0 ? halfOf[ci] : 0;
                if (!labels.TryGetValue(half, out var rowLabel))
                {
                    var from = half > 0 ? halfRight[half - 1] : 0;
                    var to = half < halfLeft.Count ? halfLeft[half] + 1 : cell.Left + 1;
                    var low = cell.Bottom - 1;
                    var high = cell.Top + 1;
                    labels[half] = rowLabel = BuildText(horizontal
                        .Where(l => (l.Bottom + l.Top) / 2 >= low && (l.Bottom + l.Top) / 2 <= high &&
                                    l.Left >= from && l.Right <= to)
                        .OrderBy(l => l.Left)).Trim();
                }

                var key = (int)Math.Round(cell.Left);
                if (!headers.TryGetValue(key, out var header))
                    headers[key] = header = BuildText(rotated
                        .Where(l => (l.Left + l.Right) / 2 >= cell.Left && (l.Left + l.Right) / 2 <= cell.Right &&
                                    l.Bottom >= cell.Top - 1)
                        .OrderBy(l => l.Index)).Trim();

                var name = Sanitize(rowLabel, "riga") + "__" + Sanitize(header, "colonna");
                var tip = rowLabel.Length > 0 && header.Length > 0 ? $"{rowLabel} - {header}" : (rowLabel + header);
                var rect = new PigRect(cell.Left + 0.5, cell.Bottom + 0.5, cell.Right - 0.5, cell.Top - 0.5);
                // Order cells row by row inside their table half: grey columns between white cells are not a gutter.
                var extent = half < halfLeft.Count
                    ? new PigRect(halfLeft[half], rect.Bottom, halfRight[half], rect.Top)
                    : rect;
                output.Add(new Candidate(rect, PdfFormFieldType.Text, Truncate(name, 90), tip.Length > 0 ? tip : null, extent));
            }
        }
    }

    /// <summary>
    /// The open cells (painted white or blank) that are blanks of a form. A cell holding data (<paramref name="data"/>) is
    /// never a field. Cells chained by touching neighbours, painted or open, make one table. Within a table, a column
    /// (<paramref name="column"/>) holding data in most of its open cells is a data column: its empty cells are gaps in the
    /// data, not fields. A column that is mostly empty is a column to fill in, so a label column beside empty value cells,
    /// or a header row over them, does not turn a form into data; a table whose every column is a data column gives none.
    /// ponytail: a data table with a mostly-empty column (e.g. optional notes) offers that column's blanks as fields.
    /// </summary>
    private static List<PigRect> FormCells(List<PigRect> open, List<bool> data, List<(int, int)> column, IEnumerable<PigRect> painted,
        CancellationToken ct)
    {
        var nodes = open.Concat(painted).ToList();
        var parent = Enumerable.Range(0, nodes.Count).ToArray();
        int Root(int i)
        {
            while (parent[i] != i) i = parent[i] = parent[parent[i]];
            return i;
        }
        for (var i = 0; i < nodes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            for (var j = i + 1; j < nodes.Count; j++)
                if (Touch(nodes[i], nodes[j])) parent[Root(i)] = Root(j);
        }

        var dataColumns = Enumerable.Range(0, open.Count).GroupBy(i => (Root(i), column[i]))
            .Where(col => 2 * col.Count(i => data[i]) > col.Count())
            .Select(col => col.Key).ToHashSet();
        return Enumerable.Range(0, open.Count).Where(i => !data[i] && !dataColumns.Contains((Root(i), column[i])))
            .Select(i => open[i]).ToList();

        // Cells of one table sit a hairline apart; half the smaller cell side keeps a stacked table separate.
        static bool Touch(PigRect a, PigRect b)
        {
            var gap = 0.5 * Math.Min(Math.Min(a.Width, a.Height), Math.Min(b.Width, b.Height));
            return a.Left - gap <= b.Right && b.Left - gap <= a.Right && a.Bottom - gap <= b.Top && b.Bottom - gap <= a.Top;
        }
    }

    /// <summary>
    /// Whether <paramref name="cell"/> holds data: text (letter centres inside) in its writing area. Text sitting high in
    /// the cell, leaving below it at least one more line of its own height than the margin above it, is a caption over the
    /// entry (caption-above-entry layout): the cell is still a blank to fill. Measured against the text's own height, so
    /// it holds at any font size; a cell about one text line tall never leaves that room, so text in it is data.
    /// Only horizontal text can be a caption: for rotated or vertical text the cell's top band is not the top of the text.
    /// </summary>
    private static bool HoldsData(PigRect cell, List<L> visible)
    {
        var inside = visible.Where(l => (l.Left + l.Right) / 2 is var x && x > cell.Left && x < cell.Right &&
                                        (l.Bottom + l.Top) / 2 is var y && y > cell.Bottom && y < cell.Top).ToList();
        if (inside.Count == 0) return false;
        if (inside.Any(l => !l.Horizontal)) return true;
        var (top, bottom) = (inside.Max(l => l.Top), inside.Min(l => l.Bottom));
        return (bottom - cell.Bottom) - (cell.Top - top) < top - bottom;
    }

    /// <summary>
    /// The rectangle <paramref name="sub"/> outlines when it is a box: every straight edge horizontal or vertical and lying
    /// on the outline's bounding box, each corner either square or one curve joining two perpendicular sides (a rounded
    /// corner). Null for anything else: two curves in a row (ellipses, circles, glyph bowls), slanted or inner edges
    /// (glyph outlines, other polygons), more than four curves.
    /// </summary>
    private static PigRect? Box(UglyToad.PdfPig.Core.PdfSubpath sub)
    {
        const double Eps = 0.1;
        var edges = new List<(bool Curve, UglyToad.PdfPig.Core.PdfPoint From, UglyToad.PdfPig.Core.PdfPoint To)>();
        UglyToad.PdfPig.Core.PdfPoint? start = null;
        var at = default(UglyToad.PdfPig.Core.PdfPoint);
        foreach (var cmd in sub.Commands)
        {
            switch (cmd)
            {
                case UglyToad.PdfPig.Core.PdfSubpath.Move m when start is null: start = at = m.Location; break;
                case UglyToad.PdfPig.Core.PdfSubpath.Line ln when start is not null: edges.Add((false, at, ln.To)); at = ln.To; break;
                case UglyToad.PdfPig.Core.PdfSubpath.BezierCurve bc when start is not null: edges.Add((true, at, bc.EndPoint)); at = bc.EndPoint; break;
                case UglyToad.PdfPig.Core.PdfSubpath.Close: break;
                default: return null; // a second start point
            }
        }
        if (start is not { } first) return null;
        edges.Add((false, at, first)); // a fill closes the outline
        edges.RemoveAll(e => !e.Curve && Math.Abs(e.From.X - e.To.X) <= Eps && Math.Abs(e.From.Y - e.To.Y) <= Eps);
        if (edges.Count < 3 || edges.Count(e => e.Curve) > 4) return null;

        var (left, right) = (edges.Min(e => Math.Min(e.From.X, e.To.X)), edges.Max(e => Math.Max(e.From.X, e.To.X)));
        var (bottom, top) = (edges.Min(e => Math.Min(e.From.Y, e.To.Y)), edges.Max(e => Math.Max(e.From.Y, e.To.Y)));
        bool OnSide(double x) => Math.Abs(x - left) <= Eps || Math.Abs(x - right) <= Eps;
        bool OnTopOrBottom(double y) => Math.Abs(y - bottom) <= Eps || Math.Abs(y - top) <= Eps;
        for (var i = 0; i < edges.Count; i++)
        {
            var (curve, a, b) = edges[i];
            bool flatX = Math.Abs(a.X - b.X) <= Eps, flatY = Math.Abs(a.Y - b.Y) <= Eps;
            if (curve)
            {
                if (edges[(i + 1) % edges.Count].Curve || flatX || flatY) return null;
                if (!(OnSide(a.X) && OnTopOrBottom(b.Y)) && !(OnTopOrBottom(a.Y) && OnSide(b.X))) return null;
            }
            else if (flatY ? !OnTopOrBottom(a.Y) : !flatX || !OnSide(a.X)) return null;
        }
        return new PigRect(left, bottom, right, top);
    }

    /// <summary>
    /// Ruled tables (cells drawn with lines): every empty cell with header text somewhere above it in its column
    /// becomes a text field, named from the row label (text to the left) and the nearest header.
    /// ponytail: cells need 4 full borders; label|value rows with no header above are skipped.
    /// </summary>
    private static void DetectRuledCells(Page page, List<L> letters, List<Candidate> output)
    {
        const double T = 1.5;
        var cells = RuledCells(page, minWidth: 10, minHeight: 7);

        var text = letters.Where(l => !l.IsSpace && l.Value != "_").ToList();
        string TextIn(PigRect c)
        {
            var inside = text.Where(l => Center(l) is var (x, y) &&
                x >= c.Left - 1 && x <= c.Right + 1 && y >= c.Bottom - 1 && y <= c.Top + 1).ToList();
            var flat = BuildText(inside.Where(l => l.Horizontal)
                .OrderByDescending(l => (int)(l.BaselineY / LineTolerance)).ThenBy(l => l.Left));
            // Rotated column headers: content-stream order is reading order.
            return flat.Length > 0 ? flat : BuildText(inside.Where(l => !l.Horizontal).OrderBy(l => l.Index));
        }
        var content = cells.Select(c => (Cell: c, Text: TextIn(c))).ToList();

        // Grey-shaded cells mean "not fillable" (see DetectGridCells).
        var shaded = page.Paths
            .Where(p => p.IsFilled && FillRgb(p) is (var r, var g, var b) &&
                        r + g + b >= 1.5 && !(r >= 0.98 && g >= 0.98 && b >= 0.98))
            .Select(p => p.GetBoundingRectangle()).OfType<PigRect>().ToList();
        bool Shaded(PigRect c) => shaded.Any(s => s.Width >= 0.5 * c.Width && s.Height >= 0.5 * c.Height &&
            Center2(c) is var (x, y) && x >= s.Left && x <= s.Right && y >= s.Bottom && y <= s.Top);

        foreach (var (cell, t) in content.Where(c => c.Text.Length == 0 && !Shaded(c.Cell)))
        {
            // Header: texts of the cells stacked above, nearest first. Row label: nearest text cell to the left.
            var headers = new List<string>();
            var cur = cell;
            var rowNumber = 1; // blank cells between this one and the nearest header, plus one
            for (; ; )
            {
                var above = content.Where(c => Math.Abs(c.Cell.Bottom - cur.Top) <= T &&
                        Math.Min(c.Cell.Right, cur.Right) - Math.Max(c.Cell.Left, cur.Left) > 0.5 * cur.Width)
                    .Select(c => ((PigRect Cell, string Text)?)c).FirstOrDefault();
                if (above is null) break;
                cur = above.Value.Cell;
                if (above.Value.Text.Length > 0) headers.Add(above.Value.Text);
                else if (headers.Count == 0) rowNumber++;
            }
            if (headers.Count == 0) continue;

            // A column that is mostly text is a label column (side-by-side repeated table): its blanks are not fields.
            var column = content.Where(c => Math.Abs(c.Cell.Left - cell.Left) <= T && Math.Abs(c.Cell.Right - cell.Right) <= T).ToList();
            if (column.Count(c => c.Text.Length > 0) >= 0.4 * column.Count) continue;

            var rowLabel = content.Where(c => c.Text.Length > 0 && c.Cell.Right <= cell.Left + T &&
                    Math.Min(c.Cell.Top, cell.Top) - Math.Max(c.Cell.Bottom, cell.Bottom) > 0.5 * cell.Height)
                .OrderByDescending(c => c.Cell.Right).Select(c => c.Text).FirstOrDefault() ?? "";

            // No row label (header-only table): number the rows, so the first row is not the odd one without a suffix.
            var name = rowLabel.Length > 0
                ? Sanitize(rowLabel, "campo") + "__" + Sanitize(headers[0], "campo")
                : Sanitize(headers[0], "campo") + "__" + rowNumber.ToString(CultureInfo.InvariantCulture);
            var tip = string.Join(" - ", new[] { rowLabel }.Concat(Enumerable.Reverse(headers)).Where(s => s.Length > 0));
            if (rowLabel.Length == 0) tip += $" - riga {rowNumber}";
            var rect = new PigRect(cell.Left + 0.5, cell.Bottom + 0.5, cell.Right - 0.5, cell.Top - 0.5);
            if (output.Any(o => Overlaps(rect, [o.Rect]))) continue;
            output.Add(new Candidate(rect, PdfFormFieldType.Text, Truncate(name, 90), Truncate(tip, 160), rect));
        }

        static (double, double) Center(L l) => ((l.Left + l.Right) / 2, (l.Bottom + l.Top) / 2);
        static (double, double) Center2(PigRect r) => ((r.Left + r.Right) / 2, (r.Bottom + r.Top) / 2);
    }

    /// <summary>
    /// Every minimal rectangle bounded by stroked lines (table cells, separate boxes, a box divided by lines):
    /// top edge h, left edge v1, nearest right edge v2, nearest bottom edge spanning both. Raw page space.
    /// </summary>
    private static List<PigRect> RuledCells(Page page, double minWidth, double minHeight)
    {
        var hRaw = new List<(double Pos, double Lo, double Hi)>(); // y, x0, x1
        var vRaw = new List<(double Pos, double Lo, double Hi)>(); // x, y0, y1
        foreach (var path in page.Paths)
        {
            var bb = path.GetBoundingRectangle();
            if (path.IsFilled && !path.IsStroked && !(bb is { } b && (b.Width < 1.5 || b.Height < 1.5))) continue;
            foreach (var sub in path.Where(s => s.Commands.Count > 0))
            {
                var first = default(UglyToad.PdfPig.Core.PdfPoint);
                var last = first;
                foreach (var cmd in sub.Commands)
                {
                    switch (cmd)
                    {
                        case UglyToad.PdfPig.Core.PdfSubpath.Move m: first = last = m.Location; break;
                        case UglyToad.PdfPig.Core.PdfSubpath.Line ln: AddSegment(ln.From, ln.To); last = ln.To; break;
                        case UglyToad.PdfPig.Core.PdfSubpath.Close: AddSegment(last, first); last = first; break;
                    }
                }
            }
        }

        void AddSegment(UglyToad.PdfPig.Core.PdfPoint a, UglyToad.PdfPig.Core.PdfPoint b)
        {
            if (Math.Abs(a.Y - b.Y) < 0.6 && Math.Abs(a.X - b.X) >= 4) hRaw.Add(((a.Y + b.Y) / 2, Math.Min(a.X, b.X), Math.Max(a.X, b.X)));
            else if (Math.Abs(a.X - b.X) < 0.6 && Math.Abs(a.Y - b.Y) >= 4) vRaw.Add(((a.X + b.X) / 2, Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y)));
        }

        var hs = MergeLines(hRaw);
        var vs = MergeLines(vRaw);
        var cells = new List<PigRect>();
        if (hs.Count < 2 || vs.Count < 2) return cells;

        const double T = 1.5;
        foreach (var h in hs)
        {
            var down = vs.Where(v => v.Pos >= h.Lo - T && v.Pos <= h.Hi + T && v.Hi >= h.Pos - T && v.Lo < h.Pos - 4)
                .OrderBy(v => v.Pos).ToList();
            for (var i = 0; i + 1 < down.Count; i++)
            {
                var v1 = down[i];
                var v2 = down[i + 1];
                if (v2.Pos - v1.Pos < minWidth) continue;
                var bottom = hs.Where(b => b.Pos < h.Pos - 4 && b.Lo <= v1.Pos + T && b.Hi >= v2.Pos - T &&
                                           v1.Lo <= b.Pos + T && v2.Lo <= b.Pos + T)
                    .OrderByDescending(b => b.Pos).FirstOrDefault();
                if (bottom == default) continue;
                var cell = new PigRect(v1.Pos, bottom.Pos, v2.Pos, h.Pos);
                if (cell.Height >= minHeight && cell.Width >= minWidth && !cells.Any(c => Near(c, cell))) cells.Add(cell);
            }
        }
        return cells;
    }

    private static bool Near(PigRect a, PigRect b) =>
        Math.Abs(a.Left - b.Left) < 1 && Math.Abs(a.Right - b.Right) < 1 && Math.Abs(a.Top - b.Top) < 1 && Math.Abs(a.Bottom - b.Bottom) < 1;

    // ── character boxes ──────────────────────────────────────────────────────

    public Task<CellRow?> FindCellRowAsync(byte[] pdf, int pageIndex, double nx, double ny, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run<CellRow?>(() =>
        {
            var (flat, rotations) = PageGeometry.Unrotate(pdf);
            using var doc = UglyToad.PdfPig.PdfDocument.Open(flat);
            if (pageIndex < 0 || pageIndex >= doc.NumberOfPages) return null;
            var page = doc.GetPage(pageIndex + 1);
            var turn = pageIndex < rotations.Length ? rotations[pageIndex] : 0;

            // The click arrives in rendered orientation: undo /Rotate to land in the unrotated page (y up).
            var p = new PdfRect(nx, ny, nx, ny).RotateClockwise(-turn);
            if (FindCellRow(page, p.Left * page.Width, (1 - p.Top) * page.Height) is not { } row) return null;
            return new CellRow(Normalize(row.Bounds, page.Width, page.Height).RotateClockwise(turn), row.Count, row.Pitch, row.Height);
        }, ct);
    }

    /// <summary>
    /// The run of empty, equal, adjacent boxes containing (<paramref name="x"/>, <paramref name="y"/>), raw page space.
    /// Boxes are the ruled cells plus any filled (non-black) rectangle, so a row of light boxes with no border is found too.
    /// </summary>
    private static (PigRect Bounds, int Count, double Pitch, double Height)? FindCellRow(Page page, double x, double y)
    {
        var cells = RuledCells(page, minWidth: 5, minHeight: 5);
        foreach (var path in page.Paths)
        {
            if (!path.IsFilled || FillRgb(path) is not (var r, var g, var b) || r + g + b < 1.5) continue;
            if (path.GetBoundingRectangle() is { Width: >= 5 and <= 60, Height: >= 5 and <= 60 } bb && !cells.Any(c => Near(c, bb))) cells.Add(bb);
        }
        // A box with text in it is already used; the run stops there.
        var text = page.Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)).Select(l => l.BoundingBox.Centroid).ToList();
        cells.RemoveAll(c => text.Any(t => t.X > c.Left && t.X < c.Right && t.Y > c.Bottom && t.Y < c.Top));

        var seed = cells.Where(c => x >= c.Left && x <= c.Right && y >= c.Bottom && y <= c.Top)
            .OrderBy(c => c.Width * c.Height).FirstOrDefault();
        if (seed == default) return null;

        var (w, h) = (seed.Width, seed.Height);
        bool Like(PigRect c) => Math.Abs(c.Width - w) <= 0.15 * w && Math.Abs(c.Top - seed.Top) <= 0.25 * h;
        var run = new List<PigRect> { seed };
        for (var next = Next(run[^1]); next is { } n; next = Next(n)) run.Add(n);
        for (var prev = Prev(run[0]); prev is { } n; prev = Prev(n)) run.Insert(0, n);
        if (run.Count < 3) return null;

        var bounds = new PigRect(run[0].Left, run.Min(c => c.Bottom), run[^1].Right, run.Max(c => c.Top));
        return (bounds, run.Count, (run[^1].Left - run[0].Left) / (run.Count - 1), run.Average(c => c.Height));

        PigRect? Next(PigRect cur) => cells.Where(c => Like(c) && c.Left >= cur.Right - 1 && c.Left - cur.Right <= 0.25 * w)
            .OrderBy(c => c.Left).Select(c => (PigRect?)c).FirstOrDefault();
        PigRect? Prev(PigRect cur) => cells.Where(c => Like(c) && c.Right <= cur.Left + 1 && cur.Left - c.Right <= 0.25 * w)
            .OrderByDescending(c => c.Right).Select(c => (PigRect?)c).FirstOrDefault();
    }

    /// <summary>
    /// The fill colour of <paramref name="path"/> as RGB (0..1); null when it has none to compare: no fill colour, or a
    /// pattern or shading (many colours; PdfPig throws on its RGB value). The rules then treat the fill as unpainted.
    /// Separation, DeviceN, Lab, ICC and indexed colours arrive from PdfPig already converted; any other colour it
    /// cannot convert is skipped the same way rather than failing the whole detection.
    /// </summary>
    private static (double R, double G, double B)? FillRgb(UglyToad.PdfPig.Graphics.PdfPath path)
    {
        if (path.FillColor is not { } color || color is UglyToad.PdfPig.Graphics.Colors.PatternColor) return null;
        try { return color.ToRGBValues(); }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException) { return null; }
    }

    /// <summary>Merges collinear (±1 pt) segments that touch or overlap into single lines.</summary>
    private static List<(double Pos, double Lo, double Hi)> MergeLines(List<(double Pos, double Lo, double Hi)> raw)
    {
        var merged = new List<(double Pos, double Lo, double Hi)>();
        foreach (var s in raw.OrderBy(s => s.Pos).ThenBy(s => s.Lo))
        {
            var i = merged.FindIndex(m => Math.Abs(m.Pos - s.Pos) <= 1 && s.Lo <= m.Hi + 1.5 && s.Hi >= m.Lo - 1.5);
            if (i < 0) merged.Add(s);
            else merged[i] = (merged[i].Pos, Math.Min(merged[i].Lo, s.Lo), Math.Max(merged[i].Hi, s.Hi));
        }
        return merged;
    }

    /// <summary>Groups (lo, hi) spans whose lo values agree within 1.5 pt; keeps clusters with at least 3 members.</summary>
    private static List<(double Lo, double Hi)> Cluster(IEnumerable<(double Lo, double Hi)> spans)
    {
        var groups = new List<List<(double Lo, double Hi)>>();
        foreach (var span in spans.OrderBy(s => s.Lo))
        {
            if (groups.Count > 0 && span.Lo - groups[^1][0].Lo <= 1.5) groups[^1].Add(span);
            else groups.Add([span]);
        }
        return groups.Where(g => g.Count >= 3)
            .Select(g => (g.Average(x => x.Lo), g.Average(x => x.Hi))).ToList();
    }

    private static int NearestIndex(List<(double Lo, double Hi)> clusters, double lo)
    {
        var best = -1;
        var bestDist = 2.0;
        for (var i = 0; i < clusters.Count; i++)
        {
            var d = Math.Abs(clusters[i].Lo - lo);
            if (d <= bestDist) { best = i; bestDist = d; }
        }
        return best;
    }

    // ── labels ───────────────────────────────────────────────────────────────

    /// <summary>The run of letters directly left of <paramref name="run"/> on its line, stopping at underscores or wide gaps.</summary>
    private static string LabelBefore(List<L> line, L first, out double labelLeft)
    {
        var before = line.Where(l => l.Right <= first.Left + 0.5).OrderByDescending(l => l.Left).ToList();
        var chain = new List<L>();
        L? prev = null;
        foreach (var l in before)
        {
            if (l.Value == "_" || l.IsCheckGlyph) break;
            if (prev is not null && prev.Left - l.Right > MaxLabelGap) break;
            chain.Add(l);
            if (!l.IsSpace) prev = l;
        }
        chain.Reverse();
        labelLeft = chain.Count > 0 ? chain.Min(l => l.Left) : first.Left;
        return CleanLabel(BuildText(chain));
    }

    /// <summary>Text of the nearest line above, restricted to the horizontal span of the blank.</summary>
    private static string LabelAbove(List<L> letters, double baselineY, double fs, double left, double right)
    {
        var candidates = Lines(letters.Where(l => l.Horizontal && !l.IsSpace && l.Value != "_" && !l.IsCheckGlyph))
            .Where(ln => ln[0].BaselineY > baselineY + 2 && ln[0].BaselineY <= baselineY + fs * 4.5)
            .OrderBy(ln => ln[0].BaselineY);
        foreach (var line in candidates)
        {
            var text = CleanLabel(BuildText(line.Where(l => (l.Left + l.Right) / 2 >= left - 5 && (l.Left + l.Right) / 2 <= right + 5)));
            if (text.Length > 0) return text;
        }
        return "";
    }

    private static string CleanLabel(string text) => text.Trim().TrimEnd(':', '.', ' ', '-').Trim();

    // ── text helpers ─────────────────────────────────────────────────────────

    /// <summary>First letters of <paramref name="letters"/> (ordered by x) while the gap stays small.</summary>
    private static IEnumerable<L> TakeChain(List<L> letters)
    {
        L? prev = null;
        foreach (var l in letters.OrderBy(l => l.Left))
        {
            if (prev is not null && !l.IsSpace && l.Left - prev.Right > MaxLabelGap) yield break;
            yield return l;
            if (!l.IsSpace) prev = l;
        }
    }

    /// <summary>Joins letters in the given order, adding a space where the text visibly gaps or a space glyph sits.</summary>
    private static string BuildText(IEnumerable<L> letters)
    {
        var sb = new StringBuilder();
        L? prev = null;
        foreach (var l in letters)
        {
            if (l.IsSpace) { if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' '); continue; }
            if (prev is not null && l.AdvanceStart - prev.AdvanceEnd > 0.25 * l.FontSize && sb.Length > 0 && sb[^1] != ' ')
                sb.Append(' ');
            sb.Append(l.Value);
            prev = l;
        }
        return sb.ToString().Trim();
    }

    /// <summary>Clusters horizontal letters into lines by baseline (top line first), each sorted left to right.</summary>
    private static IEnumerable<List<L>> Lines(IEnumerable<L> letters)
    {
        var lines = new List<List<L>>();
        foreach (var l in letters.OrderByDescending(l => l.BaselineY))
        {
            var line = lines.FirstOrDefault(ln => Math.Abs(ln[0].BaselineY - l.BaselineY) <= LineTolerance);
            if (line is null) lines.Add(line = []);
            line.Add(l);
        }
        foreach (var ln in lines) ln.Sort((a, b) => a.Left.CompareTo(b.Left));
        return lines;
    }

    private static string Sanitize(string text, string fallback)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (ch < 128 && char.IsLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '_') sb.Append('_');
        }
        var s = sb.ToString().Trim('_');
        return s.Length == 0 ? fallback : s;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd('_', ' ');

    private static string Unique(HashSet<string> used, string name)
    {
        var candidate = name;
        for (var n = 2; !used.Add(candidate); n++) candidate = $"{name}_{n}";
        return candidate;
    }

    // ── geometry / existing fields ───────────────────────────────────────────

    private static PdfRect Normalize(PigRect r, double w, double h) =>
        new(r.Left / w, (h - r.Top) / h, r.Right / w, (h - r.Bottom) / h);

    private static bool Overlaps(PigRect c, List<PigRect> existing)
    {
        var area = c.Width * c.Height;
        if (area <= 0) return false;
        foreach (var e in existing)
        {
            var w = Math.Min(c.Right, e.Right) - Math.Max(c.Left, e.Left);
            var h = Math.Min(c.Top, e.Top) - Math.Max(c.Bottom, e.Bottom);
            if (w > 0 && h > 0 && w * h > 0.5 * area) return true;
        }
        return false;
    }

    /// <summary>Widget rects per page (raw space, y up) and every field name already in the document.</summary>
    private static (Dictionary<int, List<PigRect>> Rects, HashSet<string> Names) ReadExisting(byte[] pdf)
    {
        var rects = new Dictionary<int, List<PigRect>>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var stream = new MemoryStream(pdf, writable: false);
            using var doc = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
            for (var p = 0; p < doc.PageCount; p++)
            {
                var annots = doc.Pages[p].Elements.GetArray("/Annots");
                if (annots is null) continue;
                for (var i = 0; i < annots.Elements.Count; i++)
                {
                    if ((annots.Elements[i] is PdfReference { Value: PdfDictionary d } ? d : annots.Elements[i] as PdfDictionary)
                        is not { } widget || widget.Elements.GetName("/Subtype") != "/Widget") continue;

                    var rc = widget.Elements.GetRectangle("/Rect");
                    if (!rects.TryGetValue(p, out var list)) rects[p] = list = [];
                    list.Add(new PigRect(Math.Min(rc.X1, rc.X2), Math.Min(rc.Y1, rc.Y2), Math.Max(rc.X1, rc.X2), Math.Max(rc.Y1, rc.Y2)));

                    foreach (var f in PdfTreeWalk.SelfAndAncestors(widget)) // a /Parent loop ends where it closes
                        if (f.Elements.GetString("/T") is { Length: > 0 } t) names.Add(t);
                }
            }
        }
        catch (Exception)
        {
            // Unreadable structure: detect without de-duplication.
        }
        return (rects, names);
    }

    // ── small value types ────────────────────────────────────────────────────

    /// <param name="Extent">Field plus its label, used only to order fields (a label crossing a gutter means "same row", not "column").</param>
    private sealed record Candidate(PigRect Rect, PdfFormFieldType Type, string Name, string? Tooltip, PigRect Extent);

    /// <summary>A PdfPig letter with the derived values the rules need.</summary>
    private sealed class L
    {
        private readonly Letter _l;
        public L(Letter letter, int index) { _l = letter; Index = index; }

        public int Index { get; }
        public string Value => _l.Value;
        public bool IsSpace => string.IsNullOrWhiteSpace(_l.Value);
        public double Left => _l.BoundingBox.Left;
        public double Right => _l.BoundingBox.Right;
        public double Bottom => _l.BoundingBox.Bottom;
        public double Top => _l.BoundingBox.Top;
        public double Width => Right - Left;
        public double Height => Top - Bottom;
        public double FontSize => _l.FontSize > 0 ? _l.FontSize : 10;
        public double BaselineY => _l.StartBaseLine.Y;
        public bool Horizontal => _l.TextOrientation == TextOrientation.Horizontal;

        /// <summary>Extent along the reading direction, so gaps are measured correctly for rotated text.</summary>
        public double AdvanceStart => _l.TextOrientation switch
        {
            TextOrientation.Rotate90 => Bottom, TextOrientation.Rotate270 => -Top,
            TextOrientation.Rotate180 => -Right, _ => Left,
        };
        public double AdvanceEnd => _l.TextOrientation switch
        {
            TextOrientation.Rotate90 => Top, TextOrientation.Rotate270 => -Bottom,
            TextOrientation.Rotate180 => -Left, _ => Right,
        };

        /// <summary>A small square symbol used as an empty tick box (☐ or a Symbol/Wingdings private-use glyph).</summary>
        public bool IsCheckGlyph
        {
            get
            {
                if (_l.Value.Length != 1 || Width < 4 || Width > 20 || Height < 4 || Height > 20) return false;
                var aspect = Width / Height;
                if (aspect < 0.6 || aspect > 1.6) return false;
                var c = _l.Value[0];
                if (c is '☐' or '□' or '▢' or '◻' or '❏' or '❒') return true;
                return c is >= '' and <= '' &&
                       _l.FontName is { } font &&
                       (font.Contains("Symbol", StringComparison.OrdinalIgnoreCase) ||
                        font.Contains("Wingdings", StringComparison.OrdinalIgnoreCase) ||
                        font.Contains("Webdings", StringComparison.OrdinalIgnoreCase) ||
                        font.Contains("Dingbats", StringComparison.OrdinalIgnoreCase));
            }
        }
    }
}
