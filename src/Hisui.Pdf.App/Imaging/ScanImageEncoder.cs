using System.Buffers.Binary;
using System.IO;
using Hisui.Pdf.App.Services;
using SkiaSharp;

namespace Hisui.Pdf.App.Imaging;

/// <summary>
/// Turns the uncompressed bitmap a scanner driver delivers into the image kept for the page. A colour A4 sheet at
/// 300 DPI is some 25 MB as a bitmap: colour and grey pages are stored as JPEG (which the PDF embeds as it is), 1-bit
/// pages stay bitmaps (small, and lossless for text). Either way the image carries the scan resolution, so the page made
/// from it has the size of the sheet.
/// </summary>
public static class ScanImageEncoder
{
    public const int JpegQuality = 90;

    /// <summary>The page image for <paramref name="bmp"/> (a BMP file) scanned at <paramref name="dpi"/>. A bitmap that
    /// can't be decoded is kept as it is: the conversion to PDF then says what is wrong with it.</summary>
    public static ScannedPage FromBitmap(byte[] bmp, ScanColorMode mode, int dpi)
    {
        if (BitsPerPixel(bmp) == 1) return new ScannedPage(WithBmpResolution(bmp, dpi));
        try
        {
            using var decoded = SKBitmap.Decode(bmp);
            if (decoded is null) return new ScannedPage(WithBmpResolution(bmp, dpi));
            var source = decoded;
            SKBitmap? grey = null;
            if (mode != ScanColorMode.Color)
            {
                // A driver that ignored the black-and-white request gave grey or colour: grey is the closest kept.
                grey = new SKBitmap(new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Gray8, SKAlphaType.Opaque));
                if (decoded.CopyTo(grey, SKColorType.Gray8)) source = grey;
            }
            try
            {
                using var data = source.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
                return data is null
                    ? new ScannedPage(WithBmpResolution(bmp, dpi))
                    : new ScannedPage(WithJpegResolution(data.ToArray(), dpi));
            }
            finally
            {
                grey?.Dispose();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ScannedPage(WithBmpResolution(bmp, dpi));
        }
    }

    /// <summary>Bits per pixel of a BMP file (BITMAPINFOHEADER and later), or 0 when it is not one.</summary>
    internal static int BitsPerPixel(ReadOnlySpan<byte> bmp) =>
        bmp.Length >= 46 && bmp[0] == (byte)'B' && bmp[1] == (byte)'M' && BinaryPrimitives.ReadUInt32LittleEndian(bmp[14..]) >= 40
            ? BinaryPrimitives.ReadUInt16LittleEndian(bmp[28..])
            : 0;

    /// <summary><paramref name="bmp"/> with <paramref name="dpi"/> in its header when the driver wrote no resolution
    /// (the driver's own value, when there is one, is what was really scanned).</summary>
    internal static byte[] WithBmpResolution(byte[] bmp, int dpi)
    {
        if (BitsPerPixel(bmp) == 0 || dpi <= 0) return bmp;
        if (BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(38)) > 0 && BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(42)) > 0) return bmp;
        var stamped = (byte[])bmp.Clone();
        var perMetre = (int)Math.Round(dpi / 0.0254);
        BinaryPrimitives.WriteInt32LittleEndian(stamped.AsSpan(38), perMetre);
        BinaryPrimitives.WriteInt32LittleEndian(stamped.AsSpan(42), perMetre);
        return stamped;
    }

    /// <summary><paramref name="jpeg"/> with <paramref name="dpi"/> as its JFIF density: written into the JFIF header
    /// the encoder made, or in a JFIF header added right after the start marker when it made none.</summary>
    internal static byte[] WithJpegResolution(byte[] jpeg, int dpi)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8 || dpi is <= 0 or > ushort.MaxValue) return jpeg;
        // APP0 "JFIF\0": marker (2), length (2), identifier (5), version (2), units (1), X density (2), Y density (2), thumbnail (2).
        if (jpeg.Length >= 20 && jpeg[2] == 0xFF && jpeg[3] == 0xE0 && jpeg.AsSpan(6, 5).SequenceEqual("JFIF\0"u8))
        {
            jpeg[13] = 1; // dots per inch
            BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(14), (ushort)dpi);
            BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(16), (ushort)dpi);
            return jpeg;
        }
        using var stream = new MemoryStream(jpeg.Length + 18);
        stream.Write([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 1,
            (byte)(dpi >> 8), (byte)dpi, (byte)(dpi >> 8), (byte)dpi, 0, 0]);
        stream.Write(jpeg, 2, jpeg.Length - 2);
        return stream.ToArray();
    }
}
