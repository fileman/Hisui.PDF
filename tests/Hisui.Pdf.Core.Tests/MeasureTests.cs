using System.Globalization;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>The measuring tools: plane geometry, unit conversion, the scale, and the PDF measurement annotation.</summary>
public class MeasureTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly PdfAnnotationService _sut = new();

    // ── Geometry ──────────────────────────────────────────────────────────────

    [Fact]
    public void Length_IsTheSumOfTheSegments_OfAnOpenPath()
    {
        Assert.Equal(5, MeasureGeometry.Length([(0, 0), (3, 4)]), 9);
        Assert.Equal(12, MeasureGeometry.Length([(0, 0), (3, 4), (3, 11)]), 9); // not closed back to the start
        Assert.Equal(0, MeasureGeometry.Length([(2, 2)]));
        Assert.Equal(0, MeasureGeometry.Length([]));
    }

    [Fact]
    public void Area_IsTheShoelaceArea_WhateverTheWinding()
    {
        (double, double)[] square = [(0, 0), (10, 0), (10, 10), (0, 10)];
        Assert.Equal(100, MeasureGeometry.Area(square), 9);
        Assert.Equal(100, MeasureGeometry.Area(square.Reverse().ToArray()), 9);
        Assert.Equal(6, MeasureGeometry.Area([(0, 0), (4, 0), (0, 3)]), 9);
        // An L shape (concave): a 2×1 foot and a 1×2 stem.
        Assert.Equal(4, MeasureGeometry.Area([(0, 0), (2, 0), (2, 1), (1, 1), (1, 3), (0, 3)]), 9);
        Assert.Equal(0, MeasureGeometry.Area([(0, 0), (4, 0)])); // not a polygon
    }

    [Fact]
    public void LabelCentre_IsInsideAPolygon_AndClearOfALine_OnItsUpperSide()
    {
        var inside = MeasureGeometry.LabelCentre(true, [(0, 0), (10, 0), (10, 10), (0, 10)], 4, 2, 1);
        Assert.Equal((5d, 5d), inside);

        // Horizontal: straight above the middle, by the gap and half the text height.
        var above = MeasureGeometry.LabelCentre(false, [(0, 50), (100, 50)], 30, 10, 3);
        Assert.Equal(50, above.X, 9);
        Assert.Equal(50 - 3 - 5, above.Y, 9);

        // Vertical: beside it, by the gap and half the text width, level with the middle.
        var beside = MeasureGeometry.LabelCentre(false, [(50, 0), (50, 100)], 30, 10, 3);
        Assert.Equal(50, beside.Y, 9);
        Assert.Equal(3 + 15, Math.Abs(beside.X - 50), 9);

        // A polyline: by its longest segment.
        var longest = MeasureGeometry.LabelCentre(false, [(0, 0), (10, 0), (10, 200)], 30, 10, 3);
        Assert.Equal(100, longest.Y, 9);
    }

    // ── Units and scale ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(MeasureUnit.Inch, 72)]
    [InlineData(MeasureUnit.Foot, 864)]
    [InlineData(MeasureUnit.Millimeter, 72 / 25.4)]
    [InlineData(MeasureUnit.Centimeter, 72 / 2.54)]
    [InlineData(MeasureUnit.Meter, 7200 / 2.54)]
    [InlineData(MeasureUnit.Kilometer, 7_200_000 / 2.54)]
    public void Units_AreSoManyPoints(MeasureUnit unit, double points) => Assert.Equal(points, unit.Points(), 9);

    [Fact]
    public void Convert_GoesBetweenUnits()
    {
        Assert.Equal(2.54, MeasureUnits.Convert(1, MeasureUnit.Inch, MeasureUnit.Centimeter), 9);
        Assert.Equal(12, MeasureUnits.Convert(1, MeasureUnit.Foot, MeasureUnit.Inch), 9);
        Assert.Equal(0.001, MeasureUnits.Convert(1, MeasureUnit.Meter, MeasureUnit.Kilometer), 12);
        Assert.Equal(1000, MeasureUnits.Convert(1, MeasureUnit.Meter, MeasureUnit.Millimeter), 9);
    }

    [Fact]
    public void Scale_OneCentimetreIsTwoMetres()
    {
        var scale = new MeasureScale(1, MeasureUnit.Centimeter, 2, MeasureUnit.Meter);
        var cm = MeasureUnit.Centimeter.Points();

        Assert.Equal(2, scale.Length(cm), 9);
        Assert.Equal(7, scale.Length(3.5 * cm), 9);
        Assert.Equal(4, scale.Area(cm * cm), 9);            // 1 cm² on the page is 2 m × 2 m
        Assert.Equal(24, scale.Area(2 * cm * 3 * cm), 9);   // 2 cm × 3 cm → 4 m × 6 m
        Assert.Equal("1 cm = 2 m", scale.Ratio(Inv));
        Assert.Equal("7 m", scale.Format(7, false, Inv));
        Assert.Equal("24.5 m²", scale.Format(24.5, true, Inv));
        Assert.Equal("24,5 m²", scale.Format(24.5, true, CultureInfo.GetCultureInfo("it-IT")));
        Assert.Equal("1.23 m", scale.Format(1.2345, false, Inv)); // two decimals
    }

    [Fact]
    public void Scale_MixedUnits_AndTheDefaultIsRealSize()
    {
        var scale = new MeasureScale(0.25, MeasureUnit.Inch, 1, MeasureUnit.Foot); // architectural 1/4" = 1'
        Assert.Equal(4, scale.Length(72), 9);
        Assert.Equal(16, scale.Area(72 * 72), 9);
        Assert.Equal(2.54, MeasureScale.Default.Length(72), 9); // an inch on the page is 2.54 cm
    }

    [Fact]
    public void Describe_ReadsEachTool()
    {
        var scale = new MeasureScale(1, MeasureUnit.Centimeter, 2, MeasureUnit.Meter);
        var cm = MeasureUnit.Centimeter.Points();
        (double, double)[] square = [(0, 0), (cm, 0), (cm, cm), (0, cm)];

        Assert.Equal("2 m", scale.Describe(AnnotationTool.MeasureDistance, [(0, 0), (cm, 0)], Inv));
        Assert.Equal("6 m", scale.Describe(AnnotationTool.MeasurePerimeter, square, Inv)); // three sides: the path is open
        Assert.Equal("4 m²", scale.Describe(AnnotationTool.MeasureArea, square, Inv));
    }

    [Fact]
    public void Calibrated_MakesTheDrawnSegmentTheKnownLength()
    {
        var scale = MeasureScale.Calibrated(144, 5, MeasureUnit.Meter); // 2 inches drawn = 5 m
        Assert.True(scale.IsValid);
        Assert.Equal(5, scale.Length(144), 9);
        Assert.Equal(2.5, scale.Length(72), 9);
        Assert.Equal(MeasureUnit.Meter, scale.RealUnit);
        Assert.Equal(5.08, scale.PageLength, 9); // shown as centimetres on the page
    }

    [Fact]
    public void Scale_SerializesAndParses_AndRefusesNonsense()
    {
        var scale = new MeasureScale(1.5, MeasureUnit.Centimeter, 2, MeasureUnit.Meter);
        Assert.Equal("1.5,Centimeter,2,Meter", scale.Serialize());
        Assert.Equal(scale, MeasureScale.Parse(scale.Serialize()));

        Assert.Null(MeasureScale.Parse(null));
        Assert.Null(MeasureScale.Parse(""));
        Assert.Null(MeasureScale.Parse("1,Centimeter,2"));
        Assert.Null(MeasureScale.Parse("0,Centimeter,2,Meter"));
        Assert.Null(MeasureScale.Parse("1,Centimeter,-2,Meter"));
        Assert.Null(MeasureScale.Parse("1,Parsec,2,Meter"));
        Assert.Null(MeasureScale.Parse("1,99,2,Meter"));
        Assert.False(new MeasureScale(double.NaN, MeasureUnit.Meter, 1, MeasureUnit.Meter).IsValid);
    }

    [Fact]
    public void MeasuringTools_AreMarkupAnnotations_DrawnAsLinePolylinePolygon()
    {
        Assert.Equal(AnnotationTool.Line, AnnotationTool.MeasureDistance.Shape());
        Assert.Equal(AnnotationTool.Polyline, AnnotationTool.MeasurePerimeter.Shape());
        Assert.Equal(AnnotationTool.Polygon, AnnotationTool.MeasureArea.Shape());
        Assert.Equal(AnnotationTool.Ink, AnnotationTool.Ink.Shape());
        foreach (var tool in new[] { AnnotationTool.MeasureDistance, AnnotationTool.MeasurePerimeter, AnnotationTool.MeasureArea })
        {
            Assert.True(tool.IsMeasure());
            Assert.True(tool.IsMarkupAnnotation());
            Assert.False(tool.IsTextMarkup());
        }
        Assert.False(AnnotationTool.Line.IsMeasure());
    }

    // ── The PDF annotation ────────────────────────────────────────────────────

    private static (PdfDictionary Annot, double W, double H) Read(byte[] pdf)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        var page = doc.Pages[0];
        var annots = page.Elements.GetArray("/Annots")!;
        var a = (PdfDictionary)((PdfSharp.Pdf.Advanced.PdfReference)annots.Elements[0]).Value;
        return (a, page.Width.Point, page.Height.Point);
    }

    private static double Real(PdfDictionary d, string key) => d.Elements[key] switch
    {
        PdfReal r => r.Value,
        PdfInteger i => i.Value,
        var other => throw new InvalidOperationException($"{key}: {other}"),
    };

    private static readonly MeasureScale TwoMetres = new(1, MeasureUnit.Centimeter, 2, MeasureUnit.Meter);

    private static AnnotationInputModel Model(AnnotationTool tool, PdfStrokes strokes, MeasureScale? scale = null) =>
        new() { Tool = tool, Strokes = strokes, Rect = strokes.Bounds, Measure = scale ?? TwoMetres, ColorHex = "#D32F2F", Opacity = 1, LineWidth = 1 };

    [Fact]
    public async Task Distance_IsALineDimension_WithTheValueAsContents_AndAMeasureDictionary()
    {
        var strokes = new PdfStrokes([[new(0.20, 0.40), new(0.70, 0.40)]]);
        var pdf = await _sut.AddMarkupAsync(PdfFixtureBuilder.Create(1), 0, Model(AnnotationTool.MeasureDistance, strokes), "tester");

        var (a, w, _) = Read(pdf);
        var expected = TwoMetres.Format(TwoMetres.Length(0.5 * w), false, CultureInfo.CurrentCulture);
        Assert.Equal("/Line", a.Elements.GetName("/Subtype"));
        Assert.Equal("/LineDimension", a.Elements.GetName("/IT"));
        Assert.Equal(expected, a.Elements.GetString("/Contents"));
        Assert.Equal(4, a.Elements.GetArray("/L")!.Elements.Count);
        Assert.Equal(["/Butt", "/Butt"], a.Elements.GetArray("/LE")!.Elements.Select(e => e.ToString()));
        Assert.NotNull(a.Elements.GetDictionary("/AP"));

        var measure = a.Elements.GetDictionary("/Measure")!;
        Assert.Equal("/Measure", measure.Elements.GetName("/Type"));
        Assert.Equal("/RL", measure.Elements.GetName("/Subtype"));
        Assert.Equal("1 cm = 2 m", measure.Elements.GetString("/R"));
        var x = (PdfDictionary)measure.Elements.GetArray("/X")!.Elements[0];
        Assert.Equal("/NumberFormat", x.Elements.GetName("/Type"));
        Assert.Equal("m", x.Elements.GetString("/U"));
        // Points to metres, with enough digits that a reader working it out again gets the same value.
        Assert.Equal(TwoMetres.UnitsPerPoint, Real(x, "/C"), 9);
        var d = (PdfDictionary)measure.Elements.GetArray("/D")!.Elements[0];
        Assert.Equal("m", d.Elements.GetString("/U"));
        Assert.Equal(1, Real(d, "/C"), 9);
        var area = (PdfDictionary)measure.Elements.GetArray("/A")!.Elements[0];
        Assert.Equal("m²", area.Elements.GetString("/U"));

        var placed = Assert.Single(await _sut.ReadPlacedAsync(pdf, 0));
        Assert.Equal(AnnotationTool.MeasureDistance, placed.Tool);
        Assert.Equal(TwoMetres, placed.Measure);
        Assert.Equal(expected, placed.Text);
        Assert.Equal(0.20, placed.Strokes!.Strokes[0][0].X, 3);
        Assert.Equal(0.70, placed.Strokes.Strokes[0][1].X, 3);
    }

    [Fact]
    public async Task PerimeterAndArea_ArePolyLineAndPolygonDimensions_WithTheirValues()
    {
        var source = PdfFixtureBuilder.Create(1);
        var vertices = new PdfStrokes([[new(0.20, 0.20), new(0.60, 0.20), new(0.60, 0.50), new(0.20, 0.50)]]);

        var perimeter = await _sut.AddMarkupAsync(source, 0, Model(AnnotationTool.MeasurePerimeter, vertices));
        var (p, w, h) = Read(perimeter);
        Assert.Equal("/PolyLine", p.Elements.GetName("/Subtype"));
        Assert.Equal("/PolyLineDimension", p.Elements.GetName("/IT"));
        Assert.Equal(TwoMetres.Format(TwoMetres.Length(0.4 * w + 0.3 * h + 0.4 * w), false, CultureInfo.CurrentCulture), p.Elements.GetString("/Contents"));
        Assert.Equal(AnnotationTool.MeasurePerimeter, Assert.Single(await _sut.ReadPlacedAsync(perimeter, 0)).Tool);

        var area = await _sut.AddMarkupAsync(source, 0, Model(AnnotationTool.MeasureArea, vertices));
        var (a, _, _) = Read(area);
        var expected = TwoMetres.Format(TwoMetres.Area(0.4 * w * 0.3 * h), true, CultureInfo.CurrentCulture);
        Assert.Equal("/Polygon", a.Elements.GetName("/Subtype"));
        Assert.Equal("/PolygonDimension", a.Elements.GetName("/IT"));
        Assert.Equal(expected, a.Elements.GetString("/Contents"));
        Assert.EndsWith("m²", expected);
        var placed = Assert.Single(await _sut.ReadPlacedAsync(area, 0));
        Assert.Equal(AnnotationTool.MeasureArea, placed.Tool);
        Assert.Equal(expected, placed.Text);
    }

    [Fact]
    public async Task ResizedMeasurement_ReadsItsNewSize_AndStaysOneAnnotation()
    {
        var strokes = new PdfStrokes([[new(0.20, 0.40), new(0.45, 0.40)]]);
        var pdf = await _sut.AddMarkupAsync(PdfFixtureBuilder.Create(1), 0, Model(AnnotationTool.MeasureDistance, strokes));
        var placed = Assert.Single(await _sut.ReadPlacedAsync(pdf, 0));

        // Twice as wide: the value doubles, whatever text the model still carries.
        var wider = placed.ToInputModel().MovedTo(new PdfRect(0.20, placed.Rect.Top, 0.70, placed.Rect.Bottom));
        var resized = await _sut.AddMarkupAsync(pdf, 0, wider, id: placed.Id);

        var again = Assert.Single(await _sut.ReadPlacedAsync(resized, 0));
        var (_, w, _) = Read(resized);
        Assert.Equal(placed.Id, again.Id);
        Assert.Equal(TwoMetres.Format(TwoMetres.Length(0.5 * w), false, CultureInfo.CurrentCulture), again.Text);
        Assert.NotEqual(placed.Text, again.Text);
    }

    [Fact]
    public async Task Measurement_OnARotatedPage_MeasuresThePageAsShown()
    {
        // Landscape as shown (A4 turned 90°): a line across the shown width measures the long side.
        byte[] rotated;
        double longSide;
        using (var doc = PdfReader.Open(new MemoryStream(PdfFixtureBuilder.Create(1)), PdfDocumentOpenMode.Modify))
        {
            longSide = Math.Max(doc.Pages[0].Width.Point, doc.Pages[0].Height.Point);
            Assert.True(doc.Pages[0].Height.Point > doc.Pages[0].Width.Point); // portrait before the turn
            doc.Pages[0].Elements.SetInteger("/Rotate", 90);
            using var ms = new MemoryStream();
            doc.Save(ms);
            rotated = ms.ToArray();
        }
        var strokes = new PdfStrokes([[new(0.0, 0.5), new(1.0, 0.5)]]);
        var pdf = await _sut.AddMarkupAsync(rotated, 0, Model(AnnotationTool.MeasureDistance, strokes, MeasureScale.Default));

        var placed = Assert.Single(await _sut.ReadPlacedAsync(pdf, 0));
        Assert.Equal(MeasureScale.Default.Format(MeasureScale.Default.Length(longSide), false, CultureInfo.CurrentCulture), placed.Text);
    }

    [Fact]
    public async Task Measurement_NeedsAValidScale_AndEnoughPoints()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var line = new PdfStrokes([[new(0.2, 0.2), new(0.6, 0.2)]]);
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.AddMarkupAsync(pdf, 0, new AnnotationInputModel { Tool = AnnotationTool.MeasureDistance, Strokes = line }));
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.AddMarkupAsync(pdf, 0,
            Model(AnnotationTool.MeasureDistance, line, new MeasureScale(0, MeasureUnit.Centimeter, 1, MeasureUnit.Meter))));
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.AddMarkupAsync(pdf, 0, Model(AnnotationTool.MeasureArea, line)));
    }

    [Fact]
    public async Task Measurement_SurvivesASave_WithItsMeasureDictionary()
    {
        var vertices = new PdfStrokes([[new(0.20, 0.20), new(0.60, 0.20), new(0.60, 0.50), new(0.20, 0.50)]]);
        var pdf = await _sut.AddMarkupAsync(PdfFixtureBuilder.Create(1), 0, Model(AnnotationTool.MeasureArea, vertices));
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 1);

        var saved = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        var (a, _, _) = Read(saved);
        Assert.Equal("/PolygonDimension", a.Elements.GetName("/IT"));
        Assert.EndsWith("m²", a.Elements.GetString("/Contents"));
        var x = (PdfDictionary)a.Elements.GetDictionary("/Measure")!.Elements.GetArray("/X")!.Elements[0];
        Assert.Equal(TwoMetres.UnitsPerPoint, Real(x, "/C"), 9);
        var placed = Assert.Single(await _sut.ReadPlacedAsync(saved, 0));
        Assert.Equal(AnnotationTool.MeasureArea, placed.Tool);
        Assert.Equal(TwoMetres, placed.Measure);
    }

    [Fact]
    public async Task Measurement_IsRemovedLikeAnyPlacedAnnotation()
    {
        var pdf = await _sut.AddMarkupAsync(PdfFixtureBuilder.Create(1), 0,
            Model(AnnotationTool.MeasureArea, new PdfStrokes([[new(0.2, 0.2), new(0.6, 0.2), new(0.4, 0.5)]])));
        var placed = Assert.Single(await _sut.ReadPlacedAsync(pdf, 0));
        Assert.Empty(await _sut.ReadPlacedAsync(await _sut.RemovePlacedAsync(pdf, 0, placed.Id), 0));
    }
}
