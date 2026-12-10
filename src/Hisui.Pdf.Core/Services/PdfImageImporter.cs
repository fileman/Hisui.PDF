using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using SkiaSharp;

namespace Hisui.Pdf.Core.Services;

/// <summary>Where an image goes on its page (points, PDF space: origin bottom-left).</summary>
internal readonly record struct ImagePlacement(double PageWidth, double PageHeight, double X, double Y, double Width, double Height);

/// <summary>
/// <see cref="IPdfImageImporter"/>. Formats are told by content: JPEG is embedded as it is (DCTDecode) when it is an
/// 8-bit Huffman JPEG, TIFF is read by <see cref="TiffDecoder"/> (CCITT Group 4 passed through), everything else (PNG,
/// BMP, GIF, WebP, and JPEG variants that can't pass through) is decoded by SkiaSharp and stored Flate-compressed, with
/// an SMask when it has transparency. The EXIF/TIFF orientation turns the image through the page's content matrix, so no
/// pixel is touched. Decoding is limited to <see cref="MaxDecodedPixels"/> pixels per image.
/// </summary>
internal sealed class PdfImageImporter : IPdfImageImporter
{
    /// <summary>Most pixels decoded per image (a 40 MP RGBA buffer is 160 MB). Pass-through JPEG and CCITT images are
    /// not decoded and not limited.</summary>
    public const long MaxDecodedPixels = 40_000_000;

    /// <summary>Most image data one document may store (it is built and saved in memory, as one array): counted as
    /// stored (JPEG and CCITT data as they are, other images after compression), well under the array size limit.</summary>
    public const long MaxTotalBytes = 1L << 30;

    internal const double DefaultDpi = 96, MinDpi = 18, MaxDpi = 4800;
    internal const double MinSide = 3, MaxSide = 14400; // PDF's page side limits, in points
    internal const double A4Width = 595.276, A4Height = 841.89;

    public Task<ImageImportResult> CreatePdfAsync(IReadOnlyList<ImageInput> images, ImageImportOptions options,
        IProgress<ImageImportProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(options);
        return Task.Run(() => Create(images, options, progress, ct), ct);
    }

    /// <summary>The conversion, on the calling thread; <paramref name="maxTotalBytes"/> caps the image data stored,
    /// <paramref name="budget"/> (by default <see cref="ImageImportLimits"/>) the pages made and the pixels decoded.</summary>
    internal static ImageImportResult Create(IReadOnlyList<ImageInput> images, ImageImportOptions options,
        IProgress<ImageImportProgress>? progress, CancellationToken ct, long maxTotalBytes = MaxTotalBytes, ImageJobBudget? budget = null)
    {
        budget ??= new ImageJobBudget();
        using var doc = new PdfDocument();
        long total = 0;
        for (var i = 0; i < images.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var input = images[i];
            var bytes = input.Read();
            foreach (var image in Decode(bytes, input.Name, ct, budget))
            {
                ct.ThrowIfCancellationRequested();
                // Data taken as it is is counted before it is added; compressed pixels as stored, right after.
                if (total + (image.JpegBytes?.LongLength ?? image.Ccitt?.Sum(s => (long)s.Data.Length) ?? 0) > maxTotalBytes)
                    throw TotalTooLarge(input.Name, maxTotalBytes);
                total += AddPage(doc, image, options);
                if (total > maxTotalBytes) throw TotalTooLarge(input.Name, maxTotalBytes);
                progress?.Report(new ImageImportProgress(i + 1, images.Count, doc.PageCount));
            }
        }
        var pageCount = doc.PageCount;
        if (pageCount == 0) throw new ImageImportException(ImageImportError.Unsupported, images.FirstOrDefault()?.Name ?? "", "no image");

        using var output = new MemoryStream();
        doc.SaveStamped(output);
        return new ImageImportResult(output.ToArray(), pageCount);
    }

    private static ImageImportException TotalTooLarge(string name, long limit) =>
        new(ImageImportError.TotalTooLarge, name, $"the images take more than {limit / (1024 * 1024)} MB together");

    // ── Decoding ─────────────────────────────────────────────────────────────

    /// <summary>The images in <paramref name="bytes"/> (several for a multi-page TIFF), each charged to
    /// <paramref name="budget"/> (a page; its pixels when they are decoded) before it is decoded.</summary>
    internal static IEnumerable<SourceImage> Decode(byte[] bytes, string name, CancellationToken ct = default, ImageJobBudget? budget = null)
    {
        if (JpegHeader.IsJpeg(bytes) && JpegHeader.Read(bytes) is { PassThrough: true } jpeg)
        {
            budget?.Page(name);
            return [new SourceImage
            {
                Width = jpeg.Width, Height = jpeg.Height, Orientation = jpeg.Orientation, DpiX = jpeg.DpiX, DpiY = jpeg.DpiY,
                Jpeg = jpeg, JpegBytes = bytes,
            }];
        }
        if (TiffReader.IsTiff(bytes)) return TiffDecoder.Frames(bytes, name, MaxDecodedPixels, ct, budget);
        return [DecodeWithSkia(bytes, name, budget)];
    }

    /// <summary>The first frame of <paramref name="bytes"/> decoded to pixels (a JPEG too: nothing of the file but its
    /// pixels, its EXIF orientation and its resolution is kept).</summary>
    internal static SourceImage DecodeWithSkia(byte[] bytes, string name, ImageJobBudget? budget)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data)
            ?? throw new ImageImportException(ImageImportError.Unsupported, name, "not an image format that can be read");
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if (width <= 0 || height <= 0) throw new ImageImportException(ImageImportError.Corrupt, name, "no image size");
        if ((long)width * height > MaxDecodedPixels)
            throw new ImageImportException(ImageImportError.TooManyPixels, name, $"{width}x{height} pixels");
        budget?.Page(name);
        budget?.Decode(name, (long)width * height);

        var pixels = new byte[(long)width * height * 4];
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        SKCodecResult result;
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { result = codec.GetPixels(info, handle.AddrOfPinnedObject()); } // frame 0: the first frame of a GIF/WebP
        finally { handle.Free(); }
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            throw new ImageImportException(result == SKCodecResult.Unimplemented ? ImageImportError.Unsupported : ImageImportError.Corrupt,
                name, $"{codec.EncodedFormat} decoding failed ({result})");

        var (dpiX, dpiY) = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png => PngDpi(bytes),
            SKEncodedImageFormat.Bmp => BmpDpi(bytes),
            SKEncodedImageFormat.Jpeg => JpegHeader.Read(bytes) is { } h ? (h.DpiX, h.DpiY) : (null, null),
            _ => (null, null),
        };
        return new SourceImage
        {
            Width = width, Height = height, Orientation = Math.Clamp((int)codec.EncodedOrigin, 1, 8), DpiX = dpiX, DpiY = dpiY,
            Raster = FromRgba(pixels, width, height),
        };
    }

    /// <summary>RGBA to gray or RGB (gray when every pixel is), with an alpha plane only when some pixel is not opaque.</summary>
    private static RasterImage FromRgba(byte[] rgba, int width, int height)
    {
        var gray = true;
        var opaque = true;
        for (var i = 0; i < rgba.Length && (gray || opaque); i += 4)
        {
            gray &= rgba[i] == rgba[i + 1] && rgba[i] == rgba[i + 2];
            opaque &= rgba[i + 3] == 255;
        }
        var components = gray ? 1 : 3;
        var data = new byte[(long)width * height * components];
        var alpha = opaque ? null : new byte[(long)width * height];
        for (long p = 0, o = 0; p < (long)width * height; p++)
        {
            var i = p * 4;
            data[o++] = rgba[i];
            if (!gray)
            {
                data[o++] = rgba[i + 1];
                data[o++] = rgba[i + 2];
            }
            if (alpha is not null) alpha[p] = rgba[i + 3];
        }
        return new RasterImage { Width = width, Height = height, Components = components, BitsPerComponent = 8, Data = data, Alpha = alpha };
    }

    /// <summary>The pHYs chunk (pixels per metre) of a PNG, before its image data.</summary>
    internal static (double?, double?) PngDpi(byte[] png)
    {
        var pos = 8;
        while (pos + 12 <= png.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos));
            var type = png.AsSpan(pos + 4, 4);
            if (type.SequenceEqual("IDAT"u8) || length > (uint)(png.Length - pos - 12)) break;
            if (type.SequenceEqual("pHYs"u8) && length >= 9)
            {
                var x = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8));
                var y = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 12));
                if (png[pos + 16] == 1 && x > 0 && y > 0) return (x * 0.0254, y * 0.0254);
                break;
            }
            pos += 12 + (int)length;
        }
        return (null, null);
    }

    /// <summary>The resolution in a BMP's info header (pixels per metre).</summary>
    internal static (double?, double?) BmpDpi(byte[] bmp)
    {
        if (bmp.Length < 46 || BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(14)) < 40) return (null, null);
        var x = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(38));
        var y = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(42));
        return x > 0 && y > 0 ? (x * 0.0254, y * 0.0254) : (null, null);
    }

    // ── Page layout ──────────────────────────────────────────────────────────

    private static bool Usable(double? dpi) => dpi is { } d && d >= MinDpi && d <= MaxDpi;

    /// <summary>
    /// The page for an image of <paramref name="pixelWidth"/> × <paramref name="pixelHeight"/> pixels as displayed
    /// (orientation applied). <see cref="ImagePageSize.ImageSize"/>: the image at its resolution (<see cref="DefaultDpi"/>
    /// when none is given or it is outside <see cref="MinDpi"/>..<see cref="MaxDpi"/>), scaled as a whole when a side falls
    /// outside PDF's 3..14400 pt (each side clamped for an extreme aspect ratio). <see cref="ImagePageSize.FitA4"/>: A4
    /// turned to the image's orientation, the image centred inside the margins and shrunk to fit, never enlarged.
    /// </summary>
    internal static ImagePlacement Place(int pixelWidth, int pixelHeight, double? dpiX, double? dpiY, ImageImportOptions options)
    {
        var dx = Usable(dpiX) ? dpiX!.Value : Usable(dpiY) ? dpiY!.Value : DefaultDpi;
        var dy = Usable(dpiY) ? dpiY!.Value : dx;
        var w = pixelWidth * 72.0 / dx;
        var h = pixelHeight * 72.0 / dy;

        if (options.PageSize == ImagePageSize.FitA4)
        {
            var (pw, ph) = w > h ? (A4Height, A4Width) : (A4Width, A4Height);
            var margin = Math.Clamp(options.MarginPoints, 0, Math.Min(pw, ph) / 2 - 36);
            var scale = Math.Min(1, Math.Min((pw - 2 * margin) / w, (ph - 2 * margin) / h));
            var (iw, ih) = (w * scale, h * scale);
            return new ImagePlacement(pw, ph, (pw - iw) / 2, (ph - ih) / 2, iw, ih);
        }

        var s = 1.0;
        if (Math.Max(w, h) > MaxSide) s = MaxSide / Math.Max(w, h);
        if (Math.Min(w, h) * s < MinSide) s = MinSide / Math.Min(w, h);
        var pageW = Math.Clamp(w * s, MinSide, MaxSide);
        var pageH = Math.Clamp(h * s, MinSide, MaxSide);
        return new ImagePlacement(pageW, pageH, 0, 0, pageW, pageH);
    }

    /// <summary>The content matrix that draws the unit-square image upright for EXIF <paramref name="orientation"/> into
    /// the box (x, y, w, h); see the EXIF Orientation tag (1 = as stored, 6 = turned 90° clockwise, …).</summary>
    internal static double[] OrientationMatrix(int orientation, double x, double y, double w, double h)
    {
        // (a b c d e f) mapping the unit square onto the displayed unit square.
        var (a, b, c, d, e, f) = orientation switch
        {
            2 => (-1d, 0d, 0d, 1d, 1d, 0d),  // mirrored horizontally
            3 => (-1d, 0d, 0d, -1d, 1d, 1d), // turned 180°
            4 => (1d, 0d, 0d, -1d, 0d, 1d),  // mirrored vertically
            5 => (0d, -1d, -1d, 0d, 1d, 1d), // transposed
            6 => (0d, -1d, 1d, 0d, 0d, 1d),  // turned 90° clockwise
            7 => (0d, 1d, 1d, 0d, 0d, 0d),   // transversed
            8 => (0d, 1d, -1d, 0d, 1d, 0d),  // turned 90° counter-clockwise
            _ => (1d, 0d, 0d, 1d, 0d, 0d),
        };
        return [w * a, h * b, w * c, h * d, w * e + x, h * f + y];
    }

    // ── Writing ──────────────────────────────────────────────────────────────

    /// <summary>Adds <paramref name="image"/> as a page; returns the bytes of image data stored for it.</summary>
    private static long AddPage(PdfDocument doc, SourceImage image, ImageImportOptions options)
    {
        long stored = 0;
        var turned = image.Orientation >= 5;
        var (w, h) = turned ? (image.Height, image.Width) : (image.Width, image.Height);
        var (dx, dy) = turned ? (image.DpiY, image.DpiX) : (image.DpiX, image.DpiY);
        var place = Place(w, h, dx, dy, options);

        var page = doc.AddPage();
        page.Elements["/MediaBox"] = new PdfArray(doc, new PdfReal(0), new PdfReal(0),
            new PdfReal(Math.Round(place.PageWidth, 3)), new PdfReal(Math.Round(place.PageHeight, 3)));

        var xobjects = new PdfDictionary(doc);
        var content = new StringBuilder("q ");
        content.Append(Matrix(OrientationMatrix(image.Orientation, place.X, place.Y, place.Width, place.Height))).Append(" cm\n");
        if (image.Ccitt is { } strips)
        {
            // One image per strip (each is a G4 stream of its own), stacked top to bottom inside the unit square.
            for (var i = 0; i < strips.Count; i++)
            {
                var strip = strips[i];
                var parms = new PdfDictionary(doc);
                parms.Elements.SetInteger("/K", -1);
                parms.Elements.SetInteger("/Columns", image.Width);
                parms.Elements.SetInteger("/Rows", strip.Rows);
                if (image.CcittBlackIs1) parms.Elements.SetBoolean("/BlackIs1", true);
                var xo = ImageObject(doc, image.Width, strip.Rows, "/DeviceGray", 1, strip.Data, "/CCITTFaxDecode", parms);
                stored += strip.Data.Length;
                xobjects.Elements[$"/Im{i}"] = xo.Reference;
                var hs = (double)strip.Rows / image.Height;
                var ys = 1 - (double)(strip.FirstRow + strip.Rows) / image.Height;
                content.Append("q 1 0 0 ").Append(Num(hs)).Append(" 0 ").Append(Num(ys)).Append($" cm /Im{i} Do Q\n");
            }
        }
        else
        {
            var xo = ImageXObject(doc, image, out var bytes);
            stored += bytes;
            xobjects.Elements["/Im0"] = xo.Reference;
            content.Append("/Im0 Do\n");
        }
        content.Append("Q\n");

        var resources = new PdfDictionary(doc);
        resources.Elements["/XObject"] = xobjects;
        page.Elements["/Resources"] = resources;
        var stream = new PdfDictionary(doc);
        stream.CreateStream(Encoding.ASCII.GetBytes(content.ToString()));
        doc.Internals.AddObject(stream);
        page.Elements["/Contents"] = stream.Reference;
        return stored;
    }

    /// <summary>
    /// <paramref name="image"/> (a pass-through JPEG or decoded pixels, not CCITT strips) added to <paramref name="doc"/> as
    /// an image XObject: JPEG as it is (DCTDecode), pixels Flate-compressed with an SMask when some pixel is not opaque.
    /// <paramref name="stored"/> is the image data stored.
    /// </summary>
    internal static PdfDictionary ImageXObject(PdfDocument doc, SourceImage image, out long stored)
    {
        PdfDictionary xo;
        if (image.Jpeg is { } jpeg)
        {
            var space = jpeg.Components switch { 1 => "/DeviceGray", 4 => "/DeviceCMYK", _ => "/DeviceRGB" };
            PdfDictionary? parms = null;
            // Adobe APP14: 3 components with transform 0 are RGB (no YCbCr); 4 with transform 2 are YCCK.
            if (jpeg.Components == 3 && jpeg.AdobeTransform == 0 || jpeg.Components == 4 && jpeg.AdobeTransform == 2)
            {
                parms = new PdfDictionary(doc);
                parms.Elements.SetInteger("/ColorTransform", jpeg.Components == 3 ? 0 : 1);
            }
            xo = ImageObject(doc, jpeg.Width, jpeg.Height, space, 8, image.JpegBytes!, "/DCTDecode", parms);
            stored = image.JpegBytes!.Length;
            // Photoshop (Adobe marker) writes CMYK inverted.
            if (jpeg.Components == 4 && jpeg.AdobeTransform >= 0)
                xo.Elements["/Decode"] = new PdfArray(doc, Enumerable.Range(0, 8).Select(k => (PdfItem)new PdfInteger(1 - k % 2)).ToArray());
            return xo;
        }

        var raster = image.Raster ?? throw new ArgumentException("The image has neither JPEG data nor pixels.", nameof(image));
        var rasterSpace = raster.Components switch { 1 => "/DeviceGray", 4 => "/DeviceCMYK", _ => "/DeviceRGB" };
        var packed = Deflate(raster.Data);
        stored = packed.Length;
        xo = ImageObject(doc, raster.Width, raster.Height, rasterSpace, raster.BitsPerComponent, packed, "/FlateDecode", null);
        if (raster.Alpha is { } alpha)
        {
            var packedAlpha = Deflate(alpha);
            stored += packedAlpha.Length;
            var mask = ImageObject(doc, raster.Width, raster.Height, "/DeviceGray", 8, packedAlpha, "/FlateDecode", null);
            xo.Elements["/SMask"] = mask.Reference;
        }
        return xo;
    }

    private static PdfDictionary ImageObject(PdfDocument doc, int width, int height, string colorSpace, int bits, byte[] data,
        string filter, PdfDictionary? decodeParms)
    {
        var xo = new PdfDictionary(doc);
        xo.Elements.SetName("/Type", "/XObject");
        xo.Elements.SetName("/Subtype", "/Image");
        xo.Elements.SetInteger("/Width", width);
        xo.Elements.SetInteger("/Height", height);
        xo.Elements.SetName("/ColorSpace", colorSpace);
        xo.Elements.SetInteger("/BitsPerComponent", bits);
        xo.Elements.SetName("/Filter", filter);
        if (decodeParms is not null) xo.Elements["/DecodeParms"] = decodeParms;
        xo.CreateStream(data);
        doc.Internals.AddObject(xo);
        return xo;
    }

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream(data.Length / 4 + 64);
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return output.ToArray();
    }

    private static string Num(double v) => Math.Round(v, 5).ToString("0.#####", CultureInfo.InvariantCulture);

    private static string Matrix(double[] m) => string.Join(' ', m.Select(Num));
}

/// <summary>What is left of one conversion's limits (<see cref="ImageImportLimits"/>): pages made and pixels decoded, charged
/// before each image is decoded, so a file of thousands of frames (all on the same small, highly compressed strip) stops
/// at the limit instead of decoding for hours.</summary>
internal sealed class ImageJobBudget(int maxPages = ImageImportLimits.MaxPages, long maxPixels = ImageImportLimits.MaxDecodedPixels)
{
    private int _pages;
    private long _pixels;

    /// <summary>One more page.</summary>
    public void Page(string name)
    {
        if (++_pages > maxPages)
            throw new ImageImportException(ImageImportError.TooManyPages, name, $"the images make more than {maxPages} pages together");
    }

    /// <summary><paramref name="pixels"/> more pixels to decode.</summary>
    public void Decode(string name, long pixels)
    {
        _pixels += pixels;
        if (_pixels > maxPixels)
            throw new ImageImportException(ImageImportError.JobTooManyPixels, name, $"the images have more than {maxPixels} pixels together");
    }
}
