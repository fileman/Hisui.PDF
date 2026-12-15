using System.Text;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

public class PageRangesTests
{
    [Theory]
    [InlineData("1-3, 5", 10, new[] { 0, 1, 2, 4 })]
    [InlineData("3-1", 10, new[] { 0, 1, 2 })]
    [InlineData("2;2 4", 10, new[] { 1, 3 })]
    [InlineData("7", 7, new[] { 6 })]
    public void Parse_ValidInput_GivesZeroBasedPagesInTypedOrder(string text, int count, int[] expected) =>
        Assert.Equal(expected, PageRanges.Parse(text, count));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")]
    [InlineData("11")]
    [InlineData("1-11")]
    [InlineData("a")]
    [InlineData("1-")]
    [InlineData("1-2000000000")]
    public void Parse_InvalidInput_IsNull(string text) => Assert.Null(PageRanges.Parse(text, 10));

    [Theory]
    [InlineData(new[] { 4, 0, 1, 2, 2 }, "1-3, 5")]
    [InlineData(new[] { 6 }, "7")]
    [InlineData(new[] { 0, 2, 4, 5 }, "1, 3, 5-6")]
    public void Format_CollapsesRuns_AndParsesBack(int[] indices, string expected)
    {
        Assert.Equal(expected, PageRanges.Format(indices));
        Assert.Equal(indices.Distinct().Order(), PageRanges.Parse(expected, 10));
    }
}

public class AttachmentNamesTests
{
    [Theory]
    [InlineData(@"..\..\x", "x")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"C:\Windows\System32\evil.dll", "evil.dll")]
    [InlineData("/abs/path/report.pdf", "report.pdf")]
    [InlineData("..", "attachment")]
    [InlineData(".", "attachment")]
    [InlineData("", "attachment")]
    [InlineData(null, "attachment")]
    [InlineData("a:b.txt", "a_b.txt")]
    [InlineData("file.txt:hidden", "file.txt_hidden")]
    [InlineData("run.exe. . ", "run.exe")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("in\u202Egpj.exe", "ingpj.exe")]
    [InlineData("a\tb\nc.txt", "abc.txt")]
    [InlineData("what?<>|*\".txt", "what______.txt")]
    public void SafeFileName_ReducesHostileNames(string? name, string expected) =>
        Assert.Equal(expected, AttachmentNames.SafeFileName(name));

    [Fact]
    public void SafeFileName_LongName_KeepsItsExtension()
    {
        var name = AttachmentNames.SafeFileName(new string('a', 500) + ".pdf");
        Assert.Equal(AttachmentNames.MaxLength, name.Length);
        Assert.EndsWith(".pdf", name);
    }

    [Theory]
    [InlineData("setup.exe", true)]
    [InlineData("x.BAT", true)]
    [InlineData("script.ps1", true)]
    [InlineData("a.js", true)]
    [InlineData("b.vbs", true)]
    [InlineData("c.scr", true)]
    [InlineData("d.lnk", true)]
    [InlineData("e.msi", true)]
    [InlineData("f.cmd", true)]
    [InlineData("run.exe.", true)]
    [InlineData(@"..\dir\tool.exe", true)]
    [InlineData("in\u202Egpj.exe", true)]
    [InlineData("report.pdf", false)]
    [InlineData("data.csv", false)]
    [InlineData("noext", false)]
    public void IsExecutable_FlagsTypesThatRunCode(string name, bool expected) =>
        Assert.Equal(expected, AttachmentNames.IsExecutable(name));
}

public class PdfImageImporterTests
{
    private readonly PdfImageImporter _sut = new();
    private static readonly PdfiumRenderer Renderer = new();

    private Task<ImageImportResult> Import(params byte[][] images) => Import(new ImageImportOptions(), images);

    private Task<ImageImportResult> Import(ImageImportOptions options, params byte[][] images) =>
        _sut.CreatePdfAsync(images.Select((b, i) => new ImageInput($"img{i}", () => b)).ToList(), options);

    private static async Task<IReadOnlyList<PdfPageSize>> Sizes(byte[] pdf) => await Renderer.GetPageSizesAsync(pdf);

    private static (byte R, byte G, byte B) Pixel(RenderedPage page, int x, int y)
    {
        var i = y * page.Stride + x * 4;
        return (page.Bgra[i + 2], page.Bgra[i + 1], page.Bgra[i]);
    }

    [Fact]
    public async Task Png_WithoutResolution_IsPlacedAt96Dpi()
    {
        var result = await Import(ImageFixtures.Png(960, 480, SKColors.Green));
        Assert.Equal(1, result.PageCount);
        var size = Assert.Single(await Sizes(result.Pdf));
        Assert.Equal(720, size.Width, 1);
        Assert.Equal(360, size.Height, 1);
    }

    [Fact]
    public async Task Png_WithPhys_UsesItsResolution()
    {
        var result = await Import(ImageFixtures.Png(960, 480, SKColors.Green, pixelsPerMetre: 11811)); // 300 DPI
        var size = Assert.Single(await Sizes(result.Pdf));
        Assert.Equal(230.4, size.Width, 1);
        Assert.Equal(115.2, size.Height, 1);
    }

    [Fact]
    public async Task Bmp_IsDecoded_AtItsResolution()
    {
        var result = await Import(ImageFixtures.Bmp(30, 20, SKColors.Red, 3780)); // ≈ 96 DPI
        var size = Assert.Single(await Sizes(result.Pdf));
        Assert.Equal(22.5, size.Width, 1);
        var page = await Renderer.RenderPageAsync(result.Pdf, 0, 72);
        var (r, g, b) = Pixel(page, page.Width / 2, page.Height / 2);
        Assert.True(r > 200 && g < 60 && b < 60, $"centre is {r},{g},{b}");
    }

    [Fact]
    public async Task Png_WithTransparency_GetsAnSMask()
    {
        var result = await Import(ImageFixtures.Png(10, 10, new SKColor(255, 0, 0, 128)));
        using var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import);
        Assert.True(ImageOf(doc).Elements.ContainsKey("/SMask"));
    }

    [Fact]
    public async Task Jpeg_IsEmbeddedByteForByte()
    {
        var jpeg = ImageFixtures.Jpeg(64, 48, c => c.DrawRect(0, 0, 32, 48, new SKPaint { Color = SKColors.Red }));
        var result = await Import(jpeg);
        using var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import);
        var image = ImageOf(doc);
        Assert.Equal("/DCTDecode", image.Elements.GetName("/Filter"));
        Assert.Equal(jpeg, image.Stream.Value);
    }

    [Theory]
    [InlineData(1, "top-left")]
    [InlineData(3, "bottom-right")]
    [InlineData(6, "top-right")]
    [InlineData(8, "bottom-left")]
    public async Task Jpeg_ExifOrientation_TurnsThePage(int orientation, string redCorner)
    {
        // Stored 200x100: a red square in the top-left corner on white.
        var jpeg = ImageFixtures.WithExifOrientation(
            ImageFixtures.Jpeg(200, 100, c => c.DrawRect(0, 0, 50, 50, new SKPaint { Color = SKColors.Red })), orientation);
        var result = await Import(jpeg);

        using (var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import))
            Assert.Equal(jpeg, ImageOf(doc).Stream.Value); // still passed through

        var size = Assert.Single(await Sizes(result.Pdf));
        var turned = orientation >= 5;
        Assert.Equal(turned ? 75 : 150, size.Width, 1);
        Assert.Equal(turned ? 150 : 75, size.Height, 1);

        var page = await Renderer.RenderPageAsync(result.Pdf, 0, 72);
        var corners = new Dictionary<string, (int X, int Y)>
        {
            ["top-left"] = (8, 8),
            ["top-right"] = (page.Width - 9, 8),
            ["bottom-left"] = (8, page.Height - 9),
            ["bottom-right"] = (page.Width - 9, page.Height - 9),
        };
        foreach (var (name, (x, y)) in corners)
        {
            var (r, g, b) = Pixel(page, x, y);
            var red = r > 200 && g < 80 && b < 80;
            Assert.True(red == (name == redCorner), $"orientation {orientation}: {name} is {r},{g},{b}");
        }
    }

    [Fact]
    public async Task FitA4_TurnsThePageToTheImage_AndKeepsMargins()
    {
        var result = await Import(new ImageImportOptions(ImagePageSize.FitA4, 36), ImageFixtures.Png(2000, 1000, SKColors.Blue));
        var size = Assert.Single(await Sizes(result.Pdf));
        Assert.Equal(841.89, size.Width, 0);
        Assert.Equal(595.28, size.Height, 0);

        var place = PdfImageImporter.Place(2000, 1000, null, null, new ImageImportOptions(ImagePageSize.FitA4, 36));
        Assert.Equal(841.89 - 72, place.Width, 2);
        Assert.Equal(36, place.X, 2);
        Assert.True(place.Y >= 36);
    }

    [Fact]
    public void FitA4_SmallImage_IsNotEnlarged()
    {
        var place = PdfImageImporter.Place(96, 96, null, null, new ImageImportOptions(ImagePageSize.FitA4));
        Assert.Equal(72, place.Width, 3);
        Assert.Equal((PdfImageImporter.A4Width - 72) / 2, place.X, 3);
    }

    [Theory]
    [InlineData(100000, 10, 72.0)]   // 100000 pt wide: scaled to 14400
    [InlineData(1, 1, 4800.0)]       // a dot at 4800 DPI: grown to 3 pt
    [InlineData(100, 100, 1.0)]      // nonsense resolution: 96 DPI
    public void Place_ImageSize_StaysWithinPdfLimits(int w, int h, double dpi)
    {
        var place = PdfImageImporter.Place(w, h, dpi, dpi, new ImageImportOptions());
        Assert.InRange(place.PageWidth, 3, 14400);
        Assert.InRange(place.PageHeight, 3, 14400);
        if (dpi == 1.0) Assert.Equal(75, place.PageWidth, 3);
    }

    [Fact]
    public async Task HugeImage_FailsWithAClearError_BeforeDecoding()
    {
        var ex = await Assert.ThrowsAsync<ImageImportException>(() => Import(ImageFixtures.PngHeaderOnly(20000, 20000)));
        Assert.Equal(ImageImportError.TooManyPixels, ex.Reason);
        Assert.Equal("img0", ex.FileName);
    }

    [Fact]
    public async Task NotAnImage_IsUnsupported()
    {
        var ex = await Assert.ThrowsAsync<ImageImportException>(() => Import(Encoding.ASCII.GetBytes("just some text, not a picture")));
        Assert.Equal(ImageImportError.Unsupported, ex.Reason);
    }

    [Fact]
    public async Task Cancelled_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _sut.CreatePdfAsync([new ImageInput("a", () => ImageFixtures.Png(4, 4, SKColors.Red))], new ImageImportOptions(), null, cts.Token));
    }

    [Fact]
    public async Task Progress_CountsImagesAndPages()
    {
        var reports = new List<ImageImportProgress>();
        var progress = new SyncProgress<ImageImportProgress>(reports.Add);
        await _sut.CreatePdfAsync(
            [new ImageInput("a", () => ImageFixtures.Png(4, 4, SKColors.Red)), new ImageInput("b", () => ImageFixtures.Png(4, 4, SKColors.Blue))],
            new ImageImportOptions(), progress);
        Assert.Equal([new ImageImportProgress(1, 2, 1), new ImageImportProgress(2, 2, 2)], reports);
    }

    // ── TIFF ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Tiff_Lzw_DecodesEveryPixel_AndItsResolution()
    {
        var frame = Assert.Single(TiffDecoder.Frames(ImageFixtures.Bytes(ImageFixtures.LzwRgb24x16), "lzw", 1_000_000));
        Assert.Equal(150, frame.DpiX!.Value, 3);
        var raster = frame.Raster!;
        Assert.Equal(3, raster.Components);
        for (var y = 0; y < 16; y++)
            for (var x = 0; x < 24; x++)
            {
                var i = (y * 24 + x) * 3;
                Assert.Equal(((x * 10) % 256, (y * 15) % 256, (x * 7 + y * 3) % 256),
                    ((int)raster.Data[i], (int)raster.Data[i + 1], (int)raster.Data[i + 2]));
            }
    }

    [Fact]
    public async Task Tiff_MultiPage_GivesAPagePerFrame_PredictorIncluded()
    {
        var result = await Import(ImageFixtures.Bytes(ImageFixtures.MultiPageLzw));
        Assert.Equal(2, result.PageCount);
        var sizes = await Sizes(result.Pdf);
        Assert.True(sizes[0].Width > sizes[0].Height);
        Assert.True(sizes[1].Width < sizes[1].Height);

        var first = await Renderer.RenderPageAsync(result.Pdf, 0, 144);
        var second = await Renderer.RenderPageAsync(result.Pdf, 1, 144);
        Assert.Equal((255, 0, 0), ToInts(Pixel(first, first.Width / 2, first.Height / 2)));
        Assert.Equal((0, 0, 255), ToInts(Pixel(second, second.Width / 2, second.Height / 2)));
    }

    [Fact]
    public async Task Tiff_CcittG4_IsPassedThrough_AndRendersRight()
    {
        var result = await Import(ImageFixtures.Bytes(ImageFixtures.G4Halves40x30));
        using (var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import))
            Assert.Equal("/CCITTFaxDecode", ImageOf(doc).Elements.GetName("/Filter"));
        var size = Assert.Single(await Sizes(result.Pdf));
        Assert.Equal(14.4, size.Width, 1); // 40 px at 200 DPI

        var page = await Renderer.RenderPageAsync(result.Pdf, 0, 720);
        Assert.Equal((0, 0, 0), ToInts(Pixel(page, page.Width / 4, page.Height / 2)));
        Assert.Equal((255, 255, 255), ToInts(Pixel(page, page.Width * 3 / 4, page.Height / 2)));
    }

    [Fact]
    public async Task Tiff_CcittG3_IsUnsupported_WithAReason()
    {
        var ex = await Assert.ThrowsAsync<ImageImportException>(() => Import(ImageFixtures.Bytes(ImageFixtures.G3Halves40x30)));
        Assert.Equal(ImageImportError.Unsupported, ex.Reason);
        Assert.Contains("Group 3", ex.Detail);
    }

    [Fact]
    public void Tiff_LoopingIfdChain_Ends()
    {
        var tiff = ImageFixtures.Bytes(ImageFixtures.LzwRgb24x16);
        // Point the IFD's "next" offset back at itself.
        var ifd = BitConverter.ToInt32(tiff, 4);
        var count = BitConverter.ToUInt16(tiff, ifd);
        BitConverter.GetBytes(ifd).CopyTo(tiff, ifd + 2 + count * 12);
        Assert.Single(TiffDecoder.Frames(tiff, "loop", 1_000_000));
    }

    [Fact]
    public void PackBits_RoundTrips()
    {
        var row = new byte[] { 1, 1, 1, 1, 2, 3, 4, 4, 5, 5, 5, 255, 255, 255, 255, 255, 255, 9 };
        using var encoded = new MemoryStream();
        PackBits.Encode(row, encoded);
        var decoded = new byte[row.Length];
        PackBits.Decode(encoded.ToArray(), decoded);
        Assert.Equal(row, decoded);
    }

    private static (int, int, int) ToInts((byte R, byte G, byte B) p) => (p.R, p.G, p.B);

    internal static PdfDictionary ImageOf(PdfDocument doc)
    {
        var resources = (PdfDictionary)Resolve(doc.Pages[0].Elements["/Resources"])!;
        var xobjects = (PdfDictionary)Resolve(resources.Elements["/XObject"])!;
        return (PdfDictionary)Resolve(xobjects.Elements.Values.First())!;
    }

    private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;

    internal sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

public class PdfPageImageExporterTests
{
    private static readonly PdfiumRenderer Renderer = new();
    private readonly PdfPageImageExporter _sut = new(Renderer);

    [Theory]
    [InlineData(PageImageFormat.Png, 72, 595, 842)]
    [InlineData(PageImageFormat.Png, 150, 1239, 1754)]
    [InlineData(PageImageFormat.Jpeg, 150, 1239, 1754)]
    public async Task RenderPage_HasThePixelSizeOfTheDpi(PageImageFormat format, int dpi, int width, int height)
    {
        var pdf = PdfFixtureBuilder.Create(2);
        var bytes = await _sut.RenderPageAsync(pdf, 1, format, dpi);
        using var codec = SKCodec.Create(new MemoryStream(bytes));
        Assert.Equal(format == PageImageFormat.Png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, codec.EncodedFormat);
        Assert.Equal(width, codec.Info.Width);
        Assert.Equal(height, codec.Info.Height);
    }

    [Fact]
    public async Task Tiff_HasAPagePerChosenPage_ReadableBack()
    {
        var pdf = PdfFixtureBuilder.Create(4);
        using var output = new MemoryStream();
        var progress = new List<int>();
        await _sut.WriteTiffAsync(pdf, PageRanges.Parse("1, 3-4", 4)!, 72, output, new SyncProgress(progress.Add));
        Assert.Equal([1, 2, 3], progress);

        var frames = TiffDecoder.Frames(output.ToArray(), "out", 10_000_000).ToList();
        Assert.Equal(3, frames.Count);
        foreach (var frame in frames)
        {
            Assert.Equal(595, frame.Width);
            Assert.Equal(842, frame.Height);
            Assert.Equal(72, frame.DpiX!.Value, 3);
        }

        // The TIFF pixels are the renderer's: the fixture's steel-blue bar on page 1.
        var expected = await Renderer.RenderPageAsync(pdf, 0, 72);
        var raster = frames[0].Raster!;
        for (var (x, y) = (100, 60); x < 110; x++)
        {
            var i = (y * 595 + x) * 3;
            var e = y * expected.Stride + x * 4;
            Assert.Equal((expected.Bgra[e + 2], expected.Bgra[e + 1], expected.Bgra[e]), (raster.Data[i], raster.Data[i + 1], raster.Data[i + 2]));
        }
    }

    [Fact]
    public async Task CroppedPage_ExportsAsDisplayed()
    {
        var session = new PdfDocumentSession();
        session.AddSource(PdfFixtureBuilder.Create(1), 1);
        session.SetCrops([(0, new PageBox(0, 0, 300, 400))]);
        var built = await new PdfPageService().BuildFromSessionAsync(session);
        var png = await _sut.RenderPageAsync(built, 0, PageImageFormat.Png, 72);
        using var codec = SKCodec.Create(new MemoryStream(png));
        Assert.Equal(300, codec.Info.Width);
        Assert.Equal(400, codec.Info.Height);
    }

    [Fact]
    public async Task OversizedPage_FailsBeforeRendering()
    {
        var huge = await new PdfPageService().CreateBlankPageAsync(14400, 14400);
        await Assert.ThrowsAsync<PageTooLargeException>(() => _sut.RenderPageAsync(huge, 0, PageImageFormat.Png, 72));
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<PageTooLargeException>(() => _sut.WriteTiffAsync(huge, [0], 72, output));
        Assert.Equal(0, output.Length);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(5000)]
    public async Task DpiOutOfRange_Throws(int dpi) =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _sut.RenderPageAsync(PdfFixtureBuilder.Create(1), 0, PageImageFormat.Png, dpi));

    private sealed class SyncProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}

public class PdfTextExporterTests
{
    private static TextWord W(string text, double left, double top, double right, double bottom, bool horizontal = true) =>
        new() { Text = text, BoundingBox = new PdfRect(left, top, right, bottom), IsHorizontal = horizontal };

    [Fact]
    public void Paragraphs_JoinLines_SplitOnBlankLines_AndUnhyphenate()
    {
        var words = new List<TextWord>
        {
            W("First", 0.1, 0.10, 0.2, 0.12), W("para-", 0.21, 0.10, 0.3, 0.12),
            W("graph", 0.1, 0.125, 0.2, 0.145), W("ends.", 0.21, 0.125, 0.3, 0.145),
            W("Second", 0.1, 0.20, 0.2, 0.22), W("one.", 0.21, 0.20, 0.3, 0.22),
        };
        Assert.Equal(["First paragraph ends.", "Second one."], PdfTextExporter.Paragraphs(words));
    }

    [Fact]
    public void Html_IsEscaped_AndHasASectionPerPage()
    {
        IReadOnlyList<IReadOnlyList<TextWord>> pages =
        [
            [W("<script>alert(1)</script>", 0.1, 0.1, 0.5, 0.12), W("&", 0.51, 0.1, 0.52, 0.12)],
            [],
            [W("\"q\"\u0001", 0.1, 0.1, 0.2, 0.12)],
        ];
        var html = PdfTextExporter.Html(pages, new HtmlExportOptions("T<i>tle", "it", "Pagina {0}"));
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp;", html);
        Assert.Contains("<title>T&lt;i&gt;tle</title>", html);
        Assert.Contains("lang=\"it\"", html);
        Assert.Equal(3, html.Split("<section").Length - 1);
        Assert.Contains("<h2>Pagina 3</h2>", html);
        Assert.False(html.Contains('\u0001'), "control characters are removed");
        Assert.Contains("&quot;q&quot;</p>", html);
    }

    [Fact]
    public void Html_BadHeadingFormat_OrLanguage_FallsBack()
    {
        var html = PdfTextExporter.Html([[]], new HtmlExportOptions("t", "en\" onload=\"x", "Page {1}"));
        Assert.Contains("lang=\"en\"", html);
        Assert.Contains("<h2>1</h2>", html);
    }

    [Fact]
    public async Task ExportHtml_ReadsTheDocumentText()
    {
        var pdf = PdfFixtureBuilder.CreateWithText("Hello <world> & more", pageCount: 2);
        var html = await new PdfTextExporter(new PdfTextExtractor()).ExportHtmlAsync(pdf, new HtmlExportOptions("doc"));
        Assert.Equal(2, html.Split("<section").Length - 1);
        Assert.Contains("&lt;world&gt;", html);
    }
}

public class PdfAttachmentServiceTests
{
    private const int Timeout = 20_000;
    private readonly PdfAttachmentService _sut = new();

    private static byte[] Random(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private async Task<byte[]> Extract(byte[] pdf, PdfAttachment attachment)
    {
        using var output = new MemoryStream();
        await _sut.ExtractAsync(pdf, attachment, output);
        return output.ToArray();
    }

    [Fact]
    public async Task AddListExtractRemove_RoundTrip()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        Assert.Empty(await _sut.ListAsync(pdf));

        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("compressible text ", 500)));
        var binary = Random(5000, 1); // incompressible: stored as it is
        var modified = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var one = await _sut.AddAsync(pdf, "notes.txt", text, "Some notes", modified);
        var two = await _sut.AddAsync(one, "blob.bin", binary);

        var list = await _sut.ListAsync(two);
        Assert.Equal(["blob.bin", "notes.txt"], list.Select(a => a.FileName)); // sorted by key
        var notes = list.Single(a => a.FileName == "notes.txt");
        Assert.Equal("Some notes", notes.Description);
        Assert.Equal(text.Length, notes.Size);
        Assert.Equal(modified.UtcDateTime, notes.Modified!.Value.UtcDateTime, TimeSpan.FromSeconds(1));
        Assert.Equal(text, await Extract(two, notes));
        Assert.Equal(binary, await Extract(two, list.Single(a => a.FileName == "blob.bin")));

        var removed = await _sut.RemoveAsync(two, list.Single(a => a.FileName == "blob.bin"));
        var left = Assert.Single(await _sut.ListAsync(removed));
        Assert.Equal("notes.txt", left.FileName);
        Assert.Equal(-1, removed.AsSpan().IndexOf(binary.AsSpan(0, 64))); // the data is gone, not just unlisted

        var none = await _sut.RemoveAsync(removed, left);
        Assert.Empty(await _sut.ListAsync(none));
        Assert.Equal(1, await new PdfPageService().GetPageCountAsync(none));
    }

    [Fact]
    public async Task Add_SameName_GetsAUniqueKey_AndAHostileNameIsReduced()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        pdf = await _sut.AddAsync(pdf, "a.txt", [1]);
        pdf = await _sut.AddAsync(pdf, "a.txt", [2]);
        pdf = await _sut.AddAsync(pdf, @"..\..\Windows\evil.exe", [3]);
        var names = (await _sut.ListAsync(pdf)).Select(a => a.FileName).ToList();
        Assert.Equal(["a (2).txt", "a.txt", "evil.exe"], names);
    }

    [Fact]
    public async Task Remove_WithAStaleEntry_Fails()
    {
        var pdf = await _sut.AddAsync(PdfFixtureBuilder.Create(1), "a.txt", [1]);
        var stale = new PdfAttachment(0, "other.txt", "other.txt", null, 1, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.RemoveAsync(pdf, stale));
    }

    [Fact]
    public async Task List_FromAFileWithAHostileName_ReportsItAsWritten_ForTheCallerToSanitize()
    {
        var pdf = CyclicStructureTests.Pdf(
            "<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles << /Names [(x) 4 0 R] >> >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>",
            "<< /Type /Filespec /F (..\\\\..\\\\x.bat) /EF << /F 5 0 R >> >>",
            "<< /Length 4 >>\nstream\necho\nendstream");
        var item = Assert.Single(await _sut.ListAsync(pdf));
        Assert.Equal(@"..\..\x.bat", item.FileName);
        Assert.Equal(4, item.Size);
        Assert.Equal("x.bat", AttachmentNames.SafeFileName(item.FileName));
        Assert.True(AttachmentNames.IsExecutable(item.FileName));
        Assert.Equal("echo"u8.ToArray(), await Extract(pdf, item));
    }

    [Fact(Timeout = Timeout)]
    public async Task CyclicNameTree_IsWalkedOnce_AndEditsEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        // The root lists a leaf and itself; the leaf lists the root again.
        var pdf = CyclicStructureTests.Pdf(
            "<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles 4 0 R >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>",
            "<< /Kids [5 0 R 4 0 R 5 0 R] >>",
            "<< /Names [(a.txt) 6 0 R] /Kids [4 0 R] >>",
            "<< /Type /Filespec /F (a.txt) /EF << /F 7 0 R >> >>",
            "<< /Length 5 >>\nstream\nhello\nendstream");
        var item = Assert.Single(await _sut.ListAsync(pdf, ct));
        Assert.Equal("hello"u8.ToArray(), await Extract(pdf, item));

        var added = await _sut.AddAsync(pdf, "b.txt", [1, 2], ct: ct);
        Assert.Equal(["a.txt", "b.txt"], (await _sut.ListAsync(added, ct)).Select(a => a.FileName));
        var removed = await _sut.RemoveAsync(pdf, item, ct);
        Assert.Empty(await _sut.ListAsync(removed, ct));
    }

    [Fact]
    public async Task Extract_DecompressionBomb_StopsAtTheLimit()
    {
        // 600 MB of zeros, Flate-compressed to well under 1 MB.
        byte[] packed;
        using (var ms = new MemoryStream())
        {
            using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
            {
                var zeros = new byte[1 << 20];
                for (var i = 0; i < 600; i++) z.Write(zeros);
            }
            packed = ms.ToArray();
        }
        var header = "%PDF-1.7\n";
        var objects = new List<byte[]>
        {
            Encoding.Latin1.GetBytes("<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles << /Names [(bomb.bin) 4 0 R] >> >> >>"),
            Encoding.Latin1.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Encoding.Latin1.GetBytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>"),
            Encoding.Latin1.GetBytes("<< /Type /Filespec /F (bomb.bin) /EF << /F 5 0 R >> >>"),
            (byte[])[.. Encoding.Latin1.GetBytes($"<< /Length {packed.Length} /Filter /FlateDecode >>\nstream\n"), .. packed, .. "\nendstream"u8],
        };
        using var pdfStream = new MemoryStream();
        pdfStream.Write(Encoding.Latin1.GetBytes(header));
        var offsets = new List<long>();
        for (var n = 0; n < objects.Count; n++)
        {
            offsets.Add(pdfStream.Position);
            pdfStream.Write(Encoding.Latin1.GetBytes($"{n + 1} 0 obj\n"));
            pdfStream.Write(objects[n]);
            pdfStream.Write("\nendobj\n"u8);
        }
        var xref = pdfStream.Position;
        var tail = new StringBuilder($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) tail.Append($"{o:D10} 00000 n \n");
        tail.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        pdfStream.Write(Encoding.Latin1.GetBytes(tail.ToString()));
        var pdf = pdfStream.ToArray();

        var item = Assert.Single(await _sut.ListAsync(pdf));
        Assert.Equal(packed.Length, item.Size); // the stored size: listing never decodes
        Assert.True(item.SizeIsStored);
        using var sink = new CountingStream();
        var ex = await Assert.ThrowsAsync<AttachmentException>(() => _sut.ExtractAsync(pdf, item, sink));
        Assert.Equal(AttachmentError.TooLarge, ex.Reason);
        Assert.True(sink.Count <= IPdfAttachmentService.MaxFileBytes);
    }

    [Fact]
    public async Task UntouchedDocument_BuildsByteIdentical_AndUndoOfAnAddRestoresIt()
    {
        var original = PdfFixtureBuilder.Create(2);
        var session = new PdfDocumentSession();
        var id = session.AddSource(original, 2);
        await _sut.ListAsync(session.GetSource(id)); // reading changes nothing
        var pages = new PdfPageService();
        Assert.Same(original, await pages.BuildFromSessionAsync(session));

        session.UpdateSource(id, await _sut.AddAsync(original, "a.txt", [1, 2, 3]));
        Assert.Single(await _sut.ListAsync(await pages.BuildFromSessionAsync(session)));
        Assert.True(session.Undo());
        Assert.Same(original, await pages.BuildFromSessionAsync(session));
    }

    [Fact]
    public async Task MergedDocument_KeepsEverySourcesAttachments()
    {
        var first = await _sut.AddAsync(PdfFixtureBuilder.Create(1), "a.txt", "one"u8.ToArray());
        var second = await _sut.AddAsync(PdfFixtureBuilder.Create(1), "a.txt", "two"u8.ToArray());
        var session = new PdfDocumentSession();
        session.AddSource(first, 1);
        session.AddSource(second, 1);
        var built = await new PdfPageService().BuildFromSessionAsync(session);

        var list = await _sut.ListAsync(built);
        Assert.Equal(["a (2).txt", "a.txt"], list.Select(a => a.Key));
        Assert.All(list, a => Assert.Equal("a.txt", a.FileName));
        Assert.Equal("one"u8.ToArray(), await Extract(built, list.Single(a => a.Key == "a.txt")));
        Assert.Equal("two"u8.ToArray(), await Extract(built, list.Single(a => a.Key == "a (2).txt")));
    }

    private sealed class CountingStream : Stream
    {
        public long Count { get; private set; }
        public override void Write(byte[] buffer, int offset, int count) => Count += count;
        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Count;
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
