using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

public class PdfPageServiceTests
{
    private readonly PdfPageService _sut = new();

    [Fact]
    public async Task GetPageCount_ReturnsActualCount()
    {
        var pdf = PdfFixtureBuilder.Create(5);
        Assert.Equal(5, await _sut.GetPageCountAsync(pdf));
    }

    [Fact]
    public async Task Merge_HandlesIndirectNonContainerPageKey()
    {
        // /Rotate points at an indirect integer object, which PDFsharp's closure walk can't handle natively.
        string[] objs =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Rotate 4 0 R >>",
            "90",
        ];
        var sb = new System.Text.StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var n = 0; n < objs.Length; n++)
        {
            offsets.Add(sb.Length);
            sb.Append($"{n + 1} 0 obj\n{objs[n]}\nendobj\n");
        }

        var xref = sb.Length;
        sb.Append($"xref\n0 {objs.Length + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets)
            sb.Append($"{o:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objs.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");

        var merged = await _sut.MergeAsync([System.Text.Encoding.ASCII.GetBytes(sb.ToString())]);

        Assert.Equal(1, await _sut.GetPageCountAsync(merged));
    }

    [Fact]
    public async Task Merge_ConcatenatesAllPages()
    {
        var a = PdfFixtureBuilder.Create(2);
        var b = PdfFixtureBuilder.Create(3);

        var merged = await _sut.MergeAsync([a, b]);

        Assert.Equal(5, await _sut.GetPageCountAsync(merged));
    }

    [Fact]
    public async Task ExtractPages_KeepsOnlyRequestedPages()
    {
        var pdf = PdfFixtureBuilder.Create(5);

        var extracted = await _sut.ExtractPagesAsync(pdf, [3, 1]);

        Assert.Equal(2, await _sut.GetPageCountAsync(extracted));
    }

    [Fact]
    public async Task ExtractPages_OutOfRange_Throws()
    {
        var pdf = PdfFixtureBuilder.Create(2);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _sut.ExtractPagesAsync(pdf, [5]));
    }

    [Fact]
    public async Task SplitEvery_ChunksByCount()
    {
        var pdf = PdfFixtureBuilder.Create(5);

        var chunks = await _sut.SplitEveryAsync(pdf, 2);

        Assert.Equal(3, chunks.Count);
        Assert.Equal(2, await _sut.GetPageCountAsync(chunks[0]));
        Assert.Equal(2, await _sut.GetPageCountAsync(chunks[1]));
        Assert.Equal(1, await _sut.GetPageCountAsync(chunks[2]));
    }

    [Fact]
    public async Task BuildFromSession_AppliesRemovalReorderAndRotation()
    {
        var pdf = PdfFixtureBuilder.Create(4);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 4);                       // [p0, p1, p2, p3]
        session.RemoveAt(1);                             // [p0, p2, p3]
        session.Rotate(0, PageRotation.Clockwise90);     // [p0(90), p2, p3]
        session.Move(0, 2);                              // [p2, p3, p0(90)]

        var built = await _sut.BuildFromSessionAsync(session);

        Assert.Equal(3, await _sut.GetPageCountAsync(built));
        Assert.Equal([0, 0, 90], ReadRotations(built));
    }

    [Fact]
    public async Task BuildFromSession_MergesMultipleSources()
    {
        var a = PdfFixtureBuilder.Create(2);
        var b = PdfFixtureBuilder.Create(1);
        var session = new PdfDocumentSession();
        session.AddSource(a, 2);
        session.AddSource(b, 1);

        var built = await _sut.BuildFromSessionAsync(session);

        Assert.Equal(3, await _sut.GetPageCountAsync(built));
    }

    [Fact]
    public void Session_UndoRedo_RestoresPageList()
    {
        var session = new PdfDocumentSession();
        session.AddSource(PdfFixtureBuilder.Create(3), 3);
        session.RemoveAt(0);
        Assert.Equal(2, session.Pages.Count);

        Assert.True(session.Undo());
        Assert.Equal(3, session.Pages.Count);

        Assert.True(session.Redo());
        Assert.Equal(2, session.Pages.Count);
    }

    private static int[] ReadRotations(byte[] pdf)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        return [.. Enumerable.Range(0, doc.PageCount).Select(i => doc.Pages[i].Rotate)];
    }

    // ── page tools: crop, labels, duplicate, blank page, geometry ────────────

    /// <summary>An A4 fixture edited in place: catalog /Lang "it-IT" marks a file the in-place path kept (page import
    /// drops the catalog), plus whatever <paramref name="edit"/> adds.</summary>
    private static byte[] Fixture(int pages, Action<PdfDocument>? edit = null)
    {
        using var doc = PdfReader.Open(new MemoryStream(PdfFixtureBuilder.Create(pages)), PdfDocumentOpenMode.Modify);
        doc.Internals.Catalog.Elements.SetString("/Lang", "it-IT");
        edit?.Invoke(doc);
        using var ms = new MemoryStream();
        doc.Save(ms);
        return ms.ToArray();
    }

    private static PdfDocument Read(byte[] pdf) => PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);

    private static double[]? RawBox(PdfPage page, string key) => (page.Elements[key] is PdfReference r ? r.Value : page.Elements[key]) switch
    {
        PdfArray { Elements.Count: 4 } a => [.. a.Elements.Select(e => e switch { PdfInteger i => (double)i.Value, PdfReal n => n.Value, _ => double.NaN })],
        PdfRectangle rect => [rect.X1, rect.Y1, rect.X2, rect.Y2],
        _ => null,
    };

    private static bool KeptInPlace(PdfDocument doc) => doc.Internals.Catalog.Elements.GetString("/Lang") == "it-IT";

    [Fact]
    public async Task BuildFromSession_InPlace_WritesTheCropBox_ClippedToTheMediaBox()
    {
        var session = new PdfDocumentSession();
        session.AddSource(Fixture(2), 2);
        session.SetCrops([(1, new PageBox(-50, 100, 300, 2000))]); // beyond the A4 MediaBox on two sides

        using var doc = Read(await _sut.BuildFromSessionAsync(session));

        Assert.True(KeptInPlace(doc));
        Assert.Null(RawBox(doc.Pages[0], "/CropBox"));
        var box = RawBox(doc.Pages[1], "/CropBox")!;
        Assert.Equal(0, box[0]);
        Assert.Equal(100, box[1]);
        Assert.Equal(300, box[2]);
        Assert.Equal(doc.Pages[1].Height.Point, box[3], 2);
    }

    [Fact]
    public async Task BuildFromSession_PageImport_WritesTheCropBox_AndRemovingItRestoresTheOwnBox()
    {
        var own = Fixture(1, d => d.Pages[0].Elements["/CropBox"] = new PdfArray(d, new PdfInteger(5), new PdfInteger(5), new PdfInteger(400), new PdfInteger(500)));
        var session = new PdfDocumentSession();
        session.AddSource(own, 1);
        session.AddSource(PdfFixtureBuilder.Create(1), 1); // two sources: the page-import path
        session.SetCrops([(0, new PageBox(10, 20, 200, 300)), (1, new PageBox(30, 40, 250, 350))]);

        using (var doc = Read(await _sut.BuildFromSessionAsync(session)))
        {
            Assert.False(KeptInPlace(doc));
            Assert.Equal([10, 20, 200, 300], RawBox(doc.Pages[0], "/CropBox")!);
            Assert.Equal([30, 40, 250, 350], RawBox(doc.Pages[1], "/CropBox")!);
        }

        session.SetCrops([(0, null), (1, null)]);
        using (var doc = Read(await _sut.BuildFromSessionAsync(session)))
        {
            Assert.Equal([5, 5, 400, 500], RawBox(doc.Pages[0], "/CropBox")!);
            Assert.Null(RawBox(doc.Pages[1], "/CropBox"));
        }
    }

    [Fact]
    public async Task BuildFromSession_CropFollowsTheRotatedPage()
    {
        // A page shown at 90°: a 10 pt margin at the displayed top is the raw left edge.
        var session = new PdfDocumentSession();
        session.AddSource(Fixture(1), 1);
        session.Rotate(0, PageRotation.Clockwise90);
        var geometry = (await _sut.GetPageGeometryAsync(session.GetSource(0)))[0];
        var crop = PageCrop.FromMargins(geometry.VisibleBox, (geometry.Rotate + 90) % 360, new PageMargins(0, 10, 0, 0))!.Value;
        session.SetCrops([(0, crop)]);

        using var doc = Read(await _sut.BuildFromSessionAsync(session));

        Assert.Equal(90, doc.Pages[0].Rotate);
        var box = RawBox(doc.Pages[0], "/CropBox")!;
        Assert.Equal(10, box[0]);
        Assert.Equal(0, box[1]);
    }

    [Fact]
    public async Task ReadPageCountAndLabels_ReadsTheNumberTree_IncludingKids()
    {
        var pdf = Fixture(5, d =>
        {
            var kid = new PdfDictionary(d);
            kid.Elements["/Nums"] = new PdfArray(d,
                new PdfInteger(0), Label(d, "/r", null, null),
                new PdfInteger(2), Label(d, "/D", "A-", 3));
            var root = new PdfDictionary(d);
            root.Elements["/Kids"] = new PdfArray(d, kid);
            d.Internals.Catalog.Elements["/PageLabels"] = root;
        });

        var (count, labels) = await _sut.ReadPageCountAndLabelsAsync(pdf);

        Assert.Equal(5, count);
        Assert.Equal([new PageLabelRange(0, PageLabelStyle.RomanLower), new PageLabelRange(2, PageLabelStyle.Decimal, "A-", 3)], labels);
    }

    private static PdfDictionary Label(PdfDocument d, string? style, string? prefix, int? first)
    {
        var dict = new PdfDictionary(d);
        if (style is not null) dict.Elements.SetName("/S", style);
        if (prefix is not null) dict.Elements.SetString("/P", prefix);
        if (first is not null) dict.Elements.SetInteger("/St", first.Value);
        return dict;
    }

    [Fact]
    public async Task BuildFromSession_WritesPageLabels_OnBothPaths()
    {
        IReadOnlyList<PageLabelRange> labels = [new(0, PageLabelStyle.RomanUpper, "Pref-é"), new(1, PageLabelStyle.LettersLower, "", 2)];

        var single = new PdfDocumentSession();
        single.AddSource(Fixture(3), 3);
        single.SetPageLabels(labels);
        var inPlace = await _sut.BuildFromSessionAsync(single);
        using (var doc = Read(inPlace)) Assert.True(KeptInPlace(doc));
        Assert.Equal(labels, (await _sut.ReadPageCountAndLabelsAsync(inPlace)).Labels);

        var merged = new PdfDocumentSession();
        merged.AddSource(Fixture(2), 2);
        merged.AddSource(Fixture(1), 1);
        merged.SetPageLabels(labels);
        var imported = await _sut.BuildFromSessionAsync(merged);
        using (var doc = Read(imported)) Assert.False(KeptInPlace(doc));
        Assert.Equal(labels, (await _sut.ReadPageCountAndLabelsAsync(imported)).Labels);
    }

    [Fact]
    public async Task BuildFromSession_KeepsTheFilesOwnLabels_UntilTheyChange()
    {
        var pdf = Fixture(4, d =>
        {
            var tree = new PdfDictionary(d);
            tree.Elements["/Nums"] = new PdfArray(d, new PdfInteger(0), Label(d, "/r", null, null), new PdfInteger(2), Label(d, "/D", null, null));
            d.Internals.Catalog.Elements["/PageLabels"] = tree;
        });
        var (count, labels) = await _sut.ReadPageCountAndLabelsAsync(pdf);
        var session = new PdfDocumentSession();
        var id = session.AddSource(pdf, count);
        session.SetInitialPageLabels(id, labels);

        // As opened: the very same bytes (a signed file stays valid).
        Assert.Same(pdf, await _sut.BuildFromSessionAsync(session));

        // Reordered in place: the file's labels (positional) are left alone.
        session.Move(3, 0);
        Assert.Equal(labels, (await _sut.ReadPageCountAndLabelsAsync(await _sut.BuildFromSessionAsync(session))).Labels);

        // Labels removed: the catalog loses /PageLabels.
        session.SetPageLabels([]);
        var cleared = await _sut.BuildFromSessionAsync(session);
        using (var doc = Read(cleared))
        {
            Assert.True(KeptInPlace(doc));
            Assert.False(doc.Internals.Catalog.Elements.ContainsKey("/PageLabels"));
        }

        // Undone back to the opened state: the same bytes again.
        session.Undo();
        session.Undo();
        Assert.Same(pdf, await _sut.BuildFromSessionAsync(session));
    }

    [Fact]
    public async Task BuildFromSession_UntouchedSessionWithLabelsAndNoCrops_IsByteIdentical()
    {
        var pdf = Fixture(2);
        var session = new PdfDocumentSession();
        var id = session.AddSource(pdf, 2);
        session.SetInitialPageLabels(id, []);
        session.SetCrops([(0, new PageBox(1, 1, 100, 100))]);
        session.Undo();

        Assert.Same(pdf, await _sut.BuildFromSessionAsync(session));
        Assert.Same(pdf, await _sut.BuildFromSessionAsync(session.CopyCurrent()));
    }

    [Fact]
    public async Task BuildUncropped_SearchBoxesMatchThePageAsPreviewed_WhereTheCroppedBuildsDoNot()
    {
        // The preview shows the source page whole (its crop only shaded): positions measured on the uncropped build
        // line up with it; on the saved (cropped) build they are relative to the crop box.
        var pdf = PdfFixtureBuilder.CreateWithText("Needle", 2);
        var extractor = new PdfTextExtractor();
        var previewed = (await extractor.SearchAsync(pdf, "Needle")).Where(r => r.PageIndex == 0).SelectMany(r => r.Boxes).ToList();
        Assert.NotEmpty(previewed);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.SetCrops([(0, new PageBox(30, 300, 500, 780))]); // the text, near the top, stays inside

        // Only crops changed: the uncropped document is the file itself.
        Assert.Same(pdf, await _sut.BuildUncroppedAsync(session));
        var cropped = (await extractor.SearchAsync(await _sut.BuildFromSessionAsync(session), "Needle"))
            .Where(r => r.PageIndex == 0).SelectMany(r => r.Boxes).ToList();
        Assert.NotEqual(Rounded(previewed), Rounded(cropped));

        // In place (pages reordered) and by page import (a second source): the crop is left out, the boxes match.
        session.Move(1, 0);
        var inPlace = await _sut.BuildUncroppedAsync(session);
        using (var doc = Read(inPlace)) Assert.Null(RawBox(doc.Pages[1], "/CropBox"));
        Assert.Equal(Rounded(previewed), Rounded(await BoxesOn(inPlace, 1)));
        session.AddSource(PdfFixtureBuilder.Create(1), 1);
        var imported = await _sut.BuildUncroppedAsync(session);
        using (var doc = Read(imported)) Assert.Null(RawBox(doc.Pages[1], "/CropBox"));
        Assert.Equal(Rounded(previewed), Rounded(await BoxesOn(imported, 1)));

        // The saved document still carries the crop.
        using (var doc = Read(await _sut.BuildFromSessionAsync(session)))
            Assert.Equal([30, 300, 500, 780], RawBox(doc.Pages[1], "/CropBox")!);

        async Task<List<PdfRect>> BoxesOn(byte[] built, int page) =>
            (await extractor.SearchAsync(built, "Needle")).Where(r => r.PageIndex == page).SelectMany(r => r.Boxes).ToList();
        static List<(double, double, double, double)> Rounded(IEnumerable<PdfRect> boxes) =>
            boxes.Select(b => (Math.Round(b.Left, 3), Math.Round(b.Top, 3), Math.Round(b.Right, 3), Math.Round(b.Bottom, 3))).ToList();
    }

    [Fact]
    public async Task BuildPages_IsTheChosenPagesAsShown_Uncropped_WithTheirOwnAnnotations()
    {
        var pdf = Fixture(2, d =>
        {
            var page = d.Pages[0];
            var annot = new PdfDictionary(d);
            annot.Elements.SetName("/Type", "/Annot");
            annot.Elements.SetName("/Subtype", "/Square");
            annot.Elements["/Rect"] = new PdfArray(d, new PdfInteger(50), new PdfInteger(50), new PdfInteger(150), new PdfInteger(150));
            annot.Elements.SetString("/NM", "sq-1");
            d.Internals.AddObject(annot);
            annot.Elements["/P"] = page.Reference!;
            page.Elements["/Annots"] = new PdfArray(d, annot.Reference!);
        });
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);
        session.Rotate(0, PageRotation.Clockwise90);
        session.SetCrops([(0, new PageBox(10, 10, 300, 300))]);
        session.SetPageLabels([new PageLabelRange(0, PageLabelStyle.RomanLower)]);

        var copy = await _sut.BuildPagesAsync(session, [0]);

        using (var doc = Read(copy))
        {
            Assert.Equal(1, doc.PageCount);
            Assert.Equal(90, doc.Pages[0].Rotate);
            Assert.Null(RawBox(doc.Pages[0], "/CropBox"));
            Assert.False(doc.Internals.Catalog.Elements.ContainsKey("/PageLabels"));
            var annot = (PdfDictionary)((PdfReference)doc.Pages[0].Elements.GetArray("/Annots")!.Elements[0]).Value;
            Assert.Equal("sq-1", annot.Elements.GetString("/NM"));
            Assert.Equal(doc.Pages[0].Reference!.ObjectID, ((PdfReference)annot.Elements["/P"]!).ObjectID);
        }

        // As the duplicate: its own page, so the saved file has two pages with an annotation each, and an edit of the
        // original's source leaves the copy alone.
        session.Duplicate([0], copy, 1);
        Assert.Equal(new PageBox(10, 10, 300, 300), session.Pages[1].Crop);
        using (var doc = Read(await _sut.BuildFromSessionAsync(session)))
        {
            Assert.Equal(3, doc.PageCount);
            Assert.Equal(90, doc.Pages[1].Rotate);
            Assert.Equal([10, 10, 300, 300], RawBox(doc.Pages[1], "/CropBox")!);
            var first = (PdfReference)doc.Pages[0].Elements.GetArray("/Annots")!.Elements[0];
            var second = (PdfReference)doc.Pages[1].Elements.GetArray("/Annots")!.Elements[0];
            Assert.NotEqual(first.ObjectID, second.ObjectID);
            Assert.Equal(doc.Pages[1].Reference!.ObjectID, ((PdfReference)((PdfDictionary)second.Value).Elements["/P"]!).ObjectID);
        }
        session.UpdateSource(0, PdfFixtureBuilder.Create(2)); // the original page loses its annotation
        using (var doc = Read(await _sut.BuildFromSessionAsync(session)))
        {
            Assert.Null(doc.Pages[0].Elements.GetArray("/Annots"));
            Assert.NotNull(doc.Pages[1].Elements.GetArray("/Annots"));
        }
    }

    [Fact]
    public async Task BuildPages_KeepsTheFormWidgets_AndTheDuplicateStaysFillable()
    {
        var forms = new PdfFormService(new PdfiumRenderer());
        var pdf = await forms.AddFieldAsync(PdfFixtureBuilder.Create(1), 0, new PdfRect(0.1, 0.1, 0.5, 0.15), PdfFormFieldType.Text, "Name");
        pdf = await forms.FillFieldsAsync(pdf, new Dictionary<string, string> { ["Name"] = "Ada" });
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 1);

        var copy = await _sut.BuildPagesAsync(session, [0]);

        var copied = await forms.ReadFieldsAsync(copy);
        Assert.Equal("Ada", Assert.Single(copied, f => f.Name == "Name_2").Value); // a field of its own (see the next test)
        session.Duplicate([0], copy, 1);
        var saved = await _sut.BuildFromSessionAsync(session);
        Assert.Equal(2, (await forms.ReadAllWidgetsAsync(saved)).Count(page => page.Count == 1)); // a widget on each page
    }

    [Fact]
    public async Task BuildPages_DuplicatedFormFields_GetNamesOfTheirOwn_AndKeepTheirOwnValuesAfterSave()
    {
        var forms = new PdfFormService(new PdfiumRenderer());
        var pdf = await forms.AddFieldAsync(PdfFixtureBuilder.Create(1), 0, new PdfRect(0.1, 0.1, 0.5, 0.15), PdfFormFieldType.Text, "Name");
        pdf = await forms.FillFieldsAsync(pdf, new Dictionary<string, string> { ["Name"] = "Ada" });
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 1);

        // The original twice, then a copy: pages are original, copy 2, copy of copy 2, copy 1.
        session.Duplicate([0], await _sut.BuildPagesAsync(session, [0]), 1);
        session.Duplicate([0], await _sut.BuildPagesAsync(session, [0]), 1);
        session.Duplicate([1], await _sut.BuildPagesAsync(session, [1]), 1);
        var names = new List<string>();
        foreach (var page in session.Pages)
        {
            var widget = Assert.Single(Assert.Single(await forms.ReadAllWidgetsAsync(session.GetSource(page.SourceDocumentId))));
            Assert.Equal("Ada", widget.Value); // a copy starts with the value it was copied with
            names.Add(widget.Name);
        }
        Assert.Equal(["Name", "Name_3", "Name_3_2", "Name_2"], names); // the first suffix free in every source

        // The app fills a value in the page's own source (MainViewModel.Forms SetFieldValueAsync), by the widget's name.
        var copyOne = session.Pages[3].SourceDocumentId;
        session.UpdateSource(copyOne, await forms.FillFieldsAsync(session.GetSource(copyOne), new Dictionary<string, string> { [names[3]] = "Bob" }));

        var saved = await _sut.BuildFromSessionAsync(session);
        var fields = await forms.ReadFieldsAsync(saved);
        Assert.Equal(names.Order(StringComparer.Ordinal), fields.Select(f => f.Name).Order(StringComparer.Ordinal)); // one root each, unique
        Assert.Equal(["Ada", "Ada", "Ada", "Bob"], (await forms.ReadAllWidgetsAsync(saved)).Select(p => Assert.Single(p).Value));

        // Filling the original in the saved file leaves every copy as it was.
        var refilled = await forms.FillFieldsAsync(saved, new Dictionary<string, string> { ["Name"] = "Eve" });
        Assert.Equal(["Eve", "Ada", "Ada", "Bob"], (await forms.ReadAllWidgetsAsync(refilled)).Select(p => Assert.Single(p).Value));
    }

    [Fact]
    public async Task BuildPages_FieldSpanningPages_KeepsOnlyTheWidgetsOnTheCopiedPage()
    {
        // Person (root) ─ Name (/Tx, "Ada") ─ widget on page 1 and widget on page 2
        //               └ Age (/Tx, merged widget) on page 2
        var pdf = Fixture(2, d =>
        {
            PdfDictionary Dict()
            {
                var x = new PdfDictionary(d);
                d.Internals.AddObject(x);
                return x;
            }
            PdfDictionary Widget(PdfPage page, PdfDictionary parent)
            {
                var w = Dict();
                w.Elements.SetName("/Type", "/Annot");
                w.Elements.SetName("/Subtype", "/Widget");
                w.Elements["/Rect"] = new PdfArray(d, new PdfInteger(50), new PdfInteger(50), new PdfInteger(200), new PdfInteger(70));
                w.Elements["/P"] = page.Reference!;
                w.Elements["/Parent"] = parent.Reference!;
                return w;
            }
            var person = Dict();
            person.Elements.SetString("/T", "Person");
            var name = Dict();
            name.Elements.SetString("/T", "Name");
            name.Elements.SetName("/FT", "/Tx");
            name.Elements.SetString("/V", "Ada");
            name.Elements["/Parent"] = person.Reference!;
            var w1 = Widget(d.Pages[0], name);
            var w2 = Widget(d.Pages[1], name);
            name.Elements["/Kids"] = new PdfArray(d, w1.Reference!, w2.Reference!);
            var age = Widget(d.Pages[1], person);
            age.Elements.SetString("/T", "Age");
            age.Elements.SetName("/FT", "/Tx");
            person.Elements["/Kids"] = new PdfArray(d, name.Reference!, age.Reference!);
            d.Pages[0].Elements["/Annots"] = new PdfArray(d, w1.Reference!);
            d.Pages[1].Elements["/Annots"] = new PdfArray(d, w2.Reference!, age.Reference!);
            var acro = new PdfDictionary(d);
            acro.Elements["/Fields"] = new PdfArray(d, person.Reference!);
            d.Internals.Catalog.Elements["/AcroForm"] = acro;
        });
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);

        var copy = await _sut.BuildPagesAsync(session, [0]);

        using (var doc = Read(copy))
        {
            var root = Assert.IsType<PdfDictionary>(Assert.Single(doc.AcroForm.Elements.GetArray("/Fields")!.Elements.Select(Resolve)));
            Assert.NotEqual("Person", root.Elements.GetString("/T"));
            var field = Assert.IsType<PdfDictionary>(Assert.Single(root.Elements.GetArray("/Kids")!.Elements.Select(Resolve))); // no Age
            Assert.Equal("Name", field.Elements.GetString("/T"));
            var widget = Assert.IsType<PdfDictionary>(Assert.Single(field.Elements.GetArray("/Kids")!.Elements.Select(Resolve)));
            Assert.Equal(doc.Pages[0].Reference!.ObjectID, ((PdfReference)widget.Elements["/P"]!).ObjectID);
            // Nothing of page 2 came along: no second page object, no widget of it.
            Assert.Single(doc.Internals.GetAllObjects(), o => o is PdfDictionary x && x.Elements.GetName("/Type") == "/Page");
            Assert.Single(doc.Internals.GetAllObjects(), o => o is PdfDictionary x && x.Elements.GetName("/Subtype") == "/Widget");
        }
        var forms = new PdfFormService(new PdfiumRenderer());
        var copied = Assert.Single(Assert.Single(await forms.ReadAllWidgetsAsync(copy)));
        Assert.EndsWith(".Name", copied.Name);
        Assert.Equal("Ada", copied.Value);

        // Saved with the original: the original field keeps both its widgets and Age, the copy is a field of its own.
        session.Duplicate([0], copy, 1);
        var saved = await forms.ReadAllWidgetsAsync(await _sut.BuildFromSessionAsync(session));
        Assert.Equal(["Person.Name"], saved[0].Select(w => w.Name));
        Assert.Equal([copied.Name], saved[1].Select(w => w.Name));
        Assert.Equal(["Person.Name", "Person.Age"], saved[2].Select(w => w.Name));

        static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildPages_RadioGroupSpanningPages_KeepsTheExportValueOfTheCopiedWidget(bool indexStates)
    {
        // Radio group "Pick" with /Opt [(First) (Second)]: one export value per kid, widget 1 on page 1, widget 2 on page 2.
        // Their on states are named by export value (/First, /Second) or, as Acrobat writes them, by kid position
        // (/0, /1): a position indexes the original /Opt, so then /Opt must stay whole.
        var pdf = Fixture(2, d =>
        {
            var group = new PdfDictionary(d);
            d.Internals.AddObject(group);
            group.Elements.SetString("/T", "Pick");
            group.Elements.SetName("/FT", "/Btn");
            group.Elements.SetInteger("/Ff", 1 << 15);
            group.Elements["/Opt"] = new PdfArray(d, new PdfString("First"), new PdfString("Second"));
            var kids = new PdfArray(d);
            for (var p = 0; p < 2; p++)
            {
                var w = new PdfDictionary(d);
                d.Internals.AddObject(w);
                w.Elements.SetName("/Subtype", "/Widget");
                w.Elements["/Rect"] = new PdfArray(d, new PdfInteger(50), new PdfInteger(50), new PdfInteger(70), new PdfInteger(70));
                w.Elements["/P"] = d.Pages[p].Reference!;
                w.Elements["/Parent"] = group.Reference!;
                var normal = new PdfDictionary(d);
                normal.Elements[indexStates ? $"/{p}" : p == 0 ? "/First" : "/Second"] = new PdfDictionary(d);
                normal.Elements["/Off"] = new PdfDictionary(d);
                var ap = new PdfDictionary(d);
                ap.Elements["/N"] = normal;
                w.Elements["/AP"] = ap;
                kids.Elements.Add(w.Reference!);
                d.Pages[p].Elements["/Annots"] = new PdfArray(d, w.Reference!);
            }
            group.Elements["/Kids"] = kids;
            var acro = new PdfDictionary(d);
            acro.Elements["/Fields"] = new PdfArray(d, group.Reference!);
            d.Internals.Catalog.Elements["/AcroForm"] = acro;
        });
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 2);

        var copy = await _sut.BuildPagesAsync(session, [1]);

        using var doc = Read(copy);
        var root = (PdfDictionary)((PdfReference)doc.AcroForm.Elements.GetArray("/Fields")!.Elements[0]).Value;
        Assert.Single(root.Elements.GetArray("/Kids")!.Elements);
        Assert.Equal(indexStates ? ["First", "Second"] : ["Second"], root.Elements.GetArray("/Opt")!.Elements.Select(e => ((PdfString)e).Value));
    }

    [Fact]
    public async Task BuildPages_RejectsNoPagesAndPagesOutOfRange()
    {
        var session = new PdfDocumentSession();
        session.AddSource(Fixture(2), 2);

        await Assert.ThrowsAsync<ArgumentException>(() => _sut.BuildPagesAsync(session, []));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _sut.BuildPagesAsync(session, [2]));
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.BuildPagesAsync(session, [1, 1]));
    }

    [Theory]
    [InlineData("kids-loop")]
    [InlineData("shared-kids")]
    [InlineData("style-not-a-name")]
    [InlineData("nums-not-an-array")]
    [InlineData("huge-numbers")]
    [InlineData("huge-st-letters")]
    [InlineData("huge-st-roman")]
    [InlineData("huge-prefix")]
    public async Task ReadPageCountAndLabels_MalformedTree_NeverFailsOrHangs(string kind)
    {
        var pdf = Fixture(3, d =>
        {
            var root = new PdfDictionary(d);
            d.Internals.AddObject(root);
            switch (kind)
            {
                case "kids-loop": // a kid that lists the root again
                {
                    var kid = new PdfDictionary(d);
                    d.Internals.AddObject(kid);
                    kid.Elements["/Kids"] = new PdfArray(d, root.Reference!, kid.Reference!);
                    kid.Elements["/Nums"] = new PdfArray(d, new PdfInteger(0), Label(d, "/r", null, null));
                    root.Elements["/Kids"] = new PdfArray(d, kid.Reference!);
                    break;
                }
                case "shared-kids": // 40 levels, each listing the next twice: 2^40 paths, 40 nodes
                {
                    var node = root;
                    for (var level = 0; level < 40; level++)
                    {
                        var next = new PdfDictionary(d);
                        d.Internals.AddObject(next);
                        node.Elements["/Kids"] = new PdfArray(d, next.Reference!, next.Reference!);
                        node = next;
                    }
                    node.Elements["/Nums"] = new PdfArray(d, new PdfInteger(0), Label(d, "/r", null, null));
                    break;
                }
                case "style-not-a-name":
                {
                    var range = new PdfDictionary(d);
                    range.Elements.SetString("/S", "D");
                    range.Elements.SetInteger("/St", 0);
                    root.Elements["/Nums"] = new PdfArray(d, new PdfInteger(0), range);
                    break;
                }
                case "nums-not-an-array":
                    root.Elements.SetInteger("/Nums", 7);
                    root.Elements.SetString("/Kids", "x");
                    break;
                case "huge-numbers": // a start and a first number beyond int
                {
                    var first = Label(d, "/D", null, null);
                    first.Elements["/St"] = new PdfReal(3e9);
                    root.Elements["/Nums"] = new PdfArray(d, new PdfReal(3e9), Label(d, "/r", null, null),
                        new PdfInteger(0), first, new PdfInteger(2), Label(d, "/R", null, null));
                    break;
                }
                case "huge-st-letters": // letters grow with the number: ~77M characters per label if spelled out
                    root.Elements["/Nums"] = new PdfArray(d, new PdfInteger(0), Label(d, "/A", null, 2_000_000_000));
                    break;
                case "huge-st-roman": // ~2M 'M's per label if spelled out
                    root.Elements["/Nums"] = new PdfArray(d, new PdfInteger(0), Label(d, "/R", null, int.MaxValue - 1));
                    break;
                case "huge-prefix":
                    root.Elements["/Nums"] = new PdfArray(d, new PdfInteger(0), Label(d, "/D", new string('P', 1_000_000), null));
                    break;
            }
            d.Internals.Catalog.Elements["/PageLabels"] = root.Reference!;
        });

        var read = _sut.ReadPageCountAndLabelsAsync(pdf);
        Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(20))));
        var (count, labels) = await read;

        Assert.Equal(3, count);
        IReadOnlyList<PageLabelRange> expected = kind switch
        {
            "kids-loop" or "shared-kids" => [new PageLabelRange(0, PageLabelStyle.RomanLower)],
            "huge-numbers" => [new PageLabelRange(0, PageLabelStyle.Decimal), new PageLabelRange(2, PageLabelStyle.RomanUpper)],
            "style-not-a-name" => [new PageLabelRange(0, PageLabelStyle.None)],
            "huge-st-letters" => [new PageLabelRange(0, PageLabelStyle.LettersUpper, "", 2_000_000_000)],
            "huge-st-roman" => [new PageLabelRange(0, PageLabelStyle.RomanUpper, "", int.MaxValue - 1)],
            "huge-prefix" => [new PageLabelRange(0, PageLabelStyle.Decimal, new string('P', PageLabelRanges.MaxPrefixLength))],
            _ => [],
        };
        Assert.Equal(expected, labels);
        // Each page's label (kept per page by the page list) stays short whatever the file says.
        for (var i = 0; i < count; i++)
            Assert.InRange(PageLabelRanges.Format(labels, i).Length, 0, PageLabelRanges.MaxPrefixLength + 20);
        if (kind == "huge-st-letters") Assert.Equal("2000000001", PageLabelRanges.Format(labels, 1));
        if (kind == "huge-st-roman") Assert.Equal("2147483648", PageLabelRanges.Format(labels, 2)); // past int, no overflow
    }

    [Fact]
    public async Task BuildFromSession_InsertedBlankAndReplacedPages()
    {
        var session = new PdfDocumentSession();
        session.AddSource(Fixture(3), 3);
        var blank = await _sut.CreateBlankPageAsync(300, 400);
        session.InsertSource(blank, 1, 1);
        session.ReplacePages(3, 1, PdfFixtureBuilder.Create(2), 2);

        var built = await _sut.BuildFromSessionAsync(session);

        using var doc = Read(built);
        Assert.Equal(5, doc.PageCount);
        Assert.Equal([0, 0, 300, 400], RawBox(doc.Pages[1], "/MediaBox")!);
        session.Undo();
        session.Undo();
        Assert.Equal(3, await _sut.GetPageCountAsync(await _sut.BuildFromSessionAsync(session)));
    }

    [Fact]
    public async Task GetPageGeometry_ReadsInheritedBoxesAndRotation()
    {
        var pdf = Fixture(2, d =>
        {
            var tree = d.Internals.Catalog.Elements.GetDictionary("/Pages")!;
            tree.Elements.SetInteger("/Rotate", 270);
            foreach (var page in d.Pages) page.Elements.Remove("/Rotate");
            d.Pages[1].Elements["/CropBox"] = new PdfArray(d, new PdfInteger(10), new PdfInteger(20), new PdfInteger(110), new PdfInteger(220));
        });

        var geometry = await _sut.GetPageGeometryAsync(pdf);

        Assert.Equal(270, geometry[0].Rotate);
        Assert.Equal(geometry[0].MediaBox, geometry[0].VisibleBox);
        Assert.Equal(new PageBox(10, 20, 110, 220), geometry[1].VisibleBox);
        Assert.Equal(new PageBox(0, 0, 595, 842), new PageBox(0, 0, Math.Round(geometry[0].MediaBox.X2), Math.Round(geometry[0].MediaBox.Y2)));
    }

    [Fact]
    public async Task CreateBlankPage_RejectsImpossibleSizes()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _sut.CreateBlankPageAsync(0, 400));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _sut.CreateBlankPageAsync(300, double.NaN));
    }

    [Fact]
    public async Task BuildFromSession_NamesTheAppAsProducerAndKeepsDescriptiveMetadata()
    {
        byte[] source;
        using (var doc = new PdfSharp.Pdf.PdfDocument())
        {
            doc.AddPage();
            doc.Info.Title = "Contratto";
            doc.Info.Author = "Ada";
            doc.Info.Creator = "Word";
            using var ms = new MemoryStream();
            doc.Save(ms);
            source = ms.ToArray();
        }
        var session = new PdfDocumentSession();
        session.AddSource(source, 1);
        // An edited document is rewritten and stamped; one left as it is comes back verbatim (signatures survive).
        session.Rotate(0, PageRotation.Clockwise90);

        var built = await new PdfPageService().BuildFromSessionAsync(session);

        using var read = PdfSharp.Pdf.IO.PdfReader.Open(new MemoryStream(built), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        Assert.Contains("Hisui PDF", read.Info.Producer);
        Assert.Equal(("Contratto", "Ada", "Word"), (read.Info.Title, read.Info.Author, read.Info.Creator));
    }
}
