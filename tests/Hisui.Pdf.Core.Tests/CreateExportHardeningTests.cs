using System.IO.Compression;
using System.Text;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.IO;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using Xunit;
using Tag = Hisui.Pdf.Core.Tests.Fixtures.ImageFixtures.Tag;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Hostile and edge inputs of the create/export features (round 2 review findings).</summary>
public class TiffHardeningTests
{
    private const ushort Short = 3, Long = 4;

    [Fact(Timeout = 20_000)]
    public void StripByteCountsPastTheFile_AreRefused_BeforeAnyStripIsCopied()
    {
        // 200 000 one-row CCITT strips, every offset 0 and every byte count 0xFFFF: before the check each strip copied
        // 64 KB of the same bytes (13 GB in all).
        const int strips = 200_000;
        var data = new byte[strips * 4 + strips * 2];
        data.AsSpan(strips * 4).Fill(0xFF);
        var tiff = ImageFixtures.Tiff(
        [
            new Tag(256, Long, 1, 8), new Tag(257, Long, 1, strips), new Tag(258, Short, 1, 1), new Tag(259, Short, 1, 4),
            new Tag(262, Short, 1, 0), new Tag(278, Long, 1, 1),
            new Tag(273, Long, strips, 0, AtData: true), new Tag(279, Short, strips, strips * 4, AtData: true),
        ], data);

        var ex = Assert.Throws<ImageImportException>(() => TiffDecoder.Frames(tiff, "strips.tif", PdfImageImporter.MaxDecodedPixels, TestContext.Current.CancellationToken).ToList());
        Assert.Equal(ImageImportError.Corrupt, ex.Reason);
    }

    [Fact(Timeout = 20_000)]
    public void SixteenSamplesPerPixel_AreRefused_BeforeTheSampleBufferIsAllocated()
    {
        // 40 MP (at the pixel limit) with 16 samples of 16 bits: a 1.28 GB sample buffer before the check.
        var data = new byte[32 + 64];
        for (var i = 0; i < 16; i++) data[i * 2] = 16;
        var tiff = ImageFixtures.Tiff(
        [
            new Tag(256, Long, 1, 10_000), new Tag(257, Long, 1, 4_000), new Tag(258, Short, 16, 0, AtData: true),
            new Tag(259, Short, 1, 1), new Tag(262, Short, 1, 2), new Tag(277, Short, 1, 16),
            new Tag(273, Long, 1, 32, AtData: true), new Tag(279, Long, 1, 64),
        ], data);

        var ex = Assert.Throws<ImageImportException>(() => TiffDecoder.Frames(tiff, "wide.tif", PdfImageImporter.MaxDecodedPixels, TestContext.Current.CancellationToken).ToList());
        Assert.Equal(ImageImportError.Unsupported, ex.Reason);
    }

    [Fact(Timeout = 20_000)]
    public void SampleBytesOverTheLimit_AreRefused_EvenWithinThePixelLimit()
    {
        // 40 MP of 16-bit CMYK: 320 MB of samples, over the 6 bytes a pixel allowed.
        var data = new byte[8 + 64];
        for (var i = 0; i < 4; i++) data[i * 2] = 16;
        var tiff = ImageFixtures.Tiff(
        [
            new Tag(256, Long, 1, 10_000), new Tag(257, Long, 1, 4_000), new Tag(258, Short, 4, 0, AtData: true),
            new Tag(259, Short, 1, 1), new Tag(262, Short, 1, 5), new Tag(277, Short, 1, 4),
            new Tag(273, Long, 1, 8, AtData: true), new Tag(279, Long, 1, 64),
        ], data);

        var ex = Assert.Throws<ImageImportException>(() => TiffDecoder.Frames(tiff, "cmyk16.tif", PdfImageImporter.MaxDecodedPixels, TestContext.Current.CancellationToken).ToList());
        Assert.Equal(ImageImportError.TooManyPixels, ex.Reason);
    }

    [Fact]
    public void AssociatedAlpha_IsUnpremultiplied()
    {
        // One RGBA pixel, ExtraSamples = 1 (associated): stored (64, 0, 0) at alpha 128 is (128, 0, 0) at half opacity.
        byte[] data = [8, 0, 8, 0, 8, 0, 8, 0, 64, 0, 0, 128];
        var tiff = ImageFixtures.Tiff(
        [
            new Tag(256, Long, 1, 1), new Tag(257, Long, 1, 1), new Tag(258, Short, 4, 0, AtData: true),
            new Tag(259, Short, 1, 1), new Tag(262, Short, 1, 2), new Tag(277, Short, 1, 4), new Tag(338, Short, 1, 1),
            new Tag(273, Long, 1, 8, AtData: true), new Tag(279, Long, 1, 4),
        ], data);

        var raster = Assert.Single(TiffDecoder.Frames(tiff, "alpha.tif", 1000)).Raster!;
        Assert.Equal([128, 0, 0], raster.Data);
        Assert.Equal([128], raster.Alpha!);
    }

    [Fact]
    public void UnassociatedAlpha_IsKeptAsItIs()
    {
        byte[] data = [8, 0, 8, 0, 8, 0, 8, 0, 64, 0, 0, 128];
        var tiff = ImageFixtures.Tiff(
        [
            new Tag(256, Long, 1, 1), new Tag(257, Long, 1, 1), new Tag(258, Short, 4, 0, AtData: true),
            new Tag(259, Short, 1, 1), new Tag(262, Short, 1, 2), new Tag(277, Short, 1, 4), new Tag(338, Short, 1, 2),
            new Tag(273, Long, 1, 8, AtData: true), new Tag(279, Long, 1, 4),
        ], data);

        Assert.Equal([64, 0, 0], Assert.Single(TiffDecoder.Frames(tiff, "alpha.tif", 1000)).Raster!.Data);
    }

    [Fact]
    public async Task CcittG4_BlackIsZero_SetsBlackIs1_AndRendersInverted()
    {
        // The GDI+ fixture is WhiteIsZero (left half black); as BlackIsZero the same bits show the other way round.
        var tiff = ImageFixtures.Bytes(ImageFixtures.G4Halves40x30);
        var reader = new TiffReader(tiff);
        var photometric = reader.Directories().First()[262];
        Assert.True(reader.LittleEndian);
        tiff[photometric.ValueAt] = 1;
        tiff[photometric.ValueAt + 1] = 0;

        var result = await new PdfImageImporter().CreatePdfAsync([new ImageInput("g4.tif", () => tiff)], new ImageImportOptions());
        using (var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import))
        {
            var parms = (PdfDictionary)PdfImageImporterTests.ImageOf(doc).Elements.GetObject("/DecodeParms")!;
            Assert.True(parms.Elements.GetBoolean("/BlackIs1"));
        }
        var page = await new PdfiumRenderer().RenderPageAsync(result.Pdf, 0, 720);
        Assert.Equal((255, 255, 255), Rgb(page, page.Width / 4, page.Height / 2));
        Assert.Equal((0, 0, 0), Rgb(page, page.Width * 3 / 4, page.Height / 2));
    }

    internal static (int, int, int) Rgb(RenderedPage page, int x, int y)
    {
        var i = y * page.Stride + x * 4;
        return (page.Bgra[i + 2], page.Bgra[i + 1], page.Bgra[i]);
    }
}

public class ImageImportHardeningTests
{
    private static readonly PdfiumRenderer Renderer = new();

    private static Task<ImageImportResult> Import(byte[] image) =>
        new PdfImageImporter().CreatePdfAsync([new ImageInput("image", () => image)], new ImageImportOptions());

    [Fact]
    public void TotalLimit_CountsTheBytesStored_NotAnEstimate()
    {
        // Noise doesn't compress: about 270 KB stored, though a quarter of the raw pixels is only 67 KB.
        using var bitmap = new SKBitmap(300, 300, SKColorType.Rgba8888, SKAlphaType.Opaque);
        var random = new Random(7);
        for (var y = 0; y < 300; y++)
            for (var x = 0; x < 300; x++)
                bitmap.SetPixel(x, y, new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)));
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var png = data.ToArray();

        var ex = Assert.Throws<ImageImportException>(() => PdfImageImporter.Create([new ImageInput("noise.png", () => png)],
            new ImageImportOptions(), null, TestContext.Current.CancellationToken, maxTotalBytes: 150_000));
        Assert.Equal(ImageImportError.TotalTooLarge, ex.Reason);
        Assert.Equal(1, PdfImageImporter.Create([new ImageInput("noise.png", () => png)], new ImageImportOptions(), null,
            TestContext.Current.CancellationToken, maxTotalBytes: 400_000).PageCount);
    }

    [Fact]
    public async Task AdobeCmykJpeg_IsPassedThroughInverted_AndRendersItsColours()
    {
        var jpeg = ImageFixtures.Bytes(ImageFixtures.AdobeCmyk16x8);
        var result = await Import(jpeg);
        using (var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import))
        {
            var image = PdfImageImporterTests.ImageOf(doc);
            Assert.Equal("/DCTDecode", image.Elements.GetName("/Filter"));
            Assert.Equal("/DeviceCMYK", image.Elements.GetName("/ColorSpace"));
            Assert.Equal(jpeg, image.Stream.Value);
            var decode = image.Elements.GetArray("/Decode")!;
            Assert.Equal([1, 0, 1, 0, 1, 0, 1, 0], decode.Elements.Select(e => ((PdfInteger)e).Value));
        }
        var page = await Renderer.RenderPageAsync(result.Pdf, 0, 288);
        var (r, g, b) = TiffHardeningTests.Rgb(page, page.Width / 4, page.Height / 2); // cyan
        Assert.True(r < 100 && g > 150 && b > 150, $"cyan half is {r},{g},{b}");
        (r, g, b) = TiffHardeningTests.Rgb(page, page.Width * 3 / 4, page.Height / 2); // yellow
        Assert.True(r > 150 && g > 150 && b < 100, $"yellow half is {r},{g},{b}");
    }

    [Fact]
    public async Task ProgressiveJpeg_IsPassedThrough_AndRenders()
    {
        var jpeg = ImageFixtures.Bytes(ImageFixtures.Progressive32x16);
        var result = await Import(jpeg);
        using (var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import))
        {
            var image = PdfImageImporterTests.ImageOf(doc);
            Assert.Equal("/DCTDecode", image.Elements.GetName("/Filter"));
            Assert.Equal(jpeg, image.Stream.Value);
        }
        var page = await Renderer.RenderPageAsync(result.Pdf, 0, 288);
        var (r, g, b) = TiffHardeningTests.Rgb(page, page.Width / 4, page.Height / 2);
        Assert.True(r > 200 && g < 60 && b < 60, $"red half is {r},{g},{b}");
        (r, g, b) = TiffHardeningTests.Rgb(page, page.Width * 3 / 4, page.Height / 2);
        Assert.True(r < 60 && g < 60 && b > 200, $"blue half is {r},{g},{b}");
    }

    [Fact]
    public async Task RgbJpeg_WithAdobeTransform0_GetsColorTransform0()
    {
        var plain = ImageFixtures.Jpeg(16, 16, c => c.Clear(SKColors.Red));
        // Adobe APP14: "Adobe", version 100, flags 0 0, transform 0 (RGB stored as it is).
        byte[] app14 = [0xFF, 0xEE, 0x00, 0x0E, (byte)'A', (byte)'d', (byte)'o', (byte)'b', (byte)'e', 0x00, 0x64, 0, 0, 0, 0, 0];
        byte[] jpeg = [.. plain.AsSpan(0, 2), .. app14, .. plain.AsSpan(2)];
        var result = await Import(jpeg);
        using var doc = PdfReader.Open(new MemoryStream(result.Pdf), PdfDocumentOpenMode.Import);
        var image = PdfImageImporterTests.ImageOf(doc);
        var parms = (PdfDictionary)image.Elements.GetObject("/DecodeParms")!;
        Assert.Equal(0, parms.Elements.GetInteger("/ColorTransform"));
        Assert.False(image.Elements.ContainsKey("/Decode"));
    }
}

public class PageImageExportHardeningTests
{
    private readonly PdfPageImageExporter _sut = new(new PdfiumRenderer());

    [Fact]
    public async Task WritePages_ChecksEveryPage_BeforeWritingAny()
    {
        var pages = new PdfPageService();
        var session = new PdfDocumentSession();
        session.AddSource(PdfFixtureBuilder.Create(1), 1);
        session.AddSource(await pages.CreateBlankPageAsync(14400, 14400), 1); // page 2: too large at 300 DPI
        session.AddSource(PdfFixtureBuilder.Create(1), 1);
        var pdf = await pages.BuildFromSessionAsync(session);

        var written = new List<int>();
        var ex = await Assert.ThrowsAsync<PageTooLargeException>(() => _sut.WritePagesAsync(pdf, [0, 1, 2], PageImageFormat.Png, 300, 90,
            (k, _) => { written.Add(k); return Task.CompletedTask; }));
        Assert.Equal(1, ex.PageIndex);
        Assert.Empty(written);
    }

    [Fact]
    public async Task WritePages_HandsOverEachPageInOrder()
    {
        var pdf = PdfFixtureBuilder.Create(3);
        var written = new List<(int Index, SKEncodedImageFormat Format, int Width)>();
        await _sut.WritePagesAsync(pdf, [2, 0], PageImageFormat.Jpeg, 72, 80, (k, bytes) =>
        {
            using var codec = SKCodec.Create(new MemoryStream(bytes));
            written.Add((k, codec.EncodedFormat, codec.Info.Width));
            return Task.CompletedTask;
        });
        Assert.Equal([(0, SKEncodedImageFormat.Jpeg, 595), (1, SKEncodedImageFormat.Jpeg, 595)], written);
    }
}

public class AttachmentHardeningTests
{
    private readonly PdfAttachmentService _sut = new();

    /// <summary>A PDF of <paramref name="objects"/> (object n+1 each), binary streams allowed.</summary>
    internal static byte[] RawPdf(IReadOnlyList<byte[]> objects)
    {
        using var pdf = new MemoryStream();
        pdf.Write("%PDF-1.7\n"u8);
        var offsets = new List<long>();
        for (var n = 0; n < objects.Count; n++)
        {
            offsets.Add(pdf.Position);
            pdf.Write(Encoding.Latin1.GetBytes($"{n + 1} 0 obj\n"));
            pdf.Write(objects[n]);
            pdf.Write("\nendobj\n"u8);
        }
        var xref = pdf.Position;
        var tail = new StringBuilder($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) tail.Append($"{o:D10} 00000 n \n");
        tail.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        pdf.Write(Encoding.Latin1.GetBytes(tail.ToString()));
        return pdf.ToArray();
    }

    internal static byte[] Obj(string text) => Encoding.Latin1.GetBytes(text);

    internal static byte[] StreamObj(string dict, byte[] data) =>
        [.. Encoding.Latin1.GetBytes($"<< {dict} /Length {data.Length} >>\nstream\n"), .. data, .. "\nendstream"u8];

    internal static byte[] Zlib(byte[] data, long repeat = 1)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            for (var i = 0; i < repeat; i++) z.Write(data);
        return ms.ToArray();
    }

    /// <summary>One page and a name tree of <paramref name="keys"/> keys, each with its own file specification (objects
    /// 6 …), all pointing at the stream (object 5) made of <paramref name="stream"/>.</summary>
    internal static byte[] ManyKeysOnOneStream(int keys, byte[] stream, bool sharedSpec = false)
    {
        var names = new StringBuilder();
        for (var i = 0; i < keys; i++) names.Append($"(k{i:D5}) {(sharedSpec ? 4 : 6 + i)} 0 R ");
        var objects = new List<byte[]>
        {
            Obj($"<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles << /Names [{names}] >> >> >>"),
            Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>"),
            Obj("<< /Type /Filespec /F (shared.bin) /EF << /F 5 0 R >> >>"),
            stream,
        };
        if (!sharedSpec)
            for (var i = 0; i < keys; i++) objects.Add(Obj($"<< /Type /Filespec /F (f{i}.bin) /EF << /F 5 0 R >> >>"));
        return RawPdf(objects);
    }

    private async Task<byte[]> Extract(byte[] pdf, PdfAttachment attachment)
    {
        using var output = new MemoryStream();
        await _sut.ExtractAsync(pdf, attachment, output);
        return output.ToArray();
    }

    [Fact(Timeout = 20_000)]
    public async Task List_ManyKeysOnOneBomb_DecodesNothing()
    {
        // 4000 keys on one 100 MB Flate bomb with no /Params /Size: counting the size by decoding took 4000 × 100 MB.
        var packed = Zlib(new byte[1 << 20], 100);
        var pdf = ManyKeysOnOneStream(4000, StreamObj("/Filter /FlateDecode", packed), sharedSpec: true);

        var list = await _sut.ListAsync(pdf, TestContext.Current.CancellationToken);
        Assert.Equal(4000, list.Count);
        Assert.All(list, a =>
        {
            Assert.Equal(packed.Length, a.Size);
            Assert.True(a.SizeIsStored);
        });
    }

    [Fact]
    public async Task List_DeclaredSize_IsNotMarkedStored()
    {
        var pdf = await _sut.AddAsync(PdfFixtureBuilder.Create(1), "a.txt", Encoding.ASCII.GetBytes(new string('a', 4000)));
        var item = Assert.Single(await _sut.ListAsync(pdf));
        Assert.Equal(4000, item.Size);
        Assert.False(item.SizeIsStored);
    }

    [Fact]
    public async Task ChainedFlate_IsStreamed_AndOtherChainsAreRefused()
    {
        var twice = Zlib(Zlib("hello"u8.ToArray()));
        var pdf = ManyKeysOnOneStream(1, StreamObj("/Filter [/FlateDecode /FlateDecode]", twice), sharedSpec: true);
        using (var doc = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import))
        {
            var file = EmbeddedFileTree.FileStream(EmbeddedFileTree.Entries(doc)[0].Spec)!;
            using var stream = EmbeddedFileTree.OpenDecoded(file);
            Assert.IsType<ZLibStream>(stream); // decoded as it is read (the caller's limit applies), not as a whole
        }
        Assert.Equal("hello"u8.ToArray(), await Extract(pdf, Assert.Single(await _sut.ListAsync(pdf))));

        var lzw = ManyKeysOnOneStream(1, StreamObj("/Filter [/FlateDecode /LZWDecode]", twice), sharedSpec: true);
        var ex = await Assert.ThrowsAsync<AttachmentException>(async () => await Extract(lzw, Assert.Single(await _sut.ListAsync(lzw))));
        Assert.Equal(AttachmentError.UnsupportedEncoding, ex.Reason);
    }

    [Fact(Timeout = 60_000)]
    public async Task Build_KeysSharingOneStream_CopyItOnce()
    {
        // 1000 file specifications on one 30 KB stream: one copy each made a 30 MB document.
        var data = new byte[30_000];
        new Random(3).NextBytes(data);
        var source = ManyKeysOnOneStream(1000, StreamObj("", data));
        var session = new PdfDocumentSession();
        session.AddSource(source, 1);
        session.AddSource(PdfFixtureBuilder.Create(1), 1); // two sources: built by page import, attachments copied over
        var built = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        Assert.True(built.Length < 1_000_000, $"built document is {built.Length} bytes");
        var list = await _sut.ListAsync(built);
        Assert.Equal(1000, list.Count);
        Assert.Equal(data, await Extract(built, list[0]));
        Assert.Equal(data, await Extract(built, list[^1]));
    }

    [Fact]
    public async Task CopyInto_OverTheBudget_FailsInsteadOfDroppingFiles()
    {
        var data = new byte[5000];
        new Random(4).NextBytes(data);
        var pdf = await _sut.AddAsync(PdfFixtureBuilder.Create(1), "a.bin", data);
        using var source = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        using var target = new PdfDocument();
        target.AddPage();
        var ex = Assert.Throws<AttachmentException>(() => EmbeddedFileTree.CopyInto(target, EmbeddedFileTree.Entries(source), maxBytes: 1000));
        Assert.Equal(AttachmentError.TotalTooLarge, ex.Reason);
        EmbeddedFileTree.CopyInto(target, EmbeddedFileTree.Entries(source), maxBytes: 10_000);
        Assert.Single(EmbeddedFileTree.Entries(target));
    }

    [Fact]
    public async Task DuplicatedPage_BlankPage_AndDeletedPage_KeepTheAttachmentOnce()
    {
        var pages = new PdfPageService();
        var pdf = await _sut.AddAsync(PdfFixtureBuilder.Create(2), "a.txt", "one"u8.ToArray());

        var duplicated = new PdfDocumentSession();
        duplicated.AddSource(pdf, 2);
        duplicated.Duplicate([0], await pages.BuildPagesAsync(duplicated, [0]), 1);
        Assert.Single(await _sut.ListAsync(await pages.BuildFromSessionAsync(duplicated)));

        var blank = new PdfDocumentSession();
        blank.AddSource(pdf, 2);
        blank.InsertSource(await pages.CreateBlankPageAsync(595, 842), 1, 1);
        Assert.Single(await _sut.ListAsync(await pages.BuildFromSessionAsync(blank)));

        var deleted = new PdfDocumentSession();
        deleted.AddSource(pdf, 2);
        deleted.RemoveAt([1]);
        var built = await pages.BuildFromSessionAsync(deleted);
        var item = Assert.Single(await _sut.ListAsync(built));
        Assert.Equal("one"u8.ToArray(), await Extract(built, item));
    }

    [Fact]
    public void LoneSurrogate_InAName_IsDropped()
    {
        Assert.Equal("ab.txt", AttachmentNames.SafeFileName("a\uD800b.txt"));
        Assert.Equal("ab.txt", AttachmentNames.SafeFileName("a\uDC00b.txt"));
        Assert.Equal("a😀.txt", AttachmentNames.SafeFileName("a😀.txt")); // a pair stays
    }

    [Fact]
    public void DisplayName_HidesBidiOverrides_AndFolders()
    {
        var attachment = new PdfAttachment(0, "k", "..\\in\u202Egpj.exe", null, null, null);
        Assert.Equal("ingpj.exe", attachment.DisplayName);
        Assert.True(AttachmentNames.IsExecutable(attachment.DisplayName));
    }

    [Theory]
    [InlineData("invoice.doc")]
    [InlineData("sheet.xls")]
    [InlineData("deck.ppt")]
    [InlineData("page.html")]
    [InlineData("image.svg")]
    [InlineData("query.search-ms")]
    [InlineData("remote.rdp")]
    [InlineData("pack.cab")]
    public void IsExecutable_FlagsMacroAndScriptHostTypes(string name) => Assert.True(AttachmentNames.IsExecutable(name));

    [Theory]
    [InlineData("factur-x.xml")]
    [InlineData("photo.jpg")]
    [InlineData("table.xlsx")]
    public void IsExecutable_LeavesPlainDataTypes(string name) => Assert.False(AttachmentNames.IsExecutable(name));
}

public class ZoneIdentifierTests
{
    [Fact]
    public void Copy_CarriesTheZoneStream_AndWritesNothingWithoutOne()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Zone streams are a Windows feature.");
            return;
        }
        var folder = Directory.CreateTempSubdirectory("hisui-zone-");
        try
        {
            var source = Path.Combine(folder.FullName, "downloaded.pdf");
            var target = Path.Combine(folder.FullName, "extracted.doc");
            File.WriteAllBytes(source, [1]);
            File.WriteAllBytes(target, [2]);
            const string zone = "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.invalid/a.pdf\r\n";
            try { File.WriteAllText(source + ":Zone.Identifier", zone); }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
            {
                Assert.Skip($"The temp volume has no alternate data streams: {ex.Message}");
            }

            Assert.True(ZoneIdentifier.Copy(source, target));
            Assert.Equal(3, ZoneIdentifier.Read(target));
            // Rebuilt: the zone only, never the source's URL.
            Assert.Equal(ZoneIdentifier.Format(3), File.ReadAllText(target + ":Zone.Identifier"));
            Assert.DoesNotContain("HostUrl", File.ReadAllText(target + ":Zone.Identifier"), StringComparison.Ordinal);
            Assert.Equal([2], File.ReadAllBytes(target)); // the content is untouched

            var plain = Path.Combine(folder.FullName, "local.pdf");
            var other = Path.Combine(folder.FullName, "other.txt");
            File.WriteAllBytes(plain, [3]);
            File.WriteAllBytes(other, [4]);
            Assert.False(ZoneIdentifier.Copy(plain, other));
            Assert.Null(ZoneIdentifier.Read(other));
            Assert.False(File.Exists(other + ":Zone.Identifier"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
