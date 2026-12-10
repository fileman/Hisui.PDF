using System.Buffers.Binary;
using System.Text;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// What a JPEG file's markers say, read without decoding: frame size and type, component count, the Adobe APP14
/// colour transform, the resolution (JFIF density, else EXIF) and the EXIF orientation. <see cref="PassThrough"/> tells
/// whether the file can go into a PDF as it is (DCTDecode): 8-bit baseline, extended or progressive Huffman with 1, 3 or 4
/// components.
/// </summary>
internal sealed record JpegHeader(int Width, int Height, int Components, int Precision, int FrameType, int AdobeTransform,
    double? DpiX, double? DpiY, int Orientation)
{
    public bool PassThrough => FrameType is 0xC0 or 0xC1 or 0xC2 && Precision == 8 && Components is 1 or 3 or 4 && Width > 0 && Height > 0;

    /// <summary>True when the bytes start with a JPEG SOI marker.</summary>
    public static bool IsJpeg(ReadOnlySpan<byte> data) => data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

    /// <summary>The header of a JPEG file; null when no frame header is found before the image data.</summary>
    public static JpegHeader? Read(byte[] data)
    {
        if (!IsJpeg(data)) return null;
        int width = 0, height = 0, components = 0, precision = 0, frame = 0, adobe = -1, orientation = 1;
        double? jfifX = null, jfifY = null, exifX = null, exifY = null;
        var pos = 2;
        while (pos + 4 <= data.Length)
        {
            if (data[pos] != 0xFF) { pos++; continue; } // tolerate garbage between segments
            var marker = data[pos + 1];
            if (marker == 0xFF) { pos++; continue; } // fill byte
            pos += 2;
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) continue; // no length
            if (marker is 0xD9 or 0xDA) break; // end of image / start of scan: the headers are over
            if (pos + 2 > data.Length) break;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos));
            if (length < 2 || pos + length > data.Length) break;
            var segment = data.AsSpan(pos + 2, length - 2);
            switch (marker)
            {
                case 0xE0 when segment.Length >= 12 && segment[..5].SequenceEqual("JFIF\0"u8):
                    var units = segment[7];
                    var dx = BinaryPrimitives.ReadUInt16BigEndian(segment[8..]);
                    var dy = BinaryPrimitives.ReadUInt16BigEndian(segment[10..]);
                    if (units is 1 or 2 && dx > 0 && dy > 0)
                    {
                        var scale = units == 2 ? 2.54 : 1;
                        (jfifX, jfifY) = (dx * scale, dy * scale);
                    }
                    break;
                case 0xE1 when segment.Length > 14 && segment[..6].SequenceEqual("Exif\0\0"u8):
                    ReadExif(segment[6..].ToArray(), ref orientation, ref exifX, ref exifY);
                    break;
                case 0xEE when segment.Length >= 12 && segment[..5].SequenceEqual("Adobe"u8):
                    adobe = segment[11];
                    break;
                case >= 0xC0 and <= 0xCF when marker is not (0xC4 or 0xC8 or 0xCC) && segment.Length >= 6 && frame == 0:
                    frame = marker;
                    precision = segment[0];
                    height = BinaryPrimitives.ReadUInt16BigEndian(segment[1..]);
                    width = BinaryPrimitives.ReadUInt16BigEndian(segment[3..]);
                    components = segment[5];
                    break;
            }
            pos += length;
        }
        if (frame == 0) return null;
        return new JpegHeader(width, height, components, precision, frame, adobe, jfifX ?? exifX, jfifY ?? exifY, orientation);
    }

    /// <summary>Orientation and resolution from the EXIF block's first IFD; a damaged block is ignored.</summary>
    private static void ReadExif(byte[] tiff, ref int orientation, ref double? dpiX, ref double? dpiY)
    {
        try
        {
            var reader = new TiffReader(tiff);
            var ifd = reader.Directories().FirstOrDefault();
            if (ifd is null) return;
            if (reader.Int(ifd, 0x0112) is { } o && o is >= 1 and <= 8) orientation = (int)o;
            var unit = reader.Int(ifd, 0x0128) ?? 2;
            var scale = unit switch { 2 => 1.0, 3 => 2.54, _ => 0 };
            if (scale > 0 && reader.Rational(ifd, 0x011A) is { } x && reader.Rational(ifd, 0x011B) is { } y && x > 0 && y > 0)
                (dpiX, dpiY) = (x * scale, y * scale);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or DecoderFallbackException) { }
    }
}
