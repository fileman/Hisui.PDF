using System.Buffers.Binary;
using System.Text;
using Hisui.Pdf.Core.IO;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Xunit;
using H = Hisui.Pdf.Core.Tests.AttachmentHardeningTests;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Round 3 limits of the create/export features: chained-Flate bombs, many identical keys, many-frame TIFFs,
/// associated files, names in messages, zone marks.</summary>
public class ChainedFlateBombTests
{
    private readonly PdfAttachmentService _sut = new();

    /// <summary>An attachment under /Filter [/Fl /Fl /Fl] whose last layer is a zlib stream of nothing but empty stored
    /// blocks (5 bytes each, no output): the first two layers expand about 150 times each, so 1.75 MB of PDF data is about
    /// 38 GB for the last layer to read without producing a byte.</summary>
    private static byte[] EmptyBlockBomb()
    {
        byte[] header = [0x78, 0x01];
        byte[] emptyStored = [0x00, 0x00, 0x00, 0xFF, 0xFF]; // BFINAL 0, stored; LEN 0, NLEN 0xFFFF
        var (head1, unit1) = DeflateBomb.Periodic(header, emptyStored);
        return DeflateBomb.Repeat(head1, unit1, 1_000_000);
    }

    private static byte[] BombPdf() =>
        H.ManyKeysOnOneStream(1, H.StreamObj("/Filter [/FlateDecode /FlateDecode /FlateDecode]", EmptyBlockBomb()), sharedSpec: true);

    [Fact(Timeout = 60_000)]
    public async Task Extract_LayerThatProducesNothing_StopsAtTheLimit()
    {
        var pdf = BombPdf();
        var item = Assert.Single(await _sut.ListAsync(pdf, TestContext.Current.CancellationToken));
        using var sink = new MemoryStream();
        var ex = await Assert.ThrowsAsync<AttachmentException>(() => _sut.ExtractAsync(pdf, item, sink, TestContext.Current.CancellationToken));
        Assert.Equal(AttachmentError.TooLarge, ex.Reason);
        Assert.Equal(0, sink.Length);
    }

    [Fact(Timeout = 30_000)]
    public void Decode_LayerThatProducesNothing_CanBeCancelled()
    {
        // No byte limit here: only the cancel stops the read (about 38 GB of empty blocks to go through otherwise).
        using var doc = PdfReader.Open(new MemoryStream(BombPdf()), PdfDocumentOpenMode.Import);
        var file = EmbeddedFileTree.FileStream(EmbeddedFileTree.Entries(doc)[0].Spec)!;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var stream = EmbeddedFileTree.OpenDecoded(file, "bomb", long.MaxValue, cts.Token);
        cts.CancelAfter(300);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.ThrowsAny<OperationCanceledException>(() => stream.Read(new byte[4096]));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"cancelled after {clock.Elapsed}");
    }

    [Fact]
    public void DeflateBomb_DecodesToWhatItClaims()
    {
        // The generator itself: a short bomb decodes to the head, then the unit over and over.
        byte[] unit = [1, 2, 3, 4, 5];
        var bomb = DeflateBomb.Repeat([9, 9], unit, 10);
        using var z = new System.IO.Compression.ZLibStream(new MemoryStream(bomb), System.IO.Compression.CompressionMode.Decompress);
        var buffer = new byte[2 + 5 + 258 * 10];
        z.ReadExactly(buffer);
        Assert.Equal([9, 9], buffer[..2]);
        for (var i = 2; i < buffer.Length; i++) Assert.Equal(unit[(i - 2) % 5], buffer[i]);
    }
}

/// <summary>Hand-made zlib streams of one fixed-Huffman block: some literals, then any number of identical 258-byte
/// matches, never ended. Every match is the same bits, so the encoded stream is itself periodic and can be encoded again.</summary>
internal static class DeflateBomb
{
    private sealed class Bits
    {
        private readonly List<byte> _bytes = [];
        private int _acc, _count;

        public long BitCount => _bytes.Count * 8L + _count;

        public void Put(int value, int count)
        {
            for (var i = 0; i < count; i++)
            {
                _acc |= ((value >> i) & 1) << _count;
                if (++_count == 8) { _bytes.Add((byte)_acc); _acc = 0; _count = 0; }
            }
        }

        public void Code(int code, int length) // Huffman codes go most significant bit first
        {
            for (var i = length - 1; i >= 0; i--) Put((code >> i) & 1, 1);
        }

        public byte[] ToArray() => _count == 0 ? [.. _bytes] : [.. _bytes, (byte)_acc];
    }

    private static void Literal(Bits bits, byte value)
    {
        if (value < 144) bits.Code(0x30 + value, 8);
        else bits.Code(0x190 + value - 144, 9);
    }

    private static (int Code, int Extra, int Base) Distance(int d) => d switch
    {
        <= 4 => (d - 1, 0, d),
        <= 6 => (4, 1, 5),
        <= 8 => (5, 1, 7),
        <= 12 => (6, 2, 9),
        <= 16 => (7, 2, 13),
        <= 24 => (8, 3, 17),
        <= 32 => (9, 3, 25),
        _ => throw new ArgumentOutOfRangeException(nameof(d)),
    };

    /// <summary>A zlib stream decoding to <paramref name="head"/>, then <paramref name="unit"/> repeated (one copy plus
    /// <paramref name="matches"/> × 258 bytes); also the number of bits before the first match.</summary>
    private static (byte[] Bytes, long PrefixBits, int MatchBits) Encode(byte[] head, byte[] unit, int matches)
    {
        var bits = new Bits();
        bits.Put(0x78, 8);
        bits.Put(0x01, 8);
        bits.Put(0, 1); // not the last block
        bits.Put(1, 2); // fixed Huffman codes
        foreach (var b in head) Literal(bits, b);
        foreach (var b in unit) Literal(bits, b);
        var prefix = bits.BitCount;
        var (code, extra, @base) = Distance(unit.Length);
        for (var i = 0; i < matches; i++)
        {
            bits.Code(0xC5, 8); // length 258 (symbol 285)
            bits.Code(code, 5);
            bits.Put(unit.Length - @base, extra);
        }
        return (bits.ToArray(), prefix, 8 + 5 + extra);
    }

    public static byte[] Repeat(byte[] head, byte[] unit, int matches) => Encode(head, unit, matches).Bytes;

    /// <summary>The encoding of <paramref name="head"/> + <paramref name="unit"/>… as a head and a unit of its own.</summary>
    public static (byte[] Head, byte[] Unit) Periodic(byte[] head, byte[] unit)
    {
        var (bytes, prefix, matchBits) = Encode(head, unit, 200);
        var periodBytes = Lcm(matchBits, 8) / 8;
        var start = (int)((prefix + 7) / 8);
        var newUnit = bytes[start..(start + periodBytes)];
        for (var i = start; i + 1 < bytes.Length; i++) // every whole byte after the head repeats the unit
            if (bytes[i] != newUnit[(i - start) % periodBytes]) throw new InvalidOperationException("not periodic");
        return (bytes[..start], newUnit);
    }

    private static int Lcm(int a, int b)
    {
        int x = a, y = b;
        while (y != 0) (x, y) = (y, x % y);
        return a / x * b;
    }
}

public class AttachmentKeyLimitsTests
{
    [Fact(Timeout = 30_000)]
    public void CopyInto_ManyEntriesOfOneName_CostsOneTryEach()
    {
        // 100 000 entries all named "x", each its own specification: before, every one tried "x (2)" … "x (n)" again.
        using var source = new PdfDocument();
        source.AddPage();
        var file = new PdfDictionary(source);
        file.CreateStream("hi"u8.ToArray());
        source.Internals.AddObject(file);
        var entries = new List<EmbeddedFileTree.Entry>();
        for (var i = 0; i < 100_000; i++)
        {
            var spec = new PdfDictionary(source);
            spec.Elements.SetName("/Type", "/Filespec");
            var ef = new PdfDictionary(source);
            ef.Elements["/F"] = file.Reference;
            spec.Elements["/EF"] = ef;
            source.Internals.AddObject(spec);
            entries.Add(new EmbeddedFileTree.Entry(new PdfString("x"), "x", spec.Reference!, spec));
        }
        using var target = new PdfDocument();
        target.AddPage();

        EmbeddedFileTree.CopyInto(target, entries, EmbeddedFileTree.MaxCopyBytes, TestContext.Current.CancellationToken);

        var keys = EmbeddedFileTree.Entries(target).Select(e => e.Key).ToList();
        Assert.Equal(100_000, keys.Count);
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("x (100000)", keys);
    }

    [Fact(Timeout = 60_000)]
    public async Task Build_ManyIdenticalKeysOnOneFile_KeepsOneEntry()
    {
        var names = new StringBuilder();
        for (var i = 0; i < 100_000; i++) names.Append("(x) 4 0 R ");
        var pdf = H.RawPdf(
        [
            H.Obj($"<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles << /Names [{names}] >> >> >>"),
            H.Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            H.Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>"),
            H.Obj("<< /Type /Filespec /F (x) /EF << /F 5 0 R >> >>"),
            H.StreamObj("", "content"u8.ToArray()),
        ]);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 1);
        session.AddSource(PdfFixtureBuilder.Create(1), 1);

        var built = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        Assert.Single(await new PdfAttachmentService().ListAsync(built, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CopyInto_IsCancellable()
    {
        var pdf = await new PdfAttachmentService().AddAsync(PdfFixtureBuilder.Create(1), "a.txt", "a"u8.ToArray());
        using var source = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        using var target = new PdfDocument();
        target.AddPage();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            EmbeddedFileTree.CopyInto(target, EmbeddedFileTree.Entries(source), EmbeddedFileTree.MaxCopyBytes, cts.Token));
    }

    [Fact]
    public async Task Build_AssociatedFile_StaysAssociated()
    {
        // A Factur-X / ZUGFeRD invoice: the XML is in the name tree and in the catalog's /AF.
        var pdf = H.RawPdf(
        [
            H.Obj("<< /Type /Catalog /Pages 2 0 R /AF [4 0 R] /Names << /EmbeddedFiles << /Names [(factur-x.xml) 4 0 R] >> >> >>"),
            H.Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            H.Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>"),
            H.Obj("<< /Type /Filespec /F (factur-x.xml) /UF (factur-x.xml) /AFRelationship /Data /EF << /F 5 0 R >> >>"),
            H.StreamObj("/Type /EmbeddedFile /Subtype /text#2Fxml", "<Invoice/>"u8.ToArray()),
        ]);
        var session = new PdfDocumentSession();
        session.AddSource(pdf, 1);
        session.AddSource(PdfFixtureBuilder.Create(1), 1); // a merge: built by page import

        var built = await new PdfPageService().BuildFromSessionAsync(session, TestContext.Current.CancellationToken);

        using var doc = PdfReader.Open(new MemoryStream(built), PdfDocumentOpenMode.Import);
        var af = Assert.IsType<PdfArray>(EmbeddedFileTree.Resolve(doc.Internals.Catalog.Elements["/AF"]));
        var associated = Assert.IsType<PdfDictionary>(EmbeddedFileTree.Resolve(Assert.Single(af.Elements)));
        var entry = Assert.Single(EmbeddedFileTree.Entries(doc));
        Assert.Same(entry.Spec, associated);
        Assert.Equal("/Data", associated.Elements.GetName("/AFRelationship"));
    }

    [Fact]
    public void UniqueKey_GoesOnFromTheLastNumber_AndSkipsTakenOnes()
    {
        var taken = new HashSet<string>(StringComparer.Ordinal) { "a.txt", "a (3).txt" };
        var next = new Dictionary<string, int>(StringComparer.Ordinal);
        Assert.Equal("a (2).txt", EmbeddedFileTree.UniqueKey("a.txt", taken, next));
        Assert.Equal("a (4).txt", EmbeddedFileTree.UniqueKey("a.txt", taken, next));
        Assert.Equal("a (5).txt", EmbeddedFileTree.UniqueKey("a.txt", taken, next));
        Assert.Equal("b", EmbeddedFileTree.UniqueKey("b", taken, next));
    }
}

public class AttachmentMessageTests
{
    private readonly PdfAttachmentService _sut = new();

    [Fact]
    public async Task ErrorMessages_NameTheFile_WithoutBidiOrControlCharacters()
    {
        var pdf = PdfFixtureBuilder.Create(1);
        var gone = new PdfAttachment(3, "k", "invoice\u202Etxt.exe\u0007", null, null, null);
        using var sink = new MemoryStream();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.ExtractAsync(pdf, gone, sink));
        Assert.False(ex.Message.Contains('\u202E'), ex.Message);
        Assert.False(ex.Message.Contains('\u0007'), ex.Message);

        // /UF "a" U+202E "gpj.exe": shows as "aexe.jpg".
        var lzw = H.RawPdf(
        [
            H.Obj("<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles << /Names [(k) 4 0 R] >> >> >>"),
            H.Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            H.Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>"),
            H.Obj("<< /Type /Filespec /UF <FEFF0061202E00670070006A002E006500780065> /EF << /F 5 0 R >> >>"),
            H.StreamObj("/Filter /LZWDecode", [0x80, 0x0B, 0x60, 0x50, 0x22, 0x0C, 0x0C, 0x85, 0x01]),
        ]);
        var item = Assert.Single(await _sut.ListAsync(lzw));
        var refused = await Assert.ThrowsAsync<AttachmentException>(() => _sut.ExtractAsync(lzw, item, sink));
        Assert.Equal(AttachmentError.UnsupportedEncoding, refused.Reason);
        Assert.Equal(item.DisplayName, refused.FileName);
        Assert.False(refused.Message.Contains('\u202E') || refused.FileName.Contains('\u202E'));
    }

    [Fact]
    public async Task ListedEntryWithoutContent_IsATypedError()
    {
        var pdf = H.RawPdf(
        [
            H.Obj("<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles << /Names [(empty.txt) 4 0 R] >> >> >>"),
            H.Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            H.Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>"),
            H.Obj("<< /Type /Filespec /F (empty.txt) >>"),
        ]);
        var item = Assert.Single(await _sut.ListAsync(pdf));
        using var sink = new MemoryStream();
        var ex = await Assert.ThrowsAsync<AttachmentException>(() => _sut.ExtractAsync(pdf, item, sink));
        Assert.Equal(AttachmentError.NoContent, ex.Reason);
        Assert.Equal("empty.txt", ex.FileName);
    }
}

public class ImageJobLimitsTests
{
    /// <summary>A little-endian TIFF of <paramref name="frames"/> IFDs, all of the same size and all pointing at the same
    /// single strip <paramref name="strip"/> (8-bit gray).</summary>
    private static byte[] ManyFrames(int frames, int width, int height, ushort compression, byte[] strip)
    {
        const int tags = 8, ifdSize = 2 + tags * 12 + 4;
        var first = 8 + strip.Length + (strip.Length & 1);
        var file = new byte[first + (long)frames * ifdSize];
        "II*\0"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)first);
        strip.CopyTo(file, 8);
        for (var f = 0; f < frames; f++)
        {
            var at = first + f * ifdSize;
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(at), tags);
            var e = at + 2;
            void Tag(ushort id, ushort type, uint value)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(e), id);
                BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(e + 2), type);
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(e + 4), 1);
                if (type == 3) BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(e + 8), (ushort)value);
                else BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(e + 8), value);
                e += 12;
            }
            Tag(256, 4, (uint)width);
            Tag(257, 4, (uint)height);
            Tag(258, 3, 8);
            Tag(259, 3, compression);
            Tag(262, 3, 1);
            Tag(273, 4, 8);
            Tag(278, 4, (uint)height);
            Tag(279, 4, (uint)strip.Length);
            var next = f + 1 < frames ? (uint)(at + ifdSize) : 0;
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(e), next);
        }
        return file;
    }

    [Fact(Timeout = 60_000)]
    public void ManyFramesOnOneBombStrip_StopAtTheJobPixelLimit()
    {
        // 10 000 frames of 16 MP, all on one 16 KB Deflate strip: before, each was decoded in turn (hours).
        var strip = H.Zlib(new byte[4000 * 4000]);
        var tiff = ManyFrames(10_000, 4000, 4000, 8, strip);
        var ex = Assert.Throws<ImageImportException>(() => PdfImageImporter.Create([new ImageInput("many.tif", () => tiff)],
            new ImageImportOptions(), null, TestContext.Current.CancellationToken, PdfImageImporter.MaxTotalBytes,
            new ImageJobBudget(maxPixels: 100_000_000)));
        Assert.Equal(ImageImportError.JobTooManyPixels, ex.Reason);
    }

    [Fact(Timeout = 60_000)]
    public void ManyTinyFrames_StopAtThePageLimit()
    {
        var tiff = ManyFrames(ImageImportLimits.MaxPages + 100, 1, 1, 1, [128]);
        var ex = Assert.Throws<ImageImportException>(() => PdfImageImporter.Create([new ImageInput("pages.tif", () => tiff)],
            new ImageImportOptions(), null, TestContext.Current.CancellationToken));
        Assert.Equal(ImageImportError.TooManyPages, ex.Reason);
    }

    [Fact]
    public async Task MultiPageTiff_ReportsEveryFrame()
    {
        var tiff = ManyFrames(3, 1, 1, 1, [128]);
        var reports = new List<ImageImportProgress>();
        var result = await new PdfImageImporter().CreatePdfAsync([new ImageInput("three.tif", () => tiff)], new ImageImportOptions(),
            new PdfImageImporterTests.SyncProgress<ImageImportProgress>(reports.Add), TestContext.Current.CancellationToken);
        Assert.Equal(3, result.PageCount);
        Assert.Equal([new ImageImportProgress(1, 1, 1), new ImageImportProgress(1, 1, 2), new ImageImportProgress(1, 1, 3)], reports);
    }
}

public class ZoneMarkTests
{
    [Theory]
    [InlineData("[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.invalid/\r\n", 3)]
    [InlineData("[ZoneTransfer]\nzoneid=4\n", 4)]
    [InlineData("  [ zonetransfer ]  \r\n  ZoneId = 3  \r\n", 3)] // spaces and case, as Windows allows
    [InlineData("[ZoneTransfer]\r\nZoneId=x\r\n", 3)] // in the section but not a number: internet
    [InlineData("[ZoneTransfer]\r\nZoneId=9\r\n", 4)] // above restricted: restricted
    [InlineData("ZoneId=4\r\n[Other]\r\nZoneId=4\r\n", null)] // outside [ZoneTransfer]: no zone, as for Windows
    [InlineData("[Other]\r\nZoneId=4\r\n[ZoneTransfer]\r\nZoneId=3\r\n", 3)]
    [InlineData("[ZoneTransfer]\r\nReferrerUrl=x\r\n", null)]
    [InlineData(null, null)]
    public void ZoneId_IsReadFromTheZoneTransferSectionOnly(string? zone, int? expected) => Assert.Equal(expected, ZoneIdentifier.ZoneId(zone));

    [Fact]
    public void CraftedStream_CantOutrankARealZone()
    {
        // "ZoneId=4" outside the section, which Windows ignores, must not win over a real internet zone: the zone written
        // would then be one Windows sees as none.
        var crafted = ZoneIdentifier.ZoneId("ZoneId=4\r\n[ZoneTransfer]\r\nHostUrl=x\r\n");
        var real = ZoneIdentifier.ZoneId("[ZoneTransfer]\r\nZoneId=3\r\n");
        Assert.Equal(3, ZoneIdentifier.MostRestrictive([crafted, real]));
    }

    [Fact]
    public void MostRestrictive_IsTheHighestZone()
    {
        Assert.Null(ZoneIdentifier.MostRestrictive([null, null]));
        Assert.Equal(3, ZoneIdentifier.MostRestrictive([0, null, 3, 1]));
        Assert.Equal(0, ZoneIdentifier.MostRestrictive([null, 0]));
    }

    [Fact]
    public void Format_IsTheZoneOnly()
    {
        Assert.Equal("[ZoneTransfer]\r\nZoneId=3\r\n", ZoneIdentifier.Format(3));
        Assert.Equal("[ZoneTransfer]\r\nZoneId=4\r\n", ZoneIdentifier.Format(12));
        Assert.Equal(3, ZoneIdentifier.ZoneId(ZoneIdentifier.Format(3)));
    }

    [Fact]
    public void Write_SetsARebuiltStream_ThatAReplacingMoveKeeps()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Zone streams are a Windows feature.");
            return;
        }
        var folder = Directory.CreateTempSubdirectory("hisui-zone-");
        try
        {
            var temp = Path.Combine(folder.FullName, "saved.pdf.tmp");
            File.WriteAllBytes(temp, [1, 2]);
            try { File.WriteAllText(temp + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=1\r\nHostUrl=https://example.invalid/?token=secret\r\n"); }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
            {
                Assert.Skip($"The temp volume has no alternate data streams: {ex.Message}");
            }
            ZoneIdentifier.Write(temp, 3); // replaces the stream: nothing of the old one stays
            var written = File.ReadAllText(temp + ":Zone.Identifier");
            Assert.Equal(ZoneIdentifier.Format(3), written);
            Assert.DoesNotContain("token", written, StringComparison.Ordinal);
            Assert.Equal([1, 2], File.ReadAllBytes(temp));

            // As the app saves: the temp file replaces an existing file (with a stream of its own) and keeps its mark.
            var final = Path.Combine(folder.FullName, "saved.pdf");
            File.WriteAllBytes(final, [9]);
            File.WriteAllText(final + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=0\r\n");
            File.Move(temp, final, overwrite: true);
            Assert.Equal(3, ZoneIdentifier.Read(final));
            Assert.Equal([1, 2], File.ReadAllBytes(final));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
