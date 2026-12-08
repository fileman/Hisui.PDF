using System.Buffers.Binary;
using SkiaSharp;

namespace Hisui.Pdf.Core.Tests.Fixtures;

/// <summary>
/// Image files for the create/export tests. The TIFFs were written by Windows GDI+ (System.Drawing, a TIFF encoder
/// independent of the code under test): <see cref="LzwRgb24x16"/> 24x16 RGB, pixel (x, y) = (10x, 15y, 7x + 3y) mod 256,
/// LZW, 150 DPI; <see cref="G4Halves40x30"/> / <see cref="G3Halves40x30"/> 40x30 bilevel, left 20 columns black, CCITT
/// Group 4 / Group 3, 200 DPI; <see cref="MultiPageLzw"/> page 1 30x20 red, page 2 20x30 blue (LZW, the second with the
/// horizontal predictor).
/// </summary>
internal static class ImageFixtures
{
    /// <summary>16x8 CMYK JPEG written by Pillow (libjpeg) with the Adobe APP14 marker (transform 0) and inverted CMYK
    /// samples, as Photoshop writes them: left half cyan (C=100%), right half yellow (Y=100%).</summary>
    internal const string AdobeCmyk16x8 =
        "/9j/7gAOQWRvYmUAZAAAAAAA/9sAQwACAQEBAQECAQEBAgICAgIEAwICAgIFBAQDBAYFBgYGBQYGBgcJCAYHCQcGBggLCAkKCgoKCgYICwwLCgwJ"
        + "CgoK/8AAFAgACAAQBEMRAE0RAFkRAEsRAP/EAB8AAAEFAQEBAQEBAAAAAAAAAAABAgMEBQYHCAkKC//EALUQAAIBAwMCBAMFBQQEAAABfQECAwAE"
        + "EQUSITFBBhNRYQcicRQygZGhCCNCscEVUtHwJDNicoIJChYXGBkaJSYnKCkqNDU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6"
        + "g4SFhoeIiYqSk5SVlpeYmZqio6Slpqeoqaqys7S1tre4ubrCw8TFxsfIycrS09TV1tfY2drh4uPk5ebn6Onq8fLz9PX29/j5+v/aAA4EQwBNAFkA"
        + "SwAAPwD+f+v38r9/K/fyv7/KK/gDor//2Q==";

    /// <summary>32x16 progressive (SOF2) JPEG written by Pillow: left half red, right half blue.</summary>
    internal const string Progressive32x16 =
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAIBAQEBAQIBAQECAgICAgQDAgICAgUEBAMEBgUGBgYFBgYGBwkIBgcJBwYGCAsICQoKCgoKBggLDAsK"
        + "DAkKCgr/2wBDAQICAgICAgUDAwUKBwYHCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgr/wgARCAAQACAD"
        + "ASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAf/xAAWAQEBAQAAAAAAAAAAAAAAAAAJBwj/2gAMAwEAAhADEAAAAYuJTv6QhVDX/8QAFBAB"
        + "AAAAAAAAAAAAAAAAAAAAMP/aAAgBAQABBQIP/8QAFBEBAAAAAAAAAAAAAAAAAAAAEP/aAAgBAwEBPwE//8QAFBEBAAAAAAAAAAAAAAAAAAAAEP/a"
        + "AAgBAgEBPwE//8QAFBABAAAAAAAAAAAAAAAAAAAAMP/aAAgBAQAGPwIP/8QAFBABAAAAAAAAAAAAAAAAAAAAMP/aAAgBAQABPyEP/9oADAMBAAIA"
        + "AwAAABAAD//EABQRAQAAAAAAAAAAAAAAAAAAABD/2gAIAQMBAT8QP//EABQRAQAAAAAAAAAAAAAAAAAAABD/2gAIAQIBAT8QP//EABQQAQAAAAAA"
        + "AAAAAAAAAAAAADD/2gAIAQEAAT8QD//Z";

    internal const string LzwRgb24x16 =
        "SUkqAJYFAACAACBAoAAcKAAHB4ABUUAAODIACMeAAVEYADEoAAcFoAD8yAAjG4AE08AAqIIAFtGAAxJYAGlQAA4KoAHdaAA/L4AIVkABGNIAJN"
        + "uABNOYAKEAA8BgoHgoKA8Ih4HhgUA8PjIHiYeA8WkYHjQoA8dloHkIyA8km4HlA8A8roIHl5GA8ypYHmxQA85qoHnpaA9Ar4HohkA9HtIHpZuA"
        + "9OuYHqQAB4DAoPA0KB7Lh4NigPCIZB4UjwPDAjB4blAPD4tB4imQPEw3B4pngPFpBB4wowPGhLB43qAPHZVB4+rQPIRfB5FsgPJJpB5MtwPKBz"
        + "B5TgAWgkFC0IBQWhcPC0PCgWiUZC0WDwWjMjC0dFAWkEtC0kGQWk83C0rHgWl1BBaMhGBaNZLBaORQBaPJVBaQBaBaQ5fBaRxkBaSppBaThuBa"
        + "UZzBamgeAYBQeAmCgeA0DweBCFAeBQGQeBeHgeBsIweB6KAeCILQeCWMgeCkNweCyPAeDAQQeDORgeDcSweDqUAeD4VQeEGWgeEUXweEiZAeEw"
        + "aQeE+bgeFMcweFaAAlqaJYLAoJYOg8JYSBQJYVhkJcXCWHIjCWIAoCWI4tCWJwyCWKo3CWLg8CWMZBCWNRGCWOJLCWPBQCWP5VCWQxaCWRpfCW"
        + "ShkCWTZpCWURuCWVJzCWWAAC0CQFC0DIKC0EDahOFAtBcGQtBqHkdCMLQhigLQlC0LQojILQsDcLQvjwLQzEELQ2kYLQ6EsLQ9lA2xVC0RJaC0"
        + "SBfC0S5kC0TxpC0UpuC0VhzC0WaXgqBQ0g4Cg0hGDw0hUFA0hiGQ0hwHg0h+Iw0iMKA0iaLQ0ioMg0i2Nw0jEPA0jSQQ0jgRg0juSw0j8UA0kK"
        + "VQ0kYWg0kmXw0k0ZA0lCaQ0lQbg0lecw0lsAA8AwBQ8A+Cg8BMDz+BQPAaBkPAdh4PAhCMPAkrZYY8CuMg8C8Nw8DKPA8DYQQ8DmRg8D0Sw8EC"
        + "UA8EQVQ8EeWg8EsXw8E6ZA8FIaQ8FWbg8Fkcw8FyABDg2BRDhEChDhSDxDhgFBDhuGRDh8HhDiKIxDiYKBDimLRDi0MhDjCNxDjQPBDjeQRDjs"
        + "RhDj6SxDkIUBDkWVRDkkWhDkyXxDlAZBDlOaRDlcbhDlqcxDl4ADegUSwSgoSwWA8SwZhQSwdBkSwgh4SwkCMSwnigSwrC0SwujISwySWNe2jk"
        + "QRLDyRhLEAS3VlASxHFUSxKloSxOF8SxRmQSwqhpCWFiNwSwuBzCWF+AAUoIQFClBQBQUoLwPClBsCgUoPQZClCIDwUoSwjClCkFAUoWV1BgDI"
        + "KUM4bhStXFKHUQQpQ+CMFKIMSwpRFCgFKJEVQpRMC0FKJ8XwpRTDIFKK0aQpRaDcFKLscwpRhAAFoCQBQtAVgUFoZ8WgOQUC0CADIWgRweC0Cc"
        + "EYWgVQoC0C4FoWgYwyC0DUG4WgcQ8NsEELQP7JhDCWFoI0UAtBKCqFoJsWgtBRC+FoKkZAtBYDSFoLcbgtBfDmFoMUAAwwTgKGGC4CgwwageGG"
        + "iwYYQwZDDCUDwYYUQjDDCwFAYYXwtDDDMGQYYbQ3DDDoHgYYexBDDEEIwYYiRLDDEgKAYYlxVDDE8LQYYpRfDDFYMgYYsxpDDF0NwYYwRzDDJ6"
        + "NIFQChpAxAoNIHAHhpA/BQNIIwMhpBNB4NIKgRhpBbCgNIMQWmYBkGkHANw0g7h4GkH4QQ0hCk/faNISYoBpCagAKEWg0hUC+GkK8ZA0hbDSGk"
        + "L0bg0hiDmGkMsAA4QWgKHCDQCg4QdgeHCEIFA4QkgyHCjccIVwjDhC8FAcIZQtDhDYGQcIcw3DhD0HgcIgRBDhEQIwcIjxLDhEsKAcInRVDhFI"
        + "LQcIqxfDhFkMgcIuRpDhGANwcIxxzDhGcQEAAPAP4ABAABAAAAAAAAAAABBAABAAAAGAAAAAEBBAABAAAAEAAAAAIBAwADAAAAUAYAAAMBAwAB"
        + "AAAABQAAAAYBAwABAAAAAgAAABEBBAABAAAACAAAABUBAwABAAAAAwAAABYBBAABAAAAEAAAABcBBAABAAAAjQUAABoBBQABAAAAVgYAABsBBQ"
        + "ABAAAAXgYAABwBAwABAAAAAQAAACgBAwABAAAAAgAAAD0BAwABAAAAAQAAAAAAAAAIAAgACADwSQIA6AMAAPBJAgDoAwAA";

    internal const string G4Halves40x30 =
        "SUkqABoAAAAmoaP//////////////ABABAANAP4ABAABAAAAAAAAAAABBAABAAAAKAAAAAEBBAABAAAAHgAAAAIBAwABAAAAAQAAAAMBAwABAA"
        + "AABAAAAAYBAwABAAAAAAAAABEBBAABAAAACAAAABUBAwABAAAAAQAAABYBBAABAAAAHgAAABcBBAABAAAAEQAAABoBBQABAAAAvAAAABsBBQAB"
        + "AAAAxAAAACgBAwABAAAAAgAAAAAAAABADQMA6AMAAEANAwDoAwAA";

    internal const string G3Halves40x30 =
        "SUkqAJwAAAAAE1DQIABNQ0CAATUNAgAE1DQIABNQ0CAATUNAgAE1DQIABNQ0CAATUNAgAE1DQIABNQ0CAATUNAgAE1DQIABNQ0CAATUNAgAE1D"
        + "QIABNQ0CAATUNAgAE1DQIABNQ0CAATUNAgAE1DQIABNQ0CAATUNAgAE1DQIABNQ0CAATUNAgAE1DQIABNQ0CAATUNAgAEAEAEADQD+AAQAAQAA"
        + "AAAAAAAAAQQAAQAAACgAAAABAQQAAQAAAB4AAAACAQMAAQAAAAEAAAADAQMAAQAAAAMAAAAGAQMAAQAAAAAAAAARAQQAAQAAAAgAAAAVAQMAAQ"
        + "AAAAEAAAAWAQQAAQAAAB4AAAAXAQQAAQAAAJMAAAAaAQUAAQAAAD4BAAAbAQUAAQAAAEYBAAAoAQMAAQAAAAIAAAAAAAAAQA0DAOgDAABADQMA"
        + "6AMAAA==";

    internal const string MultiPageLzw =
        "SUkqAIAAAACAP8AACBQSBwWEQeFQaGQmGwuHRGIROHxWJRaKReNRmORiPRuPx2QSORSWQyeSSiTSmWSuXSqYS2Yy+ZTWaTeZzmbTqcTufT2gTy"
        + "hT+h0GiUejUmi0ukUylU2oU+pU6qVGq1OrVmsVur12tV6uV+xWGyWCzSmAgAAPAP4ABAABAAAAAAAAAAABBAABAAAAHgAAAAEBBAABAAAAFAAA"
        + "AAIBAwADAAAAOgEAAAMBAwABAAAABQAAAAYBAwABAAAAAgAAABEBBAABAAAACAAAABUBAwABAAAAAwAAABYBBAABAAAAFAAAABcBBAABAAAAdw"
        + "AAABoBBQABAAAAQAEAABsBBQABAAAASAEAABwBAwABAAAAAQAAACgBAwABAAAAAgAAAD0BAwABAAAAAQAAAMABAAAIAAgACAAAdwEA6AMAAAB3"
        + "AQDoAwAAgAAAD/gUFg0HhEJhULhkHgkNiERiUKh8Ti0XhcVjEbjcajkfiUekEjjMkk0MkUnlUplUmlktkcvmEfmUzjs2ls1nEWnU7kM+l1Akk9"
        + "oUoosgolHhNJpUOps3p8XplRgdUnlWidTqNap9cpteosBAAA8A/gAEAAEAAAAAAAAAAAEEAAEAAAAUAAAAAQEEAAEAAAAeAAAAAgEDAAMAAAB6"
        + "AgAAAwEDAAEAAAAFAAAABgEDAAEAAAACAAAAEQEEAAEAAABQAQAAFQEDAAEAAAADAAAAFgEEAAEAAAAeAAAAFwEEAAEAAABvAAAAGgEFAAEAAA"
        + "CAAgAAGwEFAAEAAACIAgAAHAEDAAEAAAABAAAAKAEDAAEAAAACAAAAPQEDAAEAAAACAAAAAAAAAAgACAAIAAB3AQDoAwAAAHcBAOgDAAA=";

    internal static byte[] Bytes(string base64) => Convert.FromBase64String(base64);

    /// <summary>A PNG of one colour, optionally with a pHYs chunk (pixels per metre).</summary>
    internal static byte[] Png(int width, int height, SKColor color, uint? pixelsPerMetre = null)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var png = data.ToArray();
        if (pixelsPerMetre is not { } ppm) return png;
        var body = new byte[9];
        BinaryPrimitives.WriteUInt32BigEndian(body, ppm);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4), ppm);
        body[8] = 1; // metre
        return [.. png[..33], .. Chunk("pHYs", body), .. png[33..]]; // after the 8-byte signature and 25-byte IHDR
    }

    /// <summary>A PNG chunk with its CRC.</summary>
    internal static byte[] Chunk(string type, byte[] body)
    {
        var chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)body.Length);
        for (var i = 0; i < 4; i++) chunk[4 + i] = (byte)type[i];
        body.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + body.Length), Crc32(chunk.AsSpan(4, 4 + body.Length)));
        return chunk;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    /// <summary>A PNG whose header claims <paramref name="width"/> x <paramref name="height"/> (8-bit RGB) with one tiny
    /// IDAT: enough for a decoder to read the size, never to decode.</summary>
    internal static byte[] PngHeaderOnly(uint width, uint height)
    {
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        return [137, 80, 78, 71, 13, 10, 26, 10, .. Chunk("IHDR", ihdr), .. Chunk("IDAT", [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]), .. Chunk("IEND", [])];
    }

    /// <summary>A JPEG drawn by <paramref name="draw"/> on a white canvas.</summary>
    internal static byte[] Jpeg(int width, int height, Action<SKCanvas> draw, int quality = 95)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            draw(canvas);
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();
    }

    /// <summary><paramref name="jpeg"/> with an EXIF APP1 segment (big-endian, one IFD entry: Orientation) right after SOI.</summary>
    internal static byte[] WithExifOrientation(byte[] jpeg, int orientation)
    {
        byte[] exif =
        [
            0xFF, 0xE1, 0x00, 34, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            (byte)'M', (byte)'M', 0x00, 0x2A, 0, 0, 0, 8,
            0x00, 0x01,                                     // one entry
            0x01, 0x12, 0x00, 0x03, 0, 0, 0, 1, 0x00, (byte)orientation, 0, 0,
            0, 0, 0, 0,                                     // no next IFD
        ];
        return [.. jpeg[..2], .. exif, .. jpeg[2..]];
    }

    /// <summary>An uncompressed 24-bit BMP of one colour with the given resolution (pixels per metre).</summary>
    internal static byte[] Bmp(int width, int height, SKColor color, int pixelsPerMetre)
    {
        var rowBytes = (width * 3 + 3) & ~3;
        var bmp = new byte[54 + rowBytes * height];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), height);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34), rowBytes * height);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(38), pixelsPerMetre);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(42), pixelsPerMetre);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var at = 54 + y * rowBytes + x * 3;
                (bmp[at], bmp[at + 1], bmp[at + 2]) = (color.Blue, color.Green, color.Red);
            }
        return bmp;
    }

    /// <summary>A TIFF tag: values of <paramref name="Type"/> (3 SHORT, 4 LONG) inline, or (<paramref name="AtData"/>)
    /// the offset of a block in the data area that follows the IFD.</summary>
    internal readonly record struct Tag(ushort Id, ushort Type, uint Count, uint Value, bool AtData = false);

    /// <summary>A little-endian single-IFD TIFF: header, the IFD with <paramref name="tags"/> (sorted), then
    /// <paramref name="data"/>, to which offsets marked AtData point.</summary>
    internal static byte[] Tiff(IEnumerable<Tag> tags, byte[] data)
    {
        var sorted = tags.OrderBy(t => t.Id).ToList();
        var dataStart = 8 + 2 + sorted.Count * 12 + 4;
        var file = new byte[dataStart + data.Length];
        "II*\0"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(8), (ushort)sorted.Count);
        for (var i = 0; i < sorted.Count; i++)
        {
            var e = file.AsSpan(10 + i * 12);
            var t = sorted[i];
            BinaryPrimitives.WriteUInt16LittleEndian(e, t.Id);
            BinaryPrimitives.WriteUInt16LittleEndian(e[2..], t.Type);
            BinaryPrimitives.WriteUInt32LittleEndian(e[4..], t.Count);
            var value = t.AtData ? (uint)dataStart + t.Value : t.Value;
            if (t.Type == 3 && !t.AtData) BinaryPrimitives.WriteUInt16LittleEndian(e[8..], (ushort)value);
            else BinaryPrimitives.WriteUInt32LittleEndian(e[8..], value);
        }
        data.CopyTo(file, dataStart);
        return file;
    }
}
