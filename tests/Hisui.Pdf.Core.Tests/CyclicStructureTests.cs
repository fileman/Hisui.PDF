using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// A broken or hostile file whose object graph loops (a field's /Parent chain, a /Kids tree, an outline, a name tree,
/// an action's /Next) must never hang or crash: every walk terminates and the rest of the file still reads. Each test
/// has a timeout, so a regression fails instead of stalling the run.
/// </summary>
public class CyclicStructureTests
{
    private const int Timeout = 20_000;

    private readonly PdfFormService _forms = new(new PdfiumRenderer());
    private readonly PdfPageService _pages = new();

    /// <summary>One page with text and two widgets: "Other" (a sane root field, value "Kept") and a widget in a looping
    /// field tree.
    /// parent-loop:  widget Name → /Parent A → /Parent B → /Parent A (B /Kids [A], A /Kids [widget]).
    /// kids-loop:    the same, and A /Kids [widget, B]: /Fields → A → B → A … loops too.
    /// self-parent:  the widget is its own /Parent (and a root in /Fields).
    /// kids-self:    A /Kids [widget, A], no /Parent loop.
    /// unnamed-loop: parent-loop with no /T anywhere in the loop.</summary>
    internal static byte[] CyclicForm(string kind)
    {
        var named = kind != "unnamed-loop";
        string T(string name) => named ? $"/T ({name}) " : "";
        var widgetParent = kind == "self-parent" ? "5 0 R" : "7 0 R";
        var aKids = kind switch { "kids-loop" => "[5 0 R 8 0 R]", "kids-self" => "[5 0 R 7 0 R]", _ => "[5 0 R]" };
        var aParent = kind == "kids-self" ? "" : "/Parent 8 0 R ";
        var fields = kind == "self-parent" ? "[5 0 R 6 0 R]" : "[7 0 R 6 0 R]";
        return Pdf(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [5 0 R 6 0 R] /Contents 9 0 R /Resources << /Font << /F1 10 0 R >> >> >>",
            $"<< /Fields {fields} /DA (/Helv 0 Tf 0 g) >>",
            $"<< /Type /Annot /Subtype /Widget /Rect [20 20 120 40] /P 3 0 R {T("Name")}/FT /Tx /V (Ada) /Parent {widgetParent} >>",
            "<< /Type /Annot /Subtype /Widget /Rect [20 60 120 80] /P 3 0 R /T (Other) /FT /Tx /V (Kept) >>",
            $"<< {T("A")}/Kids {aKids} {aParent}>>",
            $"<< {T("B")}/Kids [7 0 R] /Parent 7 0 R >>",
            Stream("BT /F1 12 Tf 20 200 Td (Hello) Tj ET"),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
    }

    /// <summary>A PDF of the given objects (numbered from 1, the first is the catalog) with a correct xref table.</summary>
    internal static byte[] Pdf(params string[] objects)
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var n = 0; n < objects.Length; n++)
        {
            offsets.Add(sb.Length);
            sb.Append($"{n + 1} 0 obj\n{objects[n]}\nendobj\n");
        }
        var xref = sb.Length;
        sb.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    private static string Stream(string content) => $"<< /Length {content.Length} >>\nstream\n{content}\nendstream";

    public static TheoryData<string> Kinds => new() { "parent-loop", "kids-loop", "self-parent", "kids-self", "unnamed-loop" };

    // ── form reading ─────────────────────────────────────────────────────────

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Kinds))]
    public async Task ReadWidgets_ReturnsEveryWidget_WithAFiniteName(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var pages = await _forms.ReadAllWidgetsAsync(CyclicForm(kind), ct);

        var widgets = Assert.Single(pages);
        Assert.Equal(2, widgets.Count);
        var other = Assert.Single(widgets, w => w.Name == "Other");
        Assert.Equal("Kept", other.Value);
        var looped = Assert.Single(widgets, w => w.Name != "Other");
        Assert.Equal("Ada", looped.Value);
        Assert.Equal(kind switch
        {
            "parent-loop" or "kids-loop" => "B.A.Name", // the chain read up to where it closes
            "self-parent" => "Name",
            "kids-self" => "A.Name",
            _ => "",
        }, looped.Name);
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Kinds))]
    public async Task ReadFields_Returns_WithTheSaneField(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var fields = await _forms.ReadFieldsAsync(CyclicForm(kind), ct);

        Assert.Equal("Kept", Assert.Single(fields, f => f.Name == "Other").Value);
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Kinds))]
    public async Task FillExportAndProperties_Return(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = CyclicForm(kind);

        var filled = await _forms.FillFieldsAsync(pdf, new Dictionary<string, string> { ["Other"] = "New", ["A.Name"] = "Bob" }, ct);
        Assert.Equal("New", Assert.Single(Assert.Single(await _forms.ReadAllWidgetsAsync(filled, ct)), w => w.Name == "Other").Value);

        var csv = Encoding.UTF8.GetString(await _forms.ExportDataAsync(pdf, FormDataFormat.Csv, ct));
        Assert.Contains("Kept", csv);

        var props = await _forms.ReadPropertiesAsync(pdf, 0, 0, ct);
        Assert.Equal(Assert.Single(Assert.Single(await _forms.ReadAllWidgetsAsync(pdf, ct)), w => w.AnnotIndex == 0).Name, props.Name);
        await _forms.ResetFieldsAsync(pdf, null, ct);
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Kinds))]
    public async Task DeleteTheLoopedWidget_Returns_AndKeepsTheOther(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var deleted = await _forms.DeleteWidgetAsync(CyclicForm(kind), 0, 0, ct);

        Assert.Equal(["Other"], Assert.Single(await _forms.ReadAllWidgetsAsync(deleted, ct)).Select(w => w.Name));
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Kinds))]
    public async Task SignatureFieldsConformanceAndDetection_Return(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = CyclicForm(kind);

        Assert.Empty(await new PdfSignatureService(new HttpClient()).ListEmptySignatureFieldsAsync(pdf, ct));
        var report = await new PdfConformanceService(_forms).CheckAsync(pdf, PdfProfile.PdfUA1, ct);
        Assert.Contains(report.Issues, i => i.Code == "FieldDescription");
        await new PdfFormDetector().DetectFieldsAsync(pdf, ct);
    }

    // ── save ─────────────────────────────────────────────────────────────────

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Kinds))]
    public async Task SaveByImport_Returns_AndTheFormStillReads(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = CyclicForm(kind);

        var merged = await _pages.MergeAsync([pdf, PdfFixtureBuilderPage()], ct);

        Assert.Equal(2, await _pages.GetPageCountAsync(merged, ct));
        var widgets = await _forms.ReadAllWidgetsAsync(merged, ct);
        Assert.Equal("Kept", Assert.Single(widgets[0], w => w.Name == "Other").Value);
        Assert.Equal(2, widgets[0].Count);
        Assert.Contains(await _forms.ReadFieldsAsync(merged, ct), f => f.Name == "Other");
    }

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Kinds))]
    public async Task SaveSession_AndDuplicate_Return(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var session = new PdfDocumentSession();
        session.AddSource(CyclicForm(kind), 1);
        session.AddSource(PdfFixtureBuilderPage(), 1); // two sources: the save goes through page import

        var copy = await _pages.BuildPagesAsync(session, [0], ct);
        session.Duplicate([0], copy, 1);
        var saved = await _pages.BuildFromSessionAsync(session, ct);

        var widgets = await _forms.ReadAllWidgetsAsync(saved, ct);
        Assert.Equal(3, widgets.Count);
        Assert.Equal(2, widgets[0].Count);
        Assert.Equal(2, widgets[1].Count);
        Assert.Contains(widgets[1], w => w.Name == "Other_2");

        // One source, rotated: saved in place.
        var single = new PdfDocumentSession();
        single.AddSource(CyclicForm(kind), 1);
        single.Rotate(0, PageRotation.Clockwise90);
        var inPlace = await _pages.BuildFromSessionAsync(single, ct);
        Assert.Equal(2, Assert.Single(await _forms.ReadAllWidgetsAsync(inPlace, ct)).Count);
    }

    private static byte[] PdfFixtureBuilderPage() => Fixtures.PdfFixtureBuilder.Create(1);

    // ── outlines, name trees, actions ────────────────────────────────────────

    [Fact(Timeout = Timeout)]
    public async Task ReadOutline_SharedAndLoopingItems_ReturnEachItemOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        // 30 levels, each with two siblings that both have the next level as /First: walked as a tree that is 2^30
        // paths; the last level's /First loops back to the top.
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /Outlines 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>",
            "<< /Type /Outlines /First 5 0 R >>",
        };
        const int levels = 30;
        for (var level = 0; level < levels; level++)
        {
            var a = 5 + level * 2;
            var child = level + 1 < levels ? a + 2 : 5;
            objects.Add($"<< /Title (L{level}a) /Next {a + 1} 0 R /First {child} 0 R /Dest [3 0 R /Fit] >>");
            objects.Add($"<< /Title (L{level}b) /First {child} 0 R /Dest [3 0 R /Fit] >>");
        }

        var outline = await new PdfNavigationService().ReadOutlineAsync(Pdf([.. objects]), ct);

        Assert.Equal(levels * 2, Count(outline));
        static int Count(IReadOnlyList<PdfBookmark> items) => items.Sum(b => 1 + Count(b.Children));
    }

    [Fact(Timeout = Timeout)]
    public async Task ReadOutline_NamedDestinationTreeWithSharedAndLoopingKids_Returns()
    {
        var ct = TestContext.Current.CancellationToken;
        // Every level of the /Dests name tree has the next level twice in /Kids (2^30 paths), the last loops to the top;
        // the destination the bookmark asks for is in none of them.
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /Outlines 4 0 R /Names << /Dests 6 0 R >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>",
            "<< /Type /Outlines /First 5 0 R >>",
            "<< /Title (Missing) /Dest (nowhere) >>",
        };
        const int levels = 30;
        for (var level = 0; level < levels; level++)
        {
            var next = level + 1 < levels ? 7 + level : 6;
            objects.Add($"<< /Kids [{next} 0 R {next} 0 R] >>");
        }

        var outline = await new PdfNavigationService().ReadOutlineAsync(Pdf([.. objects]), ct);

        Assert.Equal(-1, Assert.Single(outline).PageIndex);
    }

    [Fact(Timeout = Timeout)]
    public async Task Conformance_ActionNextLoop_AndEmbeddedFilesKidsLoop_Return()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles 6 0 R >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [4 0 R] >>",
            "<< /Type /Annot /Subtype /Link /Rect [0 0 10 10] /F 4 /A 5 0 R >>",
            "<< /S /URI /URI (https://example.com) /Next 5 0 R >>", // /Next is itself
            "<< /Kids [7 0 R 6 0 R] >>",                            // the tree is its own kid
            "<< /Names [(a.txt) 8 0 R] >>",
            "<< /Type /Filespec /F (a.txt) >>");

        var report = await new PdfConformanceService(_forms).CheckAsync(pdf, PdfProfile.PdfA3b, ct);

        Assert.Contains(report.Issues, i => i.Code == "AfRelationship");
        Assert.DoesNotContain(report.Issues, i => i.Code == "ForbiddenAction");
    }

    [Fact(Timeout = Timeout)]
    public async Task Sign_PageTreeWithALoopingKid_Returns()
    {
        var ct = TestContext.Current.CancellationToken;
        var pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 2 0 R] /Count 1 >>", // the root is its own kid
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>");
        using var cert = SelfSigned();
        using var http = new HttpClient();

        var signed = await new PdfSignatureService(http).SignAsync(pdf, new SignRequest { Certificate = cert, PageIndex = 0 }, ct);

        Assert.True(signed.Length > pdf.Length);
    }

    [Fact(Timeout = Timeout)]
    public async Task Sign_PageListedTwice_SignsTheRequestedPageIndex()
    {
        // The same page object twice in /Kids: PDFsharp lists it twice, and the page index of the request counts both.
        var ct = TestContext.Current.CancellationToken;
        var pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 3 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>");
        using var cert = SelfSigned();
        using var http = new HttpClient();

        var signed = await new PdfSignatureService(http).SignAsync(pdf,
            new SignRequest { Certificate = cert, PageIndex = 1, Rect = new PdfRect(0.1, 0.1, 0.5, 0.3) }, ct);

        var info = Assert.Single(await new PdfSignatureService(http).VerifyAsync(signed, ct));
        Assert.True(info.IntegrityOk, info.Problem);
    }

    [Theory(Timeout = Timeout)]
    [InlineData(1, 4)]
    [InlineData(2, 3)]
    public async Task Sign_PagesNodeListedTwice_SignsThePageAtTheIndexPdfsharpShows(int pageIndex, int pageObject)
    {
        // /Kids [5 5 3] with 5 a /Pages node holding page 4: PDFsharp lists pages 4, 4, 3.
        var ct = TestContext.Current.CancellationToken;
        var pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [5 0 R 5 0 R 3 0 R] /Count 3 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>",
            "<< /Type /Page /Parent 5 0 R /MediaBox [0 0 200 200] >>",
            "<< /Type /Pages /Parent 2 0 R /Kids [4 0 R] /Count 1 >>");
        using var cert = SelfSigned();
        using var http = new HttpClient();

        var signed = await new PdfSignatureService(http).SignAsync(pdf,
            new SignRequest { Certificate = cert, PageIndex = pageIndex, Rect = new PdfRect(0.1, 0.1, 0.5, 0.3) }, ct);

        Assert.True(Assert.Single(await new PdfSignatureService(http).VerifyAsync(signed, ct)).IntegrityOk);
        using var doc = PdfSharp.Pdf.IO.PdfReader.Open(new MemoryStream(signed), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        var stamped = doc.Internals.GetAllObjects().OfType<PdfSharp.Pdf.PdfDictionary>()
            .Where(o => o.Elements.GetName("/Type") == "/Page" && o.Elements.GetArray("/Annots") is { Elements.Count: > 0 })
            .Select(o => o.Reference!.ObjectID.ObjectNumber);
        Assert.Equal([pageObject], stamped);
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 SelfSigned()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Ada", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
    }

    // ── a field reached twice ────────────────────────────────────────────────

    [Fact(Timeout = Timeout)]
    public async Task Fields_ListingAKidBeforeItsParent_StillFillAndExportByTheFullName()
    {
        // Non-conforming but found in real files: /Fields [Child, Parent] with Child also in Parent /Kids.
        var ct = TestContext.Current.CancellationToken;
        var pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [5 0 R] >>",
            "<< /Fields [5 0 R 6 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /Rect [20 20 120 40] /P 3 0 R /T (Child) /FT /Tx /V (Old) /Parent 6 0 R >>",
            "<< /T (Parent) /Kids [5 0 R] >>");
        var name = Assert.Single(Assert.Single(await _forms.ReadAllWidgetsAsync(pdf, ct))).Name;
        Assert.Equal("Parent.Child", name);

        var filled = await _forms.FillFieldsAsync(pdf, new Dictionary<string, string> { [name] = "New" }, ct);

        Assert.Equal("New", Assert.Single(Assert.Single(await _forms.ReadAllWidgetsAsync(filled, ct))).Value);
        Assert.Contains("Parent.Child", Encoding.UTF8.GetString(await _forms.ExportDataAsync(pdf, FormDataFormat.Csv, ct)));
    }

    [Fact(Timeout = Timeout)]
    public async Task Fields_ListingAMiddleFieldBeforeItsParent_StillFillByTheFullName()
    {
        // /Fields [Parent, Group] with Parent also in Group /Kids: the widget's full name (over /Parent) is
        // Group.Parent.Child, so Parent's kids must also be walked under the route through Group.
        var ct = TestContext.Current.CancellationToken;
        var pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [5 0 R] >>",
            "<< /Fields [6 0 R 7 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /Rect [20 20 120 40] /P 3 0 R /T (Child) /FT /Tx /V (Old) /Parent 6 0 R >>",
            "<< /T (Parent) /Kids [5 0 R] /Parent 7 0 R >>",
            "<< /T (Group) /Kids [6 0 R] >>");
        var name = Assert.Single(Assert.Single(await _forms.ReadAllWidgetsAsync(pdf, ct))).Name;
        Assert.Equal("Group.Parent.Child", name);

        var filled = await _forms.FillFieldsAsync(pdf, new Dictionary<string, string> { [name] = "New" }, ct);

        Assert.Equal("New", Assert.Single(Assert.Single(await _forms.ReadAllWidgetsAsync(filled, ct))).Value);
    }

    [Fact(Timeout = Timeout)]
    public async Task Fields_KidsSharedAtEveryLevel_WalkStaysBounded()
    {
        // 30 levels, each field listing the next one twice in /Kids: 2^30 routes, no loop.
        var ct = TestContext.Current.CancellationToken;
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 4 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>",
            "<< /Fields [5 0 R] >>",
        };
        const int levels = 30;
        for (var level = 0; level < levels; level++)
            objects.Add(level + 1 < levels
                ? $"<< /T (L{level}) /FT /Sig /Kids [{6 + level} 0 R {6 + level} 0 R] >>"
                : $"<< /T (L{level}) /FT /Sig >>");
        var pdf = Pdf([.. objects]);

        Assert.Same(pdf, await _forms.FillFieldsAsync(pdf, new Dictionary<string, string> { ["none"] = "x" }, ct));
        // The walk ends (bounded) and, cut off, offers no field for signing: a route it did not reach could give one a value.
        Assert.Empty(await new PdfSignatureService(new HttpClient()).ListEmptySignatureFieldsAsync(pdf, ct));
    }

    // ── form XObjects (text removal behind text edits) ───────────────────────

    private static readonly string Helvetica =
        $"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /FirstChar 32 /LastChar 126 /Widths [{string.Join(' ', Enumerable.Repeat("600", 95))}] >>";

    /// <summary>A form XObject (object <paramref name="self"/>) drawing <paramref name="content"/>, with /F1 = object
    /// <paramref name="font"/> and its own resources naming the forms in <paramref name="xobjects"/>.</summary>
    private static string Form(string content, int font, string xobjects = "") =>
        $"<< /Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 {font} 0 R >> /XObject << {xobjects} >> >> " +
        $"/Length {content.Length} >>\nstream\n{content}\nendstream";

    private static int[] RemoveText(PdfSharp.Pdf.PdfDocument doc, int page, double x1, double y1, double x2, double y2) =>
        ContentTextRemover.Remove(doc.Pages[page], [new ContentTextRemover.Region(x1, y1, x2, y2, 0)], 1);

    private static PdfSharp.Pdf.PdfDocument Open(byte[] pdf) =>
        PdfSharp.Pdf.IO.PdfReader.Open(new MemoryStream(pdf), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify);

    private static IReadOnlyList<string> PageTexts(PdfSharp.Pdf.PdfDocument doc)
    {
        using var ms = new MemoryStream();
        doc.Save(ms);
        using var pig = UglyToad.PdfPig.PdfDocument.Open(ms.ToArray());
        return pig.GetPages().Select(p => p.Text).ToList();
    }

    [Fact(Timeout = Timeout)]
    public async Task TextRemoval_FormSharedByTwoPages_IsRemovedOnBoth()
    {
        await Task.Run(() =>
        {
            var pdf = Pdf(
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 500] /Contents 5 0 R /Resources << /XObject << /Fm 7 0 R >> >> >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 500] /Contents 6 0 R /Resources << /XObject << /Fm 7 0 R >> >> >>",
                Stream("q 1 0 0 1 100 100 cm /Fm Do Q"),
                Stream("q 1 0 0 1 100 400 cm /Fm Do Q"),
                Form("BT /F1 12 Tf 0 0 Td (SECRET) Tj ET", 8),
                Helvetica);
            using var doc = Open(pdf);

            Assert.Equal([6], RemoveText(doc, 0, 90, 95, 160, 120));
            Assert.Equal([6], RemoveText(doc, 1, 90, 395, 160, 420));

            Assert.All(PageTexts(doc), text => Assert.DoesNotContain("SECRET", text));
        }, TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = Timeout)]
    public async Task TextRemoval_FormDrawnTwiceOnAPage_EachPlaceIsItsOwn()
    {
        await Task.Run(() =>
        {
            // The second drawing is in the region, the first is not: only the second loses its glyphs.
            var pdf = Pdf(
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 500] /Contents 4 0 R /Resources << /XObject << /Fm 5 0 R >> >> >>",
                Stream("q 1 0 0 1 100 100 cm /Fm Do Q q 1 0 0 1 100 400 cm /Fm Do Q"),
                Form("BT /F1 12 Tf 0 0 Td (SECRET) Tj ET", 6),
                Helvetica);
            using var doc = Open(pdf);

            Assert.Equal([6], RemoveText(doc, 0, 90, 395, 160, 420));

            Assert.Single(System.Text.RegularExpressions.Regex.Matches(Assert.Single(PageTexts(doc)), "SECRET"));
        }, TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = Timeout)]
    public async Task TextRemoval_FormThatDrawsItself_Returns_AndReportsNothingRemoved()
    {
        await Task.Run(() =>
        {
            // The form draws itself 40 times: walked to depth 8 that was 40^8 walks.
            var pdf = Pdf(
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 500] /Contents 4 0 R /Resources << /XObject << /Fm 5 0 R >> >> >>",
                Stream("q 1 0 0 1 100 100 cm /Fm Do Q"),
                Form("BT /F1 12 Tf 0 0 Td (SECRET) Tj ET " + string.Concat(Enumerable.Repeat("/Fm Do ", 40)), 6, "/Fm 5 0 R"),
                Helvetica);
            using var doc = Open(pdf);

            // The drawing on the page loses its glyphs, but its edited copy still draws the original form (the loop), glyphs
            // included: no count, so the text edit covers the text.
            Assert.Equal([0], RemoveText(doc, 0, 90, 95, 160, 120));
        }, TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = Timeout)]
    public async Task TextRemoval_FormsFanningOut_StopAtTheWorkCap()
    {
        await Task.Run(() =>
        {
            // Eight distinct forms, each drawing the next 40 times (no loop): walked in full that is 40^7 form walks.
            var objects = new List<string>
            {
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 500] /Contents 4 0 R /Resources << /XObject << /F0 5 0 R >> >> >>",
                Stream("/F0 Do"),
            };
            const int forms = 8, font = 5 + forms;
            for (var i = 0; i < forms; i++)
                objects.Add(i + 1 < forms
                    ? Form(string.Concat(Enumerable.Repeat($"/F{i + 1} Do ", 40)), font, $"/F{i + 1} {6 + i} 0 R")
                    : Form("BT /F1 12 Tf 0 0 Td (DEEP) Tj ET", font));
            objects.Add(Helvetica);
            using var doc = Open(Pdf([.. objects]));

            Assert.Equal([0], RemoveText(doc, 0, 200, 200, 210, 210)); // nothing there; the walk just has to end
        }, TestContext.Current.CancellationToken);
    }
}
