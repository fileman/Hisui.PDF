using System.Buffers.Binary;
using System.IO.Compression;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Services;

/// <summary>Decoded pixels ready for a PDF image XObject: packed rows of <see cref="Components"/> samples (1 gray, 3 RGB,
/// 4 CMYK) of <see cref="BitsPerComponent"/> bits (1: 0 = black), and an optional 8-bit alpha plane.</summary>
internal sealed class RasterImage
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Components { get; init; }
    public required int BitsPerComponent { get; init; }
    public required byte[] Data { get; init; }
    public byte[]? Alpha { get; init; }
}

/// <summary>One CCITT Group 4 strip, embedded as it is (CCITTFaxDecode).</summary>
internal sealed record CcittStrip(int FirstRow, int Rows, byte[] Data);

/// <summary>An image to place on a page: its stored size, EXIF/TIFF orientation (1..8), resolution if known, and exactly
/// one of a pass-through JPEG, decoded pixels or CCITT strips.</summary>
internal sealed class SourceImage
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public int Orientation { get; init; } = 1;
    public double? DpiX { get; init; }
    public double? DpiY { get; init; }
    public JpegHeader? Jpeg { get; init; }
    public byte[]? JpegBytes { get; init; }
    public RasterImage? Raster { get; init; }
    public IReadOnlyList<CcittStrip>? Ccitt { get; init; }
    /// <summary>For <see cref="Ccitt"/>: 1 bits are black (TIFF BlackIsZero).</summary>
    public bool CcittBlackIs1 { get; init; }
}

/// <summary>An IFD entry: field type, value count and where the value bytes start.</summary>
internal readonly record struct TiffEntry(ushort Type, uint Count, long ValueAt);

/// <summary>
/// Reads the TIFF structure (header, IFD chain, tag values) of a whole file or of an EXIF block. Every offset is
/// bounds-checked (<see cref="InvalidDataException"/>) and the IFD chain stops at a loop or after <see cref="MaxFrames"/>.
/// BigTIFF is not read.
/// </summary>
internal sealed class TiffReader
{
    public const int MaxFrames = 10_000;

    private readonly byte[] _d;
    private readonly bool _le;

    public TiffReader(byte[] data)
    {
        _d = data;
        if (data.Length < 8) throw new InvalidDataException("Not a TIFF structure.");
        _le = data[0] == 'I' && data[1] == 'I';
        if (!_le && !(data[0] == 'M' && data[1] == 'M')) throw new InvalidDataException("Not a TIFF structure.");
        var magic = U16(2);
        if (magic == 43) throw new NotSupportedException("BigTIFF");
        if (magic != 42) throw new InvalidDataException("Not a TIFF structure.");
    }

    public static bool IsTiff(ReadOnlySpan<byte> d) =>
        d.Length >= 4 && ((d[0] == 'I' && d[1] == 'I' && d[2] == 42 && d[3] == 0) || (d[0] == 'M' && d[1] == 'M' && d[2] == 0 && d[3] == 42) ||
                          (d[0] == 'I' && d[1] == 'I' && d[2] == 43 && d[3] == 0) || (d[0] == 'M' && d[1] == 'M' && d[2] == 0 && d[3] == 43));

    public bool LittleEndian => _le;
    public int Length => _d.Length;

    public ushort U16(long at)
    {
        if (at < 0 || at + 2 > _d.Length) throw new InvalidDataException("TIFF offset out of range.");
        var s = _d.AsSpan((int)at, 2);
        return _le ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);
    }

    public uint U32(long at)
    {
        if (at < 0 || at + 4 > _d.Length) throw new InvalidDataException("TIFF offset out of range.");
        var s = _d.AsSpan((int)at, 4);
        return _le ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s);
    }

    /// <summary>The bytes at [<paramref name="at"/>, +<paramref name="count"/>), cut at the end of the data (a truncated
    /// last strip still decodes what is there).</summary>
    public ReadOnlySpan<byte> Bytes(long at, long count)
    {
        if (at < 0 || at > _d.Length || count < 0) throw new InvalidDataException("TIFF offset out of range.");
        return _d.AsSpan((int)at, (int)Math.Min(count, _d.Length - at));
    }

    /// <summary>The IFDs in chain order; a chain that loops or runs past <see cref="MaxFrames"/> ends there.</summary>
    public IEnumerable<Dictionary<ushort, TiffEntry>> Directories()
    {
        var seen = new HashSet<long>();
        long at = U32(4);
        while (at != 0 && seen.Count < MaxFrames && seen.Add(at))
        {
            var count = U16(at);
            var entries = new Dictionary<ushort, TiffEntry>(count);
            for (var i = 0; i < count; i++)
            {
                var e = at + 2 + i * 12L;
                var tag = U16(e);
                var type = U16(e + 2);
                var n = U32(e + 4);
                var size = TypeSize(type);
                if (size == 0) continue; // unknown type: skip the field
                var bytes = (long)n * size;
                entries.TryAdd(tag, new TiffEntry(type, n, bytes <= 4 ? e + 8 : U32(e + 8)));
            }
            yield return entries;
            at = U32(at + 2 + count * 12L);
        }
    }

    private static int TypeSize(ushort type) => type switch
    {
        1 or 2 or 6 or 7 => 1,
        3 or 8 => 2,
        4 or 9 or 11 or 13 => 4,
        5 or 10 or 12 => 8,
        _ => 0,
    };

    /// <summary>Integer values (BYTE, SHORT, LONG) of <paramref name="tag"/>; null when absent or of another type.</summary>
    public long[]? Ints(Dictionary<ushort, TiffEntry> ifd, ushort tag)
    {
        if (!ifd.TryGetValue(tag, out var e)) return null;
        var size = TypeSize(e.Type);
        if (e.Type is not (1 or 3 or 4)) return null;
        if (e.Count > (_d.Length - Math.Max(0, e.ValueAt)) / size) throw new InvalidDataException($"TIFF tag {tag} runs past the end of the file.");
        var values = new long[e.Count];
        for (var i = 0; i < values.Length; i++)
            values[i] = e.Type switch
            {
                1 => Bytes(e.ValueAt + i, 1)[0],
                3 => U16(e.ValueAt + i * 2L),
                _ => U32(e.ValueAt + i * 4L),
            };
        return values;
    }

    public long? Int(Dictionary<ushort, TiffEntry> ifd, ushort tag) => Ints(ifd, tag) is { Length: > 0 } v ? v[0] : null;

    /// <summary>The first RATIONAL (or integer) value of <paramref name="tag"/>.</summary>
    public double? Rational(Dictionary<ushort, TiffEntry> ifd, ushort tag)
    {
        if (!ifd.TryGetValue(tag, out var e) || e.Count == 0) return null;
        if (e.Type == 5)
        {
            var num = U32(e.ValueAt);
            var den = U32(e.ValueAt + 4);
            return den == 0 ? null : (double)num / den;
        }
        return Int(ifd, tag);
    }
}

/// <summary>Baseline TIFF frames to <see cref="SourceImage"/>s.</summary>
internal static class TiffDecoder
{
    /// <summary>
    /// The pages of a TIFF file, one at a time (reduced-resolution thumbnails skipped). Pixels are decoded for
    /// uncompressed, PackBits, LZW and Deflate data (horizontal predictor included) in bilevel, gray, RGB(A), palette and
    /// CMYK, 1–16 bits per sample (16 reduced to 8); CCITT Group 4 strips are passed through undecoded. Not read: tiles,
    /// planar (separate) samples, CCITT Group 3, JPEG compression, YCbCr/Lab, float samples.
    /// </summary>
    /// <param name="budget">The conversion's limits, charged before each frame is decoded (none: no limit beyond
    /// <paramref name="maxPixels"/> per frame).</param>
    public static IEnumerable<SourceImage> Frames(byte[] data, string name, long maxPixels, CancellationToken ct = default,
        ImageJobBudget? budget = null)
    {
        TiffReader reader;
        try { reader = new TiffReader(data); }
        catch (NotSupportedException) { throw new ImageImportException(ImageImportError.Unsupported, name, "BigTIFF is not supported"); }
        catch (InvalidDataException ex) { throw new ImageImportException(ImageImportError.Corrupt, name, ex.Message, ex); }

        using var directories = reader.Directories().GetEnumerator();
        while (true)
        {
            Dictionary<ushort, TiffEntry> ifd;
            try
            {
                if (!directories.MoveNext()) yield break;
                ifd = directories.Current;
            }
            catch (InvalidDataException ex) { throw new ImageImportException(ImageImportError.Corrupt, name, ex.Message, ex); }

            ct.ThrowIfCancellationRequested();
            SourceImage? frame;
            try { frame = Decode(reader, ifd, name, maxPixels, ct, budget); }
            catch (InvalidDataException ex) { throw new ImageImportException(ImageImportError.Corrupt, name, ex.Message, ex); }
            if (frame is not null) yield return frame;
        }
    }

    private const ushort NewSubfileType = 254, SubfileType = 255, ImageWidth = 256, ImageLength = 257, BitsPerSample = 258,
        Compression = 259, Photometric = 262, FillOrder = 266, StripOffsets = 273, Orientation = 274, SamplesPerPixel = 277,
        RowsPerStrip = 278, StripByteCounts = 279, XResolution = 282, YResolution = 283, PlanarConfig = 284,
        ResolutionUnit = 296, Predictor = 317, ColorMap = 320, TileWidth = 322, TileOffsets = 324, InkSet = 332,
        ExtraSamples = 338, SampleFormat = 339;

    /// <summary>Most samples per pixel read: CMYK plus one alpha.</summary>
    private const int MaxSamplesPerPixel = 5;

    /// <summary>Bilevel CCITT images are not decoded here, so they may have this many times the pixel limit.</summary>
    private const int BilevelPixelFactor = 8;

    private static SourceImage? Decode(TiffReader r, Dictionary<ushort, TiffEntry> ifd, string name, long maxPixels, CancellationToken ct,
        ImageJobBudget? budget)
    {
        if (((r.Int(ifd, NewSubfileType) ?? 0) & 1) != 0 || r.Int(ifd, SubfileType) == 2) return null; // a thumbnail
        budget?.Page(name);

        ImageImportException Unsupported(string what) => new(ImageImportError.Unsupported, name, what);

        var width = r.Int(ifd, ImageWidth) ?? 0;
        var height = r.Int(ifd, ImageLength) ?? 0;
        if (width <= 0 || height <= 0 || width > 1_000_000 || height > 1_000_000) throw new InvalidDataException("Bad TIFF image size.");
        var compression = (int)(r.Int(ifd, Compression) ?? 1);
        var photometric = (int)(r.Int(ifd, Photometric) ?? (compression is 2 or 3 or 4 ? 0 : -1));
        var spp = (int)(r.Int(ifd, SamplesPerPixel) ?? 1);
        var bpsAll = r.Ints(ifd, BitsPerSample) ?? [1];
        var bps = (int)bpsAll[0];
        if (spp < 1 || bpsAll.Any(b => b != bps)) throw Unsupported("mixed bits per sample");
        if (spp > MaxSamplesPerPixel) throw Unsupported($"{spp} samples per pixel");
        if (bps is not (1 or 2 or 4 or 8 or 16)) throw Unsupported($"{bps} bits per sample");
        if (spp > 1 && (r.Int(ifd, PlanarConfig) ?? 1) != 1) throw Unsupported("planar (separate) samples");
        if (ifd.ContainsKey(TileWidth) || ifd.ContainsKey(TileOffsets)) throw Unsupported("tiled TIFF");
        if ((r.Int(ifd, SampleFormat) ?? 1) != 1) throw Unsupported("floating-point or signed samples");

        var orientation = (int)(r.Int(ifd, Orientation) ?? 1);
        if (orientation is < 1 or > 8) orientation = 1;
        var (dpiX, dpiY) = Resolution(r, ifd);

        var offsets = r.Ints(ifd, StripOffsets) ?? throw new InvalidDataException("TIFF without strip offsets.");
        var counts = r.Ints(ifd, StripByteCounts);
        var rowsPerStrip = r.Int(ifd, RowsPerStrip) ?? height;
        if (rowsPerStrip <= 0 || rowsPerStrip > height) rowsPerStrip = height;
        var strips = (int)((height + rowsPerStrip - 1) / rowsPerStrip);
        if (offsets.Length < strips) throw new InvalidDataException("TIFF with too few strips.");
        if (counts is null || counts.Length < strips)
        {
            if (strips != 1 || compression != 1) throw new InvalidDataException("TIFF without strip byte counts.");
            counts = [r.Length - offsets[0]];
        }
        var reverseBits = (r.Int(ifd, FillOrder) ?? 1) == 2;
        var rowBytes = (width * spp * bps + 7) / 8;

        if (compression is 2 or 3) throw Unsupported("CCITT Group 3 compression");
        if (compression is 6 or 7) throw Unsupported("JPEG compression in TIFF");
        if (compression is not (1 or 4 or 5 or 8 or 32946 or 32773)) throw Unsupported($"compression {compression}");

        // What each strip may read: up to the end of the file, and no more than its rows for uncompressed data. In a sound
        // file the strips don't overlap, so together they fit in the file: byte counts that claim more (strips piled on the
        // same bytes, or counts far past their data) would make every strip copy the file again, so they are refused here,
        // before anything is copied or allocated.
        var lengths = new long[strips];
        long sum = 0;
        for (var s = 0; s < strips; s++)
        {
            if (offsets[s] < 0 || offsets[s] > r.Length) throw new InvalidDataException("TIFF strip offset out of range.");
            var length = Math.Min(counts[s], r.Length - offsets[s]);
            if (compression == 1) length = Math.Min(length, Math.Min(rowsPerStrip, height - s * rowsPerStrip) * rowBytes);
            lengths[s] = length;
            sum += length;
        }
        if (sum > r.Length) throw new InvalidDataException("TIFF strip byte counts add up to more than the file.");

        byte[] StripData(int s)
        {
            var bytes = r.Bytes(offsets[s], lengths[s]).ToArray();
            if (reverseBits) for (var i = 0; i < bytes.Length; i++) bytes[i] = ReverseBits(bytes[i]);
            return bytes;
        }

        if (compression == 4)
        {
            if (bps != 1 || spp != 1 || photometric is not (0 or 1)) throw new InvalidDataException("CCITT data that is not bilevel.");
            if (width * height > maxPixels * BilevelPixelFactor)
                throw new ImageImportException(ImageImportError.TooManyPixels, name, $"{width}x{height} pixels");
            var list = new List<CcittStrip>(strips);
            for (var s = 0; s < strips; s++)
            {
                ct.ThrowIfCancellationRequested();
                var first = (int)(s * rowsPerStrip);
                list.Add(new CcittStrip(first, (int)Math.Min(rowsPerStrip, height - first), StripData(s)));
            }
            return new SourceImage
            {
                Width = (int)width, Height = (int)height, Orientation = orientation, DpiX = dpiX, DpiY = dpiY,
                Ccitt = list, CcittBlackIs1 = photometric == 1,
            };
        }
        if (width * height > maxPixels)
            throw new ImageImportException(ImageImportError.TooManyPixels, name, $"{width}x{height} pixels");

        // Decode every strip into one buffer of packed rows: at most 6 bytes a pixel (16-bit RGB) at the pixel limit.
        var total = rowBytes * height;
        if (total > maxPixels * 6 || total > Array.MaxLength)
            throw new ImageImportException(ImageImportError.TooManyPixels, name, $"{width}x{height} pixels, {total} bytes of samples");
        budget?.Decode(name, width * height);
        var raw = new byte[total];
        var predictor = (int)(r.Int(ifd, Predictor) ?? 1);
        if (predictor is not (1 or 2)) throw Unsupported($"predictor {predictor}");
        if (predictor == 2 && bps is not (8 or 16)) throw Unsupported($"predictor with {bps} bits per sample");
        for (var s = 0; s < strips; s++)
        {
            ct.ThrowIfCancellationRequested();
            var firstRow = s * rowsPerStrip;
            var rows = Math.Min(rowsPerStrip, height - firstRow);
            var target = raw.AsSpan((int)(firstRow * rowBytes), (int)(rows * rowBytes));
            var src = StripData(s);
            switch (compression)
            {
                case 1: src.AsSpan(0, Math.Min(src.Length, target.Length)).CopyTo(target); break;
                case 32773: PackBits.Decode(src, target); break;
                case 5:
                    if (src.Length > 1 && src[0] == 0 && (src[1] & 1) != 0) throw Unsupported("old-style LZW");
                    Lzw.Decode(src, target);
                    break;
                default: Inflate(src, target); break;
            }
            if (predictor == 2)
                for (var row = 0; row < rows; row++)
                    UndoPredictor(target.Slice((int)(row * rowBytes), (int)rowBytes), (int)width, spp, bps, r.LittleEndian);
        }

        var raster = ToRaster(r, ifd, raw, (int)width, (int)height, (int)rowBytes, photometric, spp, bps, Unsupported);
        return new SourceImage
        {
            Width = (int)width, Height = (int)height, Orientation = orientation, DpiX = dpiX, DpiY = dpiY, Raster = raster,
        };
    }

    private static (double?, double?) Resolution(TiffReader r, Dictionary<ushort, TiffEntry> ifd)
    {
        var unit = r.Int(ifd, ResolutionUnit) ?? 2;
        var scale = unit switch { 2 => 1.0, 3 => 2.54, _ => 0 };
        if (scale == 0) return (null, null);
        var x = r.Rational(ifd, XResolution) * scale;
        var y = r.Rational(ifd, YResolution) * scale;
        return (x, y ?? x);
    }

    private static RasterImage ToRaster(TiffReader r, Dictionary<ushort, TiffEntry> ifd, byte[] raw, int width, int height,
        int rowBytes, int photometric, int spp, int bps, Func<string, ImageImportException> unsupported)
    {
        var extra = r.Ints(ifd, ExtraSamples);
        var le = r.LittleEndian;

        // Sample (x, channel) of a row, as 8 bits.
        int Sample8(int rowStart, int x, int ch)
        {
            var index = x * spp + ch;
            switch (bps)
            {
                case 8: return raw[rowStart + index];
                case 16: return raw[rowStart + index * 2 + (le ? 1 : 0)];
                default:
                    var bit = index * bps;
                    var value = (raw[rowStart + bit / 8] >> (8 - bps - bit % 8)) & ((1 << bps) - 1);
                    return value * 255 / ((1 << bps) - 1);
            }
        }
        int Raw(int rowStart, int x) // the unscaled index of a palette image
        {
            if (bps == 8) return raw[rowStart + x];
            if (bps == 16) return le ? raw[rowStart + x * 2] | raw[rowStart + x * 2 + 1] << 8 : raw[rowStart + x * 2] << 8 | raw[rowStart + x * 2 + 1];
            var bit = x * bps;
            return (raw[rowStart + bit / 8] >> (8 - bps - bit % 8)) & ((1 << bps) - 1);
        }

        int colorChannels;
        switch (photometric)
        {
            case 0 or 1: colorChannels = 1; break;
            case 2: colorChannels = 3; break;
            case 3: colorChannels = 1; break;
            case 5:
                if ((r.Int(ifd, InkSet) ?? 1) != 1) throw unsupported("non-CMYK separations");
                colorChannels = 4;
                break;
            default: throw unsupported($"photometric interpretation {photometric}");
        }
        if (spp < colorChannels) throw new InvalidDataException("Fewer samples than colour channels.");
        var hasAlpha = spp > colorChannels && extra is { Length: > 0 } && extra[0] is 1 or 2;
        var premultiplied = hasAlpha && extra![0] == 1; // associated alpha: colours were multiplied by it

        // A bilevel image stays 1 bit per pixel.
        if (photometric is 0 or 1 && bps == 1 && spp == 1)
        {
            if (photometric == 0) for (var i = 0; i < raw.Length; i++) raw[i] ^= 0xFF; // WhiteIsZero: 1 was black
            return new RasterImage { Width = width, Height = height, Components = 1, BitsPerComponent = 1, Data = raw };
        }

        var components = photometric == 3 ? 3 : colorChannels;
        var data = new byte[(long)width * height * components];
        var alpha = hasAlpha ? new byte[(long)width * height] : null;
        long[]? map = null;
        var mapSize = 0;
        if (photometric == 3)
        {
            if (spp != 1) throw unsupported("palette image with extra samples");
            mapSize = 1 << bps;
            map = r.Ints(ifd, ColorMap);
            if (map is null || map.Length < 3 * mapSize) throw new InvalidDataException("Palette image without a colour map.");
        }

        var o = 0;
        var a = 0;
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * rowBytes;
            for (var x = 0; x < width; x++)
            {
                if (map is not null)
                {
                    var index = Raw(rowStart, x);
                    data[o++] = (byte)(map[index] >> 8);
                    data[o++] = (byte)(map[index + mapSize] >> 8);
                    data[o++] = (byte)(map[index + 2 * mapSize] >> 8);
                    continue;
                }
                var av = alpha is null ? 255 : Sample8(rowStart, x, colorChannels);
                for (var c = 0; c < colorChannels; c++)
                {
                    var v = Sample8(rowStart, x, c);
                    if (premultiplied) v = av == 0 ? 0 : Math.Min(255, (v * 255 + av / 2) / av);
                    data[o++] = (byte)(photometric == 0 ? 255 - v : v);
                }
                if (alpha is not null) alpha[a++] = (byte)av;
            }
        }
        if (alpha is not null && Array.TrueForAll(alpha, v => v == 255)) alpha = null;
        return new RasterImage { Width = width, Height = height, Components = components, BitsPerComponent = 8, Data = data, Alpha = alpha };
    }

    private static void UndoPredictor(Span<byte> row, int width, int spp, int bps, bool le)
    {
        if (bps == 8)
        {
            for (var i = spp; i < Math.Min(row.Length, width * spp); i++) row[i] += row[i - spp];
            return;
        }
        for (var i = spp; i < Math.Min(row.Length / 2, width * spp); i++)
        {
            var at = i * 2;
            var prev = (i - spp) * 2;
            ushort cur = le ? BinaryPrimitives.ReadUInt16LittleEndian(row[at..]) : BinaryPrimitives.ReadUInt16BigEndian(row[at..]);
            ushort before = le ? BinaryPrimitives.ReadUInt16LittleEndian(row[prev..]) : BinaryPrimitives.ReadUInt16BigEndian(row[prev..]);
            var sum = (ushort)(cur + before);
            if (le) BinaryPrimitives.WriteUInt16LittleEndian(row[at..], sum);
            else BinaryPrimitives.WriteUInt16BigEndian(row[at..], sum);
        }
    }

    /// <summary>Inflates zlib data into <paramref name="target"/>, never more than it holds.</summary>
    private static void Inflate(byte[] src, Span<byte> target)
    {
        try
        {
            using var z = new ZLibStream(new MemoryStream(src, writable: false), CompressionMode.Decompress);
            z.ReadAtLeast(target, target.Length, throwOnEndOfStream: false);
        }
        catch (InvalidDataException) { /* damaged data: what decoded so far stays, the rest is blank */ }
    }

    internal static byte ReverseBits(byte b)
    {
        b = (byte)((b & 0xF0) >> 4 | (b & 0x0F) << 4);
        b = (byte)((b & 0xCC) >> 2 | (b & 0x33) << 2);
        return (byte)((b & 0xAA) >> 1 | (b & 0x55) << 1);
    }
}

/// <summary>PackBits (TIFF compression 32773).</summary>
internal static class PackBits
{
    /// <summary>Decodes into <paramref name="target"/>, stopping when it is full or the input ends.</summary>
    public static void Decode(ReadOnlySpan<byte> src, Span<byte> target)
    {
        int i = 0, o = 0;
        while (o < target.Length && i < src.Length)
        {
            var n = (sbyte)src[i++];
            if (n >= 0)
            {
                var count = Math.Min(Math.Min(n + 1, src.Length - i), target.Length - o);
                src.Slice(i, count).CopyTo(target[o..]);
                i += n + 1;
                o += count;
            }
            else if (n != -128)
            {
                if (i >= src.Length) break;
                var value = src[i++];
                var count = Math.Min(1 - n, target.Length - o);
                target.Slice(o, count).Fill(value);
                o += count;
            }
        }
    }

    /// <summary>Appends <paramref name="row"/> PackBits-encoded to <paramref name="output"/>.</summary>
    public static void Encode(ReadOnlySpan<byte> row, Stream output)
    {
        var i = 0;
        while (i < row.Length)
        {
            var run = 1;
            while (i + run < row.Length && run < 128 && row[i + run] == row[i]) run++;
            if (run >= 3 || (run == 2 && i + run >= row.Length))
            {
                output.WriteByte((byte)(sbyte)(1 - run));
                output.WriteByte(row[i]);
                i += run;
                continue;
            }
            var start = i++;
            while (i < row.Length && i - start < 128 && !(i + 2 < row.Length && row[i] == row[i + 1] && row[i] == row[i + 2])) i++;
            output.WriteByte((byte)(i - start - 1));
            output.Write(row[start..i]);
        }
    }
}

/// <summary>TIFF LZW (MSB-first codes of 9–12 bits, early change).</summary>
internal static class Lzw
{
    private const int Clear = 256, EndOfInformation = 257, MaxCodes = 4096;

    /// <summary>Decodes into <paramref name="target"/>, stopping when it is full, at end of information, or at a code that
    /// can't be valid (damaged data: the rest stays blank).</summary>
    public static void Decode(ReadOnlySpan<byte> src, Span<byte> target)
    {
        var prefix = new short[MaxCodes];
        var suffix = new byte[MaxCodes];
        var first = new byte[MaxCodes];
        var length = new short[MaxCodes];
        for (var c = 0; c < 256; c++) { suffix[c] = first[c] = (byte)c; length[c] = 1; }
        Span<byte> scratch = stackalloc byte[MaxCodes];

        long bitPos = 0;
        var width = 9;
        var next = 258;
        var prev = -1;
        var o = 0;
        while (o < target.Length)
        {
            var code = Read(src, ref bitPos, width);
            if (code is < 0 or EndOfInformation) return;
            if (code == Clear)
            {
                width = 9;
                next = 258;
                prev = -1;
                continue;
            }
            if (prev < 0)
            {
                if (code > 255) return;
                target[o++] = (byte)code;
                prev = code;
                continue;
            }
            int emit;
            if (code < next) emit = code;
            else if (code == next) emit = -1; // the code being defined: prev's string plus its own first byte
            else return;

            if (next < MaxCodes)
            {
                prefix[next] = (short)prev;
                suffix[next] = emit >= 0 ? first[emit] : first[prev];
                first[next] = first[prev];
                length[next] = (short)(length[prev] + 1);
                next++;
            }
            var value = emit >= 0 ? emit : next - 1;
            int len = length[value];
            for (int k = len - 1, c = value; k >= 0; k--, c = prefix[c]) scratch[k] = suffix[c];
            var n = Math.Min(len, target.Length - o);
            scratch[..n].CopyTo(target[o..]);
            o += n;
            prev = value;
            if (next + 1 >= 1 << width && width < 12) width++;
        }
    }

    private static int Read(ReadOnlySpan<byte> src, ref long bitPos, int width)
    {
        if (bitPos + width > src.Length * 8L) return -1;
        var value = 0;
        for (var k = 0; k < width; k++, bitPos++)
            value = value << 1 | (src[(int)(bitPos >> 3)] >> (7 - (int)(bitPos & 7))) & 1;
        return value;
    }
}

/// <summary>
/// Writes a multi-page baseline TIFF (little-endian, 8-bit RGB, one PackBits strip per page, resolution in DPI) page by
/// page: each page's pixels, then its IFD, then the previous IFD is pointed at it. Needs a seekable stream; the file may
/// not pass 4 GB (TIFF offsets are 32-bit).
/// </summary>
internal sealed class TiffWriter
{
    private readonly Stream _out;
    private readonly long _start;
    private long _nextPointerAt;
    public int PageCount { get; private set; }

    public TiffWriter(Stream output)
    {
        if (!output.CanSeek || !output.CanWrite) throw new ArgumentException("The TIFF output must be writable and seekable.", nameof(output));
        _out = output;
        _start = output.Position;
        Span<byte> header = [(byte)'I', (byte)'I', 42, 0, 0, 0, 0, 0];
        _out.Write(header);
        _nextPointerAt = 4;
    }

    /// <summary>Appends a page from 32-bit BGRA rows (<paramref name="stride"/> bytes apart).</summary>
    public void AddPage(int width, int height, int dpi, ReadOnlySpan<byte> bgra, int stride, CancellationToken ct = default)
    {
        var stripAt = Offset();
        var rgb = new byte[width * 3];
        for (var y = 0; y < height; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            var row = bgra.Slice(y * stride, width * 4);
            for (int x = 0, s = 0, d = 0; x < width; x++, s += 4, d += 3)
            {
                rgb[d] = row[s + 2];
                rgb[d + 1] = row[s + 1];
                rgb[d + 2] = row[s];
            }
            PackBits.Encode(rgb, _out);
        }
        var stripBytes = Offset() - stripAt;
        if ((Offset() & 1) != 0) _out.WriteByte(0); // IFDs start on a word boundary

        const int entries = 13;
        var ifdAt = Offset();
        var extAt = ifdAt + 2 + entries * 12 + 4;
        using var ifd = new MemoryStream();
        void U16(int v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v); ifd.Write(b); }
        void U32(long v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, checked((uint)v)); ifd.Write(b); }
        void Entry(int tag, int type, long count, long value)
        {
            U16(tag);
            U16(type);
            U32(count);
            if (type == 3 && count == 1) { U16((int)value); U16(0); }
            else U32(value);
        }
        U16(entries);
        Entry(256, 4, 1, width);
        Entry(257, 4, 1, height);
        Entry(258, 3, 3, extAt);          // BitsPerSample 8,8,8
        Entry(259, 3, 1, 32773);          // PackBits
        Entry(262, 3, 1, 2);              // RGB
        Entry(273, 4, 1, stripAt);
        Entry(277, 3, 1, 3);
        Entry(278, 4, 1, height);
        Entry(279, 4, 1, stripBytes);
        Entry(282, 5, 1, extAt + 6);
        Entry(283, 5, 1, extAt + 14);
        Entry(284, 3, 1, 1);              // chunky
        Entry(296, 3, 1, 2);              // inch
        U32(0);                           // next IFD (patched by the next page)
        U16(8); U16(8); U16(8);
        U32(dpi); U32(1);
        U32(dpi); U32(1);
        _out.Write(ifd.GetBuffer().AsSpan(0, (int)ifd.Length));

        // Point the previous IFD (or the header) at this one.
        var end = _out.Position;
        _out.Position = _start + _nextPointerAt;
        Span<byte> pointer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(pointer, checked((uint)ifdAt));
        _out.Write(pointer);
        _out.Position = end;
        _nextPointerAt = ifdAt + 2 + entries * 12;
        PageCount++;
    }

    private long Offset()
    {
        var offset = _out.Position - _start;
        if (offset > uint.MaxValue) throw new IOException("The TIFF file would exceed 4 GB.");
        return offset;
    }
}
