using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

public class PdfFormDetectorTests
{
    private readonly PdfFormDetector _sut = new();

    private static byte[] Build(Action<XGraphics> draw, int rotate = 0)
    {
        GlobalFontSettings.FontResolver ??= new BundledFontResolver();
        using var doc = new PdfDocument();
        var page = doc.AddPage();
        page.Size = PdfSharp.PageSize.A4;
        using (var gfx = XGraphics.FromPdfPage(page)) draw(gfx);
        if (rotate != 0) page.Rotate = rotate;
        using var ms = new MemoryStream();
        doc.Save(ms);
        return ms.ToArray();
    }

    private static void Blanks(XGraphics gfx)
    {
        var font = new XFont("Arial", 10);
        gfx.DrawString("NOME ____________________________", font, XBrushes.Black, new XPoint(50, 100));
        gfx.DrawString("E-MAIL ____________________________", font, XBrushes.Black, new XPoint(50, 130));
    }

    [Fact]
    public async Task Underscores_BecomeTextFieldsNamedAfterTheirLabel()
    {
        var specs = await _sut.DetectFieldsAsync(Build(Blanks));

        Assert.Equal(["NOME", "E_MAIL"], specs.Select(s => s.Name));
        Assert.All(specs, s => Assert.Equal(PdfFormFieldType.Text, s.Type));
        Assert.True(specs[0].Rect.Top < specs[1].Rect.Top); // reading order, top first
        Assert.True(specs[0].Rect.Width > 0.25);
    }

    [Fact]
    public async Task Grid_PaintedWhiteAndBlankCellsBecomeFields_GreyDoNot()
    {
        var pdf = Build(gfx =>
        {
            for (var row = 0; row < 4; row++)
                for (var col = 0; col < 4; col++)
                {
                    var rect = new XRect(100 + col * 21, 100 + row * 11, 20, 10);
                    var n = row * 4 + col;
                    if (n is 5 or 10) continue;                                          // unpainted → recovered from the lattice
                    gfx.DrawRectangle(n is < 5 or 6 ? XBrushes.White : XBrushes.Gray, rect); // white → field, grey → not
                }
        });

        var specs = await _sut.DetectFieldsAsync(pdf);

        Assert.Equal(8, specs.Count);
        Assert.Equal(8, specs.Select(s => s.Name).Distinct().Count());
    }

    [Fact]
    public async Task Grid_OnlyGreyPainted_UnpaintedCellsBecomeFields_UnlessTheyHoldText()
    {
        var pdf = Build(gfx =>
        {
            for (var row = 0; row < 6; row++)
                for (var col = 0; col < 6; col++)
                    if ((row + col) % 2 == 0) gfx.DrawRectangle(XBrushes.Gray, new XRect(100 + col * 21, 100 + row * 11, 20, 10));
            gfx.DrawString("7", new XFont("Arial", 7), XBrushes.Black, new XPoint(100 + 21 + 8, 100 + 8)); // row 0, col 1
        });

        var specs = await _sut.DetectFieldsAsync(pdf);

        Assert.Equal(17, specs.Count); // 18 unpainted cells, one holds text
    }

    [Fact]
    public async Task SideBySideGrids_ShorterGridDoesNotInheritTallerGridRows()
    {
        var pdf = Build(gfx =>
        {
            // Left grid 6 rows, right grid 3 rows (beyond a gutter); every cell grey except one white per row.
            void Grid(double x, int rowCount)
            {
                for (var row = 0; row < rowCount; row++)
                    for (var col = 0; col < 3; col++)
                        gfx.DrawRectangle(col == 1 ? XBrushes.White : XBrushes.Gray, new XRect(x + col * 21, 100 + row * 11, 20, 10));
            }
            Grid(100, 6);
            Grid(250, 3);
        });

        var specs = await _sut.DetectFieldsAsync(pdf);

        Assert.Equal(9, specs.Count);
    }

    [Fact]
    public async Task RuledMatrix_EmptyCellsAtRowColumnCrossings_BecomeFields()
    {
        var pdf = Build(gfx =>
        {
            var font = new XFont("Arial", 8);
            string[] cols = ["", "COL1", "COL2"];
            string[] rows = ["ROW1", "ROW2", "ROW3"];
            for (var r = 0; r <= rows.Length; r++)
                for (var c = 0; c < 3; c++)
                {
                    var rect = new XRect(100 + c * 70, 100 + r * 20, 70, 20);
                    gfx.DrawRectangle(XPens.Black, rect);
                    var label = r == 0 ? cols[c] : c == 0 ? rows[r - 1] : "";
                    if (label.Length > 0) gfx.DrawString(label, font, XBrushes.Black, new XPoint(rect.X + 3, rect.Y + 13));
                }
        });

        var specs = await _sut.DetectFieldsAsync(pdf);

        Assert.Equal(6, specs.Count);
        Assert.Contains(specs, s => s.Name == "ROW1__COL1");
        Assert.Contains(specs, s => s.Name == "ROW3__COL2");
    }

    [Fact]
    public async Task RuledMatrix_CellsReachingOffThePage_AreNotFields()
    {
        // The matrix above moved to the right edge: COL1 straddles the edge, COL2 lies beyond it (clipped artwork,
        // as Ghostscript leaves page-sized frames far outside the page).
        var pdf = Build(gfx =>
        {
            var font = new XFont("Arial", 8);
            string[] cols = ["", "COL1", "COL2"];
            for (var r = 0; r <= 3; r++)
                for (var c = 0; c < 3; c++)
                {
                    var rect = new XRect(500 + c * 70, 100 + r * 20, 70, 20);
                    gfx.DrawRectangle(XPens.Black, rect);
                    var label = r == 0 ? cols[c] : c == 0 ? $"ROW{r}" : "";
                    if (label.Length > 0) gfx.DrawString(label, font, XBrushes.Black, new XPoint(rect.X + 3, rect.Y + 13));
                }
        });

        Assert.Empty(await _sut.DetectFieldsAsync(pdf));
    }

    [Fact]
    public async Task FewWhiteRectangles_AreNotAGrid()
    {
        var pdf = Build(gfx =>
        {
            gfx.DrawRectangle(XBrushes.White, new XRect(100, 100, 20, 10));
            gfx.DrawRectangle(XBrushes.White, new XRect(130, 100, 20, 10));
        });
        Assert.Empty(await _sut.DetectFieldsAsync(pdf));
    }

    [Fact]
    public async Task AreasCoveredByExistingFields_AreSkipped()
    {
        var pdf = Build(Blanks);
        var first = await _sut.DetectFieldsAsync(pdf);
        var withFields = await new PdfFormService(new PdfiumRenderer()).AddFieldsAsync(pdf, first);

        Assert.Empty(await _sut.DetectFieldsAsync(withFields));
    }

    [Theory]
    [InlineData(90)] [InlineData(180)] [InlineData(270)]
    public async Task RotatedPage_RectsAreInRenderedOrientation(int rotate)
    {
        var plain = await _sut.DetectFieldsAsync(Build(Blanks));
        var rotated = await _sut.DetectFieldsAsync(Build(Blanks, rotate));

        Assert.Equal(plain.Count, rotated.Count);
        foreach (var field in plain) // order differs (reading order follows the rendered page): match by name
        {
            var expected = field.Rect.RotateClockwise(rotate);
            var actual = rotated.Single(r => r.Name == field.Name).Rect;
            Assert.Equal(expected.Left, actual.Left, 2);
            Assert.Equal(expected.Top, actual.Top, 2);
            Assert.Equal(expected.Right, actual.Right, 2);
            Assert.Equal(expected.Bottom, actual.Bottom, 2);
        }
    }

    [Fact]
    public async Task DetectedFields_SurviveSaveThroughSession()
    {
        var forms = new PdfFormService(new PdfiumRenderer());
        var pdf = Build(Blanks);
        var withFields = await forms.AddFieldsAsync(pdf, await _sut.DetectFieldsAsync(pdf));

        var session = new PdfDocumentSession();
        session.AddSource(withFields, 1);
        var saved = await new PdfPageService().BuildFromSessionAsync(session);

        var fields = await forms.ReadFieldsAsync(saved);
        Assert.Equal(["NOME", "E_MAIL"], fields.Select(f => f.Name));
    }

    /// <summary>Ruled 3×4 table: grey header row with rotated column titles, optional row labels on the left.</summary>
    private static void RotatedHeaderTable(XGraphics g, bool greyBody, bool rowLabels = true)
    {
        var font = new XFont("Arial", 6);
        for (var r = 0; r < 5; r++)
            for (var c = 0; c < 4; c++)
            {
                var rect = r == 0 ? new XRect(100 + c * 40, 100, 40, 40) : new XRect(100 + c * 40, 140 + (r - 1) * 12, 40, 12);
                if (r == 0 || (greyBody && c > 0 && (r + c) % 2 == 0)) g.DrawRectangle(XBrushes.LightGray, rect);
                g.DrawRectangle(new XPen(XColors.Black, 0.5), rect);
                if (r == 0 && c > 0)
                {
                    var state = g.Save();
                    g.RotateAtTransform(-90, new XPoint(rect.X + 20, rect.Y + 38));
                    g.DrawString($"Col{c}", font, XBrushes.Black, rect.X + 20, rect.Y + 38);
                    g.Restore(state);
                }
                if (r == 0 && c == 0) g.DrawString("Specie", font, XBrushes.Black, rect.X + 2, rect.Y + 36);
                if (r > 0 && c == 0 && rowLabels) g.DrawString($"Riga{r}", font, XBrushes.Black, rect.X + 2, rect.Y + 9);
            }
    }

    [Fact]
    public async Task RuledTable_HeaderOnly_EveryBodyCellIsAField()
    {
        var specs = await _sut.DetectFieldsAsync(Build(g => RotatedHeaderTable(g, greyBody: false, rowLabels: false)));

        Assert.Equal(16, specs.Count); // Specie column included: it is blank too
        Assert.Equal(["Specie__1", "Col1__1", "Col2__1", "Col3__1"], specs.Take(4).Select(s => s.Name));
        Assert.Equal("Col2__4", specs[14].Name);
        Assert.Equal("Col2 - riga 4", specs[14].Tooltip);
    }

    [Fact]
    public async Task RuledTable_RotatedColumnHeaders_NameTheBlankCells()
    {
        var specs = await _sut.DetectFieldsAsync(Build(g => RotatedHeaderTable(g, greyBody: false)));

        Assert.Equal(12, specs.Count);
        Assert.Contains(specs, s => s.Name == "Riga3__Col2");
    }

    [Fact]
    public async Task RuledTable_GreyShadedCells_AreNotFields()
    {
        var specs = await _sut.DetectFieldsAsync(Build(g => RotatedHeaderTable(g, greyBody: true)));

        Assert.Equal(["Riga1__Col2", "Riga2__Col1", "Riga2__Col3", "Riga3__Col2", "Riga4__Col1", "Riga4__Col3"],
            specs.Select(s => s.Name).Order());
    }

    // ── character boxes ──────────────────────────────────────────────────────

    private const double A4W = 595.275590551181, A4H = 841.889763779528;

    /// <summary>IBAN row of 27 separate 14×18 boxes (2 pt apart) at y=100; the same row drawn as one divided rectangle at y=200; 2 boxes at y=300.</summary>
    private static void CharacterBoxes(XGraphics g)
    {
        for (var i = 0; i < 27; i++) g.DrawRectangle(XPens.Black, new XRect(60 + i * 16, 100, 14, 18));
        g.DrawRectangle(XPens.Black, new XRect(60, 200, 27 * 14, 18));
        for (var i = 1; i < 27; i++) g.DrawLine(XPens.Black, 60 + i * 14, 200, 60 + i * 14, 218);
        for (var i = 0; i < 2; i++) g.DrawRectangle(XPens.Black, new XRect(60 + i * 16, 300, 14, 18));
    }

    [Theory]
    [InlineData(100.0, 16.0, 0)] [InlineData(200.0, 14.0, 0)] [InlineData(100.0, 16.0, 90)] [InlineData(200.0, 14.0, 270)]
    public async Task CellRow_SeparateBoxesAndDividedRectangle_FoundFromAPointInBox5(double top, double pitch, int rotate)
    {
        var (px, py) = ((60 + 4 * pitch + 7) / A4W, (top + 9) / A4H);
        var box5 = new PdfRect(px, py, px, py).RotateClockwise(rotate); // the point as the user sees it

        var row = await _sut.FindCellRowAsync(Build(CharacterBoxes, rotate), 0, box5.Left, box5.Top);

        Assert.NotNull(row);
        Assert.Equal(27, row.CellCount);
        Assert.Equal(pitch, row.CellWidthPoints, 0.5);
        Assert.Equal(18, row.CellHeightPoints, 0.5);
        var expected = new PdfRect(60 / A4W, top / A4H, (60 + 26 * pitch + 14) / A4W, (top + 18) / A4H).RotateClockwise(rotate);
        Assert.Equal(expected.Left, row.Bounds.Left, 1 / A4W);
        Assert.Equal(expected.Top, row.Bounds.Top, 1 / A4H);
        Assert.Equal(expected.Right, row.Bounds.Right, 1 / A4W);
        Assert.Equal(expected.Bottom, row.Bounds.Bottom, 1 / A4H);
    }

    // ── fills with no single RGB value (pattern) and other colour spaces ────────────

    /// <summary>A one-page A4 PDF (595×842, y up) with <paramref name="content"/> and <paramref name="resources"/>, written as
    /// is: PDFsharp has no way to paint with a pattern or a special colour space.</summary>
    private static byte[] RawPage(string content, string resources)
    {
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources {resources} /Contents 4 0 R >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
        ];
        var sb = new StringBuilder("%PDF-1.7\n"); // ASCII only: string offsets are byte offsets
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(sb.Length);
            sb.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = sb.Length;
        sb.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private const string SpecialColourResources =
        "<< /Pattern << /P0 << /PatternType 2 /Shading << /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 30 0] " +
        "/Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >> >> >> >> " +
        "/ColorSpace << /Sep [/Separation /Spot /DeviceRGB << /FunctionType 2 /Domain [0 1] /C0 [1 1 1] /C1 [1 0 0] /N 1 >>] " +
        "/DevN [/DeviceN [/Spot] /DeviceCMYK << /FunctionType 2 /Domain [0 1] /C0 [0 0 0 0] /C1 [0 1 1 0] /N 1 >>] " +
        "/Lab [/Lab << /WhitePoint [0.9505 1 1.089] /Range [-100 100 -100 100] >>] >> >>";

    /// <summary>Operators that set a fill colour of each kind.</summary>
    public static TheoryData<string> SpecialFills => new()
    {
        "/Pattern cs /P0 scn",  // shading pattern: PdfPig's PatternColor has no RGB value and throws on ToRGBValues
        "/Sep cs 0.4 scn",      // separation
        "/DevN cs 0.4 scn",     // DeviceN
        "/Lab cs 70 10 -10 scn", // CIE Lab
    };

    /// <summary>The 4×4 grid of <see cref="Grid_PaintedWhiteAndBlankCellsBecomeFields_GreyDoNot"/> (8 fields) in raw page
    /// space, then <paramref name="fill"/> painting a cell-sized box beside it, a page-wide band and one grid cell over again.</summary>
    private static byte[] GridWithSpecialFill(string fill)
    {
        var content = new StringBuilder();
        for (var row = 0; row < 4; row++)
            for (var col = 0; col < 4; col++)
            {
                var n = row * 4 + col;
                if (n is 5 or 10) continue;
                content.Append(FormattableString.Invariant($"{(n is < 5 or 6 ? "1" : "0.5")} g {100 + col * 21} {700 - row * 11} 20 10 re f\n"));
            }
        content.Append($"q {fill} 300 700 30 15 re f 0 600 595 40 re f 100 700 20 10 re f Q\n");
        return RawPage(content.ToString(), SpecialColourResources);
    }

    [Theory]
    [MemberData(nameof(SpecialFills))]
    public async Task Detection_CompletesOverPatternAndSpecialColourFills(string fill)
    {
        // Regression: a pattern fill made the whole detection fail with "Cannot call ToRGBValues in a Pattern color.".
        var specs = await _sut.DetectFieldsAsync(GridWithSpecialFill(fill));

        Assert.Equal(8, specs.Count); // the grid as without the extra fills
        Assert.Equal(8, specs.Select(s => s.Name).Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(SpecialFills))]
    public async Task CellRow_FoundAmongPatternAndSpecialColourFills(string fill)
    {
        // A row of 27 stroked 14×18 boxes at y = 700 (raw space), each also filled with the colour.
        var content = new StringBuilder($"q {fill}\n");
        for (var i = 0; i < 27; i++) content.Append(FormattableString.Invariant($"{60 + i * 16} 700 14 18 re B\n"));
        content.Append("Q\n");
        var pdf = RawPage(content.ToString(), SpecialColourResources);

        var row = await _sut.FindCellRowAsync(pdf, 0, (60 + 4 * 16 + 7) / 595.0, (842 - 709) / 842.0);

        Assert.NotNull(row);
        Assert.Equal(27, row.CellCount);
    }

    // ── filled grids: artwork and data tables are not forms ────────────────────────

    /// <summary>A filled ellipse of four Bézier arcs (raw page space): the outline of a glyph or a printer's mark.</summary>
    private static string Ellipse(double cx, double cy, double rx, double ry, string colour)
    {
        const double k = 0.5523;
        static string P(double x, double y) => FormattableString.Invariant($"{x} {y}");
        return $"{colour} {P(cx + rx, cy)} m {P(cx + rx, cy + k * ry)} {P(cx + k * rx, cy + ry)} {P(cx, cy + ry)} c " +
               $"{P(cx - k * rx, cy + ry)} {P(cx - rx, cy + k * ry)} {P(cx - rx, cy)} c " +
               $"{P(cx - rx, cy - k * ry)} {P(cx - k * rx, cy - ry)} {P(cx, cy - ry)} c " +
               $"{P(cx + k * rx, cy - ry)} {P(cx + rx, cy - k * ry)} {P(cx + rx, cy)} c h f\n";
    }

    [Fact]
    public async Task Grid_CurvedFills_GlyphOutlinesAndRegistrationMarks_AreNotCells()
    {
        // As in a Ghostscript print file: a column of white text-as-outline glyphs along the edge, three white
        // registration circles, and a 4×4 lattice of light glyph-sized blobs. None is a painted box.
        var content = new StringBuilder();
        double[] ys = [78, 84, 90, 96, 102, 108, 114, 120, 138, 150, 162, 171, 630, 652, 669, 701];
        foreach (var y in ys) content.Append(Ellipse(578.7, y + 3, 4.4, 3, "1 g"));
        content.Append(Ellipse(15.5, 409.3, 11.6, 11.6, "1 g")).Append(Ellipse(579.4, 409.3, 11.6, 11.6, "1 g"))
               .Append(Ellipse(297.5, 24.8, 11.6, 11.6, "1 g"));
        for (var row = 0; row < 4; row++)
            for (var col = 0; col < 4; col++)
                content.Append(Ellipse(110 + col * 21, 705 - row * 11, 10, 5, (row + col) % 2 == 0 ? "1 g" : "0.2 0.1 0 0 k"));

        Assert.Empty(await _sut.DetectFieldsAsync(RawPage(content.ToString(), "<< >>")));
    }

    [Fact]
    public async Task Grid_RectanglesDrawnAsLines_AreCells()
    {
        // The 4×4 grid of Grid_PaintedWhiteAndBlankCellsBecomeFields_GreyDoNot with each box as m/l/l/l/h (no "re").
        var content = new StringBuilder();
        for (var row = 0; row < 4; row++)
            for (var col = 0; col < 4; col++)
            {
                var n = row * 4 + col;
                if (n is 5 or 10) continue;
                var (x, y) = (100 + col * 21, 700 - row * 11);
                content.Append(FormattableString.Invariant(
                    $"{(n is < 5 or 6 ? "1" : "0.5")} g {x} {y} m {x + 20} {y} l {x + 20} {y + 10} l {x} {y + 10} l h f\n"));
            }

        Assert.Equal(8, (await _sut.DetectFieldsAsync(RawPage(content.ToString(), "<< >>"))).Count);
    }

    [Fact]
    public async Task Grid_RoundedCornerBoxes_AreCells()
    {
        // The same 4×4 grid with every box's corners rounded (one Bézier per corner, radius 2).
        var content = new StringBuilder();
        for (var row = 0; row < 4; row++)
            for (var col = 0; col < 4; col++)
            {
                var n = row * 4 + col;
                if (n is 5 or 10) continue;
                double x = 100 + col * 21, y = 700 - row * 11, w = 20, h = 10, r = 2, k = 0.5523 * r;
                content.Append(FormattableString.Invariant(
                    $"{(n is < 5 or 6 ? "1" : "0.5")} g {x + r} {y} m {x + w - r} {y} l {x + w - r + k} {y} {x + w} {y + r - k} {x + w} {y + r} c ")).Append(FormattableString.Invariant(
                    $"{x + w} {y + h - r} l {x + w} {y + h - r + k} {x + w - r + k} {y + h} {x + w - r} {y + h} c ")).Append(FormattableString.Invariant(
                    $"{x + r} {y + h} l {x + r - k} {y + h} {x} {y + h - r + k} {x} {y + h - r} c ")).Append(FormattableString.Invariant(
                    $"{x} {y + r} l {x} {y + r - k} {x + r - k} {y} {x + r} {y} c h f\n"));
            }

        Assert.Equal(8, (await _sut.DetectFieldsAsync(RawPage(content.ToString(), "<< >>"))).Count);
    }

    [Theory]
    [InlineData("caption", 12)] // a small number in each box's top-left corner: a caption over the entry, the box is blank
    [InlineData("value", 0)]    // a value in the middle of each box: a data table
    // A /Rotate 270 page with rotated content: a short value reading left to right near the left of each rendered box,
    // i.e. near the raw top of each box. Rotated text is never a caption: still a data table.
    [InlineData("rotated value", 0)]
    public async Task Grid_TallBoxesWithText_CaptionAtTheTopIsNotData(string text, int expected)
    {
        var pdf = Build(g =>
        {
            var small = new XFont("Arial", 5);
            for (var c = 0; c < 4; c++) g.DrawRectangle(XBrushes.LightGray, new XRect(100 + c * 41, 100, 40, 10));
            for (var r = 0; r < 3; r++)
                for (var c = 0; c < 4; c++)
                {
                    var rect = new XRect(100 + c * 41, 111 + r * 25, 40, 24);
                    g.DrawRectangle(XBrushes.White, rect);
                    var n = $"{r * 4 + c + 1}";
                    if (text == "caption") g.DrawString(n + ".", small, XBrushes.Black, rect.X + 1.5, rect.Y + 5.5);
                    else if (text == "value") g.DrawString(n, new XFont("Arial", 8), XBrushes.Black, rect.X + 15, rect.Y + 15);
                    else
                    {
                        // Reads downwards in raw space from 2 pt below the box top; the glyphs extend to the right.
                        var at = new XPoint(rect.X + 18, rect.Y + 2);
                        var state = g.Save();
                        g.RotateAtTransform(90, at);
                        g.DrawString(n, new XFont("Arial", 6), XBrushes.Black, at);
                        g.Restore(state);
                    }
                }
        }, rotate: text == "rotated value" ? 270 : 0);

        Assert.Equal(expected, (await _sut.DetectFieldsAsync(pdf)).Count);
    }

    [Fact]
    public async Task LabelValueTable_WhiteHeaderAndLabels_ValueCellsAreFields()
    {
        // Two white columns: a header row ("Voce" | "Valore"), then labels beside empty value cells. 7 of 12 cells hold
        // text, but the value column is mostly empty: a form, not data.
        var pdf = Build(g =>
        {
            var font = new XFont("Arial", 6);
            for (var r = 0; r < 6; r++)
                for (var c = 0; c < 2; c++)
                {
                    var rect = new XRect(100 + c * 61, 100 + r * 11, 60, 10);
                    g.DrawRectangle(XBrushes.White, rect);
                    var text = r == 0 ? (c == 0 ? "Voce" : "Valore") : c == 0 ? $"Voce {r}" : null;
                    if (text is not null) g.DrawString(text, font, XBrushes.Black, rect.X + 2, rect.Y + 7);
                }
        });

        var specs = await _sut.DetectFieldsAsync(pdf);

        Assert.Equal(5, specs.Count);
        Assert.All(specs, s => Assert.True(s.Rect.Left > 161 / A4W - 0.001)); // all in the value column
    }

    /// <summary>
    /// Shaded-cell table at (<paramref name="x"/>, <paramref name="y"/>) (top-left, PDFsharp space): a CMYK-shaded header
    /// row with the column titles, then <paramref name="rows"/> rows of 4 white cells (20×10, 1 pt apart), a row label
    /// left of each row; <paramref name="value"/> gives the text written in a body cell, or null to leave it blank.
    /// </summary>
    private static void ShadedTable(XGraphics g, double x, double y, int rows, string prefix, Func<int, int, string?> value)
    {
        var font = new XFont("Arial", 6);
        var header = new XSolidBrush(XColor.FromCmyk(0.2, 0.1, 0, 0.1));
        for (var c = 0; c < 4; c++)
        {
            var rect = new XRect(x + c * 21, y, 20, 10);
            g.DrawRectangle(header, rect);
            g.DrawString($"C{c + 1}", font, XBrushes.Black, rect.X + 2, rect.Y + 7);
        }
        for (var r = 0; r < rows; r++)
        {
            var top = y + (r + 1) * 11;
            g.DrawString($"{prefix}{r + 1}", font, XBrushes.Black, x - 25, top + 7);
            for (var c = 0; c < 4; c++)
            {
                var rect = new XRect(x + c * 21, top, 20, 10);
                g.DrawRectangle(XBrushes.White, rect);
                if (value(r, c) is { } text) g.DrawString(text, font, XBrushes.Black, rect.X + 2, rect.Y + 7);
            }
        }
    }

    /// <summary>Data: every body cell holds a value except two missing ones.</summary>
    private static string? DataValue(int r, int c) => (r, c) is (1, 2) or (3, 0) ? null : $"{r * 4 + c + 10}";

    [Fact]
    public async Task DataTable_ShadedCellsHoldingValues_AreNotFields()
    {
        // A filled table is data, not a form: neither its valued cells nor its few gaps are fields.
        Assert.Empty(await _sut.DetectFieldsAsync(Build(g => ShadedTable(g, 100, 100, 5, "R", DataValue))));
    }

    [Fact]
    public async Task DataTable_WithAnEmptyColumn_GapsInTheDataColumnsAreNotFields()
    {
        // The data table with its last column left empty (e.g. notes): the two gaps in the data columns stay gaps; only
        // the empty column's cells are offered.
        var specs = await _sut.DetectFieldsAsync(Build(g => ShadedTable(g, 100, 100, 5, "R", (r, c) => c == 3 ? null : DataValue(r, c))));

        Assert.Equal(5, specs.Count);
        Assert.All(specs, s => Assert.True(s.Rect.Left > 163 / A4W - 0.001)); // all in the last column
    }

    [Fact]
    public async Task BlankFormGrid_ShadedHeaderAndEmptyCells_EveryBodyCellIsAField()
    {
        var specs = await _sut.DetectFieldsAsync(Build(g => ShadedTable(g, 100, 100, 5, "R", (_, _) => null)));

        Assert.Equal(20, specs.Count);
        Assert.Equal(20, specs.Select(s => s.Name).Distinct().Count());
        Assert.Equal(4, specs.Count(s => s.Name?.StartsWith("R3__", StringComparison.Ordinal) == true));
    }

    [Fact]
    public async Task BlankFormGrid_FewCellsAlreadyFilledIn_RemainingCellsAreFields()
    {
        // Two of 20 cells hold text (a pre-filled example): the table is still a form; only the empty cells are fields.
        var specs = await _sut.DetectFieldsAsync(Build(g =>
            ShadedTable(g, 100, 100, 5, "R", (r, c) => (r, c) is (0, 0) or (0, 1) ? "x" : null)));

        Assert.Equal(18, specs.Count);
    }

    [Fact]
    public async Task MixedPage_DataTableIgnored_FormGridUnderlineAndCheckBoxFound()
    {
        var pdf = Build(g =>
        {
            ShadedTable(g, 100, 100, 5, "D", DataValue);          // data table, y 100..166
            ShadedTable(g, 100, 200, 3, "F", (_, _) => null);     // blank form grid stacked below, same columns
            var font = new XFont("Arial", 10);
            g.DrawString("NOME ____________________________", font, XBrushes.Black, new XPoint(50, 300));
            g.DrawString("□ Accetto", font, XBrushes.Black, new XPoint(50, 330));
        });

        var specs = await _sut.DetectFieldsAsync(pdf);

        Assert.Equal(12, specs.Count(s => s.Name?.StartsWith("F", StringComparison.Ordinal) == true && s.Name.Contains("__")));
        Assert.DoesNotContain(specs, s => s.Name?.StartsWith("D", StringComparison.Ordinal) == true);
        Assert.Contains(specs, s => s.Name == "NOME" && s.Type == PdfFormFieldType.Text);
        Assert.Contains(specs, s => s.Type == PdfFormFieldType.CheckBox && s.Name == "chk_Accetto");
        Assert.Equal(14, specs.Count);
    }

    [Theory]
    [InlineData(300.0, 309.0)] // only two boxes
    [InlineData(100.0, 150.0)] // between the rows
    [InlineData(55.0, 109.0)]  // left of the first box
    public async Task CellRow_NullOutsideARowOfAtLeastThreeBoxes(double x, double y)
    {
        Assert.Null(await _sut.FindCellRowAsync(Build(CharacterBoxes), 0, x / A4W, y / A4H));
    }
}
