using System.Text;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

public class PdfConformanceServiceTests
{
    private readonly PdfConformanceService _sut = new(new PdfFormService(new PdfiumRenderer()));

    private static async Task<byte[]> DocWithCommentAndFieldAsync()
    {
        var pdf = PdfFixtureBuilder.CreateWithText("Contratto di prova", 2);
        pdf = await new PdfCommentService().AddCommentAsync(pdf, 0, PdfRect.FromLTWH(0.5, 0.5, 0, 0), "nota", "Ada");
        var forms = new PdfFormService(new PdfiumRenderer());
        pdf = await forms.AddFieldAsync(pdf, 1, new PdfRect(0.1, 0.1, 0.5, 0.14), PdfFormFieldType.Text, "Nome");
        return await forms.FillFieldsAsync(pdf, new Dictionary<string, string> { ["Nome"] = "Ada" });
    }

    [Theory]
    [InlineData(PdfProfile.PdfA1b)]
    [InlineData(PdfProfile.PdfA2b)]
    [InlineData(PdfProfile.PdfA3u)]
    public async Task PdfA_CheckFindsProblems_ConvertFixesThem(PdfProfile profile)
    {
        var pdf = await DocWithCommentAndFieldAsync();

        var before = await _sut.CheckAsync(pdf, profile);
        Assert.False(before.Passes);
        Assert.Contains(before.Issues, i => i.Code == "OutputIntent");
        Assert.Contains(before.Issues, i => i.Code == "Xmp");

        var (converted, remaining) = await _sut.ConvertAsync(pdf, profile, new ConversionOptions());

        Assert.True(remaining.Passes, string.Join("; ", remaining.Issues.Select(i => i.Code + " " + i.Detail)));
        using var doc = PdfReader.Open(new MemoryStream(converted), PdfDocumentOpenMode.Import);
        Assert.Equal(profile.Version(), doc.Version);
        var xmp = Encoding.UTF8.GetString(((PdfDictionary)((PdfSharp.Pdf.Advanced.PdfReference)doc.Internals.Catalog.Elements["/Metadata"]!).Value).Stream!.UnfilteredValue);
        Assert.Contains($"<pdfaid:part>{profile.PdfAPart()}</pdfaid:part>", xmp);
        Assert.Contains("Ada", await new PdfTextExtractor().ExtractTextAsync(converted, 1)); // field value burnt in
        Assert.NotEmpty(await new PdfiumRenderer().RenderPageToPngAsync(converted, 0, 72));
    }

    [Fact]
    public async Task Converting_LeavesNoEarlierXmpPacketBehind()
    {
        // The input's packet (its own document id) must not stay in the file as an object nothing refers to.
        var input = await new PdfMetadataService().WriteAsync(await DocWithCommentAndFieldAsync(), new Model.PdfMetadata { Author = "Ada" });
        string earlierId;
        using (var doc = PdfReader.Open(new MemoryStream(input), PdfDocumentOpenMode.Import))
        {
            var xmp = Encoding.UTF8.GetString(((PdfDictionary)((PdfSharp.Pdf.Advanced.PdfReference)doc.Internals.Catalog.Elements["/Metadata"]!).Value).Stream!.UnfilteredValue);
            earlierId = System.Text.RegularExpressions.Regex.Match(xmp, "<xmpMM:DocumentID>([^<]+)</xmpMM:DocumentID>").Groups[1].Value;
        }
        Assert.StartsWith("uuid:", earlierId);
        Assert.True(RawPdf.Contains(input, earlierId));

        var (converted, remaining) = await _sut.ConvertAsync(input, PdfProfile.PdfA2b, new ConversionOptions());

        Assert.True(remaining.Passes, string.Join("; ", remaining.Issues.Select(i => i.Code + " " + i.Detail)));
        Assert.False(RawPdf.Contains(converted, earlierId));
        Assert.True(RawPdf.Contains(converted, "<pdfaid:part>2</pdfaid:part>"));
    }

    [Theory]
    [InlineData(PdfProfile.PdfA2b, PdfProfile.PdfA2b)]
    [InlineData(PdfProfile.PdfA1b, PdfProfile.PdfA3u)]
    [InlineData(PdfProfile.PdfA2b, PdfProfile.PdfUA1)]
    [InlineData(PdfProfile.PdfUA1, PdfProfile.PdfA2b)]
    public async Task Converting_AnAlreadyConvertedDocument_Succeeds(PdfProfile first, PdfProfile second)
    {
        var (once, _) = await _sut.ConvertAsync(await DocWithCommentAndFieldAsync(), first, new ConversionOptions());

        var (twice, remaining) = await _sut.ConvertAsync(once, second, new ConversionOptions());

        if (second.IsPdfA())
        {
            Assert.True(remaining.Passes, string.Join("; ", remaining.Issues.Select(i => i.Code + " " + i.Detail)));
            Assert.True(RawPdf.Contains(twice, $"<pdfaid:part>{second.PdfAPart()}</pdfaid:part>"));
        }
        Assert.NotEmpty(await new PdfiumRenderer().RenderPageToPngAsync(twice, 0, 72));
    }

    /// <summary>A file from another tool declaring PDF/A-1 in its XMP, with an sRGB output intent (and a PDF/X one).</summary>
    private static byte[] DeclaredPdfA(bool withPrintIntent)
    {
        byte[] Save(PdfDocument doc)
        {
            using var output = new MemoryStream();
            doc.Save(output);
            return output.ToArray();
        }
        byte[] pdfA;
        using (var doc = PdfReader.Open(new MemoryStream(PdfFixtureBuilder.CreateWithText("già PDF/A")), PdfDocumentOpenMode.Modify))
        {
            doc.SetPdfA();
            doc.Internals.Catalog.Elements.Remove("/ViewerPreferences"); // isolates the intent from that other cause
            pdfA = Save(doc);
        }
        if (!withPrintIntent) return pdfA;
        using var withX = PdfReader.Open(new MemoryStream(pdfA), PdfDocumentOpenMode.Modify);
        var intent = new PdfDictionary(withX);
        intent.Elements.SetName("/Type", "/OutputIntent");
        intent.Elements.SetName("/S", "/GTS_PDFX");
        intent.Elements.SetString("/OutputConditionIdentifier", "FOGRA39");
        ((PdfArray)withX.Internals.Catalog.Elements.GetObject("/OutputIntents")!).Elements.Add(intent);
        return Save(withX);
    }

    [Theory]
    [InlineData(PdfProfile.PdfA1b)]
    [InlineData(PdfProfile.PdfA2b)]
    [InlineData(PdfProfile.PdfUA1)]
    [InlineData(PdfProfile.PdfX4)]
    public async Task Converting_ADocumentWithAnOutputIntent_KeepsASingleSrgbIntent(PdfProfile profile)
    {
        var input = DeclaredPdfA(withPrintIntent: false);
        Assert.True(RawPdf.Contains(input, "<pdfaid:part>1</pdfaid:part>"));

        var (converted, remaining) = await _sut.ConvertAsync(input, profile, new ConversionOptions());

        if (profile.IsPdfA()) Assert.True(remaining.Passes, string.Join("; ", remaining.Issues.Select(i => i.Code + " " + i.Detail)));
        using var doc = PdfReader.Open(new MemoryStream(converted), PdfDocumentOpenMode.Import);
        var intents = (PdfArray)doc.Internals.Catalog.Elements.GetObject("/OutputIntents")!;
        Assert.Single(intents.Elements);
    }

    [Fact]
    public async Task Converting_ADocumentWithPdfAAndPrintIntents_KeepsBoth()
    {
        var input = DeclaredPdfA(withPrintIntent: true);
        var before = Intents(input);
        Assert.Equal(["GTS_PDFA1", "GTS_PDFX"], before.Select(i => i.S));

        var (toA, aReport) = await _sut.ConvertAsync(input, PdfProfile.PdfA2b, new ConversionOptions());
        var (toX, xReport) = await _sut.ConvertAsync(input, PdfProfile.PdfX4, new ConversionOptions());

        Assert.True(aReport.Passes, Describe(aReport));
        Assert.Equal(before, Intents(toA));
        Assert.Equal(before, Intents(toX));
        Assert.DoesNotContain(xReport.Issues, i => i.Code == "PrintOutputIntent");
    }

    /// <summary>One page whose output intents are (subtype, condition, ICC components or none); each profile is a
    /// stand-in stream naming its condition.</summary>
    private static byte[] WithIntents(params (string S, string Condition, int? Components)[] intents)
    {
        using var doc = PdfReader.Open(new MemoryStream(PdfFixtureBuilder.CreateWithText("intenti")), PdfDocumentOpenMode.Modify);
        var array = new PdfArray(doc);
        foreach (var (s, condition, components) in intents)
        {
            var intent = new PdfDictionary(doc);
            intent.Elements.SetName("/Type", "/OutputIntent");
            intent.Elements.SetName("/S", s);
            intent.Elements.SetString("/OutputConditionIdentifier", condition);
            if (components is { } n)
            {
                var icc = new PdfDictionary(doc);
                icc.CreateStream(Encoding.ASCII.GetBytes($"ICC stand-in for {condition}, {n} components"));
                icc.Elements.SetInteger("/N", n);
                doc.Internals.AddObject(icc);
                intent.Elements["/DestOutputProfile"] = icc.Reference;
            }
            array.Elements.Add(intent);
        }
        doc.Internals.Catalog.Elements["/OutputIntents"] = array;
        using var output = new MemoryStream();
        doc.Save(output);
        return output.ToArray();
    }

    /// <summary>The output intents of <paramref name="pdf"/>: subtype, condition, and the profile's bytes as text.</summary>
    private static List<(string S, string Condition, string? Profile)> Intents(byte[] pdf)
    {
        using var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        static PdfItem? Resolve(PdfItem? item) => item is PdfSharp.Pdf.Advanced.PdfReference r ? r.Value : item;
        return ((PdfArray)Resolve(doc.Internals.Catalog.Elements["/OutputIntents"])!).Elements.Select(Resolve).Cast<PdfDictionary>()
            .Select(i => (i.Elements.GetName("/S").TrimStart('/'), i.Elements.GetString("/OutputConditionIdentifier"),
                (Resolve(i.Elements["/DestOutputProfile"]) as PdfDictionary)?.Stream is { } s ? Encoding.ASCII.GetString(s.UnfilteredValue) : null))
            .ToList();
    }

    private static string Describe(ConformanceReport report) => string.Join("; ", report.Issues.Select(i => i.Code + " " + i.Detail));

    [Theory]
    [InlineData(PdfProfile.PdfA1b)]
    [InlineData(PdfProfile.PdfA2b)]
    [InlineData(PdfProfile.PdfA3u)]
    public async Task ACmykPdfAIntent_IsKept_ByPdfAConversion_AndReconversion(PdfProfile profile)
    {
        var input = WithIntents(("/GTS_PDFA1", "FOGRA39", 4));
        var before = Intents(input);

        var (once, report) = await _sut.ConvertAsync(input, profile, new ConversionOptions());
        var (twice, again) = await _sut.ConvertAsync(once, profile, new ConversionOptions());

        Assert.True(report.Passes, Describe(report));
        Assert.True(again.Passes, Describe(again));
        Assert.Equal(before, Intents(once));
        Assert.Equal(before, Intents(twice));
        Assert.True(RawPdf.Contains(twice, $"<pdfaid:part>{profile.PdfAPart()}</pdfaid:part>"));
        Assert.NotEmpty(await new PdfiumRenderer().RenderPageToPngAsync(twice, 0, 72));
    }

    [Theory]
    [InlineData(PdfProfile.PdfUA1)]
    [InlineData(PdfProfile.PdfX4)]
    public async Task APrintIntent_IsKept_ByUaAndX4Conversions(PdfProfile profile)
    {
        var input = WithIntents(("/GTS_PDFX", "FOGRA39", 4));
        var before = Intents(input);

        var (converted, report) = await _sut.ConvertAsync(input, profile, new ConversionOptions { Title = "T" });

        Assert.Equal(before, Intents(converted));
        Assert.DoesNotContain(report.Issues, i => i.Code is "PrintOutputIntent" or "OutputIntent" or "OutputIntentConflict");
    }

    [Fact]
    public async Task APrintIntentWithItsProfile_ToPdfA_IsKept_AndReportedAsNotFixable()
    {
        // PDF/A wants one profile for every intent: an sRGB one next to the CMYK print profile would be a second.
        var input = WithIntents(("/GTS_PDFX", "FOGRA39", 4));
        var before = Intents(input);

        var (converted, report) = await _sut.ConvertAsync(input, PdfProfile.PdfA2b, new ConversionOptions());

        Assert.Equal(before, Intents(converted));
        Assert.False(report.Passes);
        var issue = Assert.Single(report.Issues, i => i.Code == "OutputIntentConflict");
        Assert.False(issue.Fixable);
        Assert.Equal("GTS_PDFX", issue.Detail);
        Assert.DoesNotContain(report.Issues, i => i.Code == "OutputIntent");
    }

    [Fact]
    public async Task APrintIntentWithoutAProfile_ToPdfA_GetsTheSrgbIntentAlongside()
    {
        var input = WithIntents(("/GTS_PDFX", "FOGRA39", null));

        var (converted, report) = await _sut.ConvertAsync(input, PdfProfile.PdfA2b, new ConversionOptions());

        Assert.True(report.Passes, Describe(report));
        var after = Intents(converted);
        Assert.Equal(2, after.Count);
        Assert.Equal(("GTS_PDFX", "FOGRA39", (string?)null), after[0]);
        Assert.Equal(("GTS_PDFA1", "sRGB"), (after[1].S, after[1].Condition));
        Assert.NotNull(after[1].Profile);
    }

    [Fact]
    public async Task IntentsWithTwoProfiles_AreReported()
    {
        var input = WithIntents(("/GTS_PDFA1", "sRGB IEC61966-2.1", 3), ("/GTS_PDFX", "FOGRA39", 4));

        var report = await _sut.CheckAsync(input, PdfProfile.PdfA2b);

        Assert.Contains(report.Issues, i => i.Code == "OutputIntentConflict" && !i.Fixable);
        Assert.DoesNotContain(report.Issues, i => i.Code == "OutputIntent");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Converting_KeepsLoadedViewerPreferences(bool indirect)
    {
        byte[] input;
        using (var doc = PdfReader.Open(new MemoryStream(PdfFixtureBuilder.CreateWithText("x")), PdfDocumentOpenMode.Modify))
        {
            var prefs = new PdfDictionary(doc);
            prefs.Elements.SetBoolean("/HideToolbar", true);
            if (indirect) doc.Internals.AddObject(prefs);
            doc.Internals.Catalog.Elements["/ViewerPreferences"] = indirect ? prefs.Reference : prefs;
            using var output = new MemoryStream();
            doc.Save(output);
            input = output.ToArray();
        }

        var (converted, remaining) = await _sut.ConvertAsync(input, PdfProfile.PdfUA1, new ConversionOptions { Title = "T" });

        Assert.DoesNotContain(remaining.Issues, i => i.Code == "DisplayDocTitle");
        using var result = PdfReader.Open(new MemoryStream(converted), PdfDocumentOpenMode.Import);
        var loaded = (PdfDictionary)result.Internals.Catalog.Elements.GetObject("/ViewerPreferences")!;
        Assert.True(loaded.Elements.GetBoolean("/HideToolbar"));
        Assert.True(loaded.Elements.GetBoolean("/DisplayDocTitle"));
    }

    [Fact]
    public async Task PdfUA_FixesLanguageTitleAndTabs_ButReportsMissingTags()
    {
        var pdf = await DocWithCommentAndFieldAsync();
        var (_, remaining) = await _sut.ConvertAsync(pdf, PdfProfile.PdfUA1, new ConversionOptions { Title = "Contratto", Language = "it-IT" });

        Assert.Contains(remaining.Issues, i => i.Code == "NotTagged" && i.Severity == IssueSeverity.Error);
        Assert.DoesNotContain(remaining.Issues, i => i.Code is "NoLanguage" or "NoTitle" or "DisplayDocTitle" or "TabOrder");
    }

    [Theory]
    [InlineData(PdfProfile.Pdf14, "%PDF-1.4")]
    [InlineData(PdfProfile.Pdf20, "%PDF-2.0")]
    public async Task Version_IsWrittenInTheHeader(PdfProfile profile, string header)
    {
        var (converted, remaining) = await _sut.ConvertAsync(PdfFixtureBuilder.Create(1), profile, new ConversionOptions());
        Assert.StartsWith(header, Encoding.ASCII.GetString(converted, 0, 8));
        Assert.True(remaining.Passes);
    }

    [Fact]
    public async Task PdfX4_AddsTrimBoxes_ButNeedsAPrintOutputIntent()
    {
        var (_, remaining) = await _sut.ConvertAsync(PdfFixtureBuilder.CreateWithText("x"), PdfProfile.PdfX4, new ConversionOptions());
        Assert.DoesNotContain(remaining.Issues, i => i.Code == "TrimBox");
        Assert.Contains(remaining.Issues, i => i.Code == "PrintOutputIntent" && !i.Fixable);
    }
}
