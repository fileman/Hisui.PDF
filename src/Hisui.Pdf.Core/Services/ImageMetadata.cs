namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Metadata carried inside encoded image data, not in the PDF's own dictionaries: what a camera or an editor writes into
/// a JPEG (EXIF with GPS position and camera serial, XMP, IPTC, comments, thumbnails, data after the image) or a JPEG 2000
/// file (XML, UUID and label boxes, codestream comments). JPEG segments can be removed without touching the image: the
/// entropy-coded data, the tables and the segments a decoder reads (JFIF, the ICC profile, Adobe's colour transform) stay
/// byte for byte (the JFIF header too, without its thumbnail). Parsing is linear and bounded by the data, never read
/// past its end; JPEG data it can't walk to the end-of-image marker or whose kept segments hold unaccounted bytes, and
/// every JPEG 2000 image (only partly read), is reported as <see cref="NotChecked"/>, never as clean.
/// </summary>
internal static class ImageMetadata
{
    /// <summary>Reported for data this parser could not walk from its start marker to its end marker: a decoder may still
    /// read it (PDFium looks for the start marker past leading bytes, libjpeg skips stray bytes between segments), so
    /// it may hold metadata this parser never saw.</summary>
    public const string NotChecked = "not checked";

    /// <summary>The kinds of metadata segments in <paramref name="jpeg"/> (as "EXIF", "XMP", "IPTC", "COM", "APP3"…,
    /// "trailing data"), each once, and <see cref="NotChecked"/> last when the data could not be walked to its end-of-image
    /// marker or a segment kept for the decoder holds bytes its format does not account for (see
    /// <see cref="JpegMetadataRanges"/>); empty only when it was walked in full and has none.</summary>
    public static List<string> InJpeg(ReadOnlySpan<byte> jpeg)
    {
        var kinds = new List<string>();
        var (ranges, complete, unaccounted) = JpegMetadataRanges(jpeg);
        foreach (var range in ranges)
            if (!kinds.Contains(range.Kind)) kinds.Add(range.Kind);
        if (!complete || unaccounted) kinds.Add(NotChecked);
        return kinds;
    }

    // The Adobe segment's payload: "Adobe", version (2), flags0 (2), flags1 (2), colour transform (1).
    private const int AdobeLength = 12;

    // An ICC_PROFILE chunk's header: "ICC_PROFILE\0", sequence number (1), chunk count (1); the profile data follows.
    private const int IccHeader = 14;

    /// <summary>
    /// Whether content-stream data draws an inline image (BI … ID) whose filters include DCT or JPX: a JPEG or JPEG 2000
    /// file inside the content itself, with whatever metadata it carries, which this app neither reads nor strips. Names
    /// are compared with their #xx escapes decoded, as a viewer reads them. Bytes after ID are image data and may look
    /// like another BI: read as one, it can only make the answer true, never hide an image.
    /// </summary>
    public static bool HasJpegInlineImage(ReadOnlySpan<byte> content)
    {
        var at = 0;
        while ((at = Operator(content, at, "BI"u8)) >= 0)
        {
            var start = at + 2;
            var id = Operator(content, start, "ID"u8);
            var dictionary = DecodeNameEscapes(id < 0 ? content[start..] : content[start..id]);
            if (dictionary.AsSpan().IndexOf("/DCT"u8) >= 0 || dictionary.AsSpan().IndexOf("/JPX"u8) >= 0) return true;
            if (id < 0) return false;
            at = id + 2;
        }
        return false;
    }

    /// <summary>Where <paramref name="op"/> stands as an operator at or after <paramref name="from"/>: delimited on both
    /// sides, and not the end of a name ("/ID").</summary>
    private static int Operator(ReadOnlySpan<byte> data, int from, ReadOnlySpan<byte> op)
    {
        while (from <= data.Length - op.Length)
        {
            var i = data[from..].IndexOf(op);
            if (i < 0) return -1;
            i += from;
            var end = i + op.Length;
            if ((i == 0 || (IsDelimiter(data[i - 1]) && data[i - 1] != '/')) && (end == data.Length || IsDelimiter(data[end]))) return i;
            from = i + 1;
        }
        return -1;
    }

    private static bool IsDelimiter(byte b) =>
        b is 0 or 9 or 10 or 12 or 13 or 32 or (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']'
            or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    private static byte[] DecodeNameEscapes(ReadOnlySpan<byte> text)
    {
        var output = new byte[text.Length];
        var n = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '#' && i + 2 < text.Length && Hex(text[i + 1]) is { } high && Hex(text[i + 2]) is { } low)
            {
                output[n++] = (byte)(high << 4 | low);
                i += 2;
            }
            else output[n++] = text[i];
        }
        return output[..n];

        static int? Hex(byte b) => b switch
        {
            >= (byte)'0' and <= (byte)'9' => b - '0',
            >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
            >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
            _ => null,
        };
    }

    /// <summary><paramref name="jpeg"/> without its metadata segments and anything after its end marker; null when there
    /// is nothing to remove or it is not a JPEG this can parse. In data that can't be walked to its end, only the segments
    /// before the point where the walk stopped are removed (they are where a decoder finds them too); the rest is kept
    /// as it is, and <see cref="InJpeg"/> still reports it.</summary>
    public static byte[]? StripJpeg(byte[] jpeg)
    {
        var (ranges, _, _) = JpegMetadataRanges(jpeg);
        if (ranges.Count == 0) return null;
        var output = new MemoryStream(jpeg.Length);
        var at = 0;
        foreach (var (start, end, _, replacement) in ranges)
        {
            output.Write(jpeg, at, start - at);
            if (replacement is not null) output.Write(replacement);
            at = end;
        }
        output.Write(jpeg, at, jpeg.Length - at);
        return output.ToArray();
    }

    // Segments a decoder reads, kept: APP0 "JFIF" (its header only: see JfifHeader), APP2 "ICC_PROFILE", APP14 "Adobe".
    // Every other APPn and COM is metadata a decoder skips.
    private static bool KeptApp(byte marker, ReadOnlySpan<byte> payload) => marker switch
    {
        0xE2 => payload.StartsWith("ICC_PROFILE\0"u8),
        0xEE => payload.StartsWith("Adobe"u8),
        _ => false,
    };

    // The JFIF header: "JFIF\0", version (2), units (1), densities (4), thumbnail width and height (1 + 1). What follows
    // it is an uncompressed thumbnail (3 bytes a pixel): a picture of the image as it was when the file was written,
    // before a crop for instance. A decoder reads only the header.
    private const int JfifHeader = 14;

    /// <summary>The APP0 JFIF segment with <paramref name="payload"/>'s header and a 0×0 thumbnail.</summary>
    private static byte[] JfifWithoutThumbnail(ReadOnlySpan<byte> payload) =>
        [0xFF, 0xE0, 0, JfifHeader + 2, .. payload[..(JfifHeader - 2)], 0, 0];

    private static string Kind(byte marker, ReadOnlySpan<byte> payload) => marker switch
    {
        0xFE => "COM",
        0xE1 when payload.StartsWith("Exif\0"u8) => "EXIF",
        0xE1 when payload.StartsWith("http://ns.adobe.com/"u8) => "XMP",
        0xED => "IPTC",
        0xE0 => "JFXX",
        0xE2 => "APP2",
        _ => $"APP{marker - 0xE0}",
    };

    /// <summary>The metadata segments of a JPEG (start at the marker, end after the segment) in file order, and the
    /// bytes after the end-of-image marker; and whether the walk reached that marker. Anything it can't be sure of (no
    /// start marker at the first byte, a byte between segments that is no marker, a marker code outside C0–FE, a length
    /// past the end) ends the walk there, incomplete: it never guesses past what it can parse. A range with a
    /// replacement is written as that replacement (a JFIF segment cut to its header). <c>Unaccounted</c>: a segment kept
    /// for the decoder holds bytes its format does not account for, which are kept and never read here: an Adobe
    /// segment longer than its fixed payload, or ICC_PROFILE chunks holding more data than the profile's own header
    /// declares (or holding data with no readable size). What a profile holds within its declared size (its tags) is not
    /// read either.</summary>
    private static (List<(int Start, int End, string Kind, byte[]? Replacement)> Ranges, bool Complete, bool Unaccounted) JpegMetadataRanges(ReadOnlySpan<byte> data)
    {
        var ranges = new List<(int, int, string, byte[]?)>();
        var unaccounted = false;
        long iccData = 0;
        long? iccDeclared = null;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return (ranges, false, false);
        var pos = 2;
        while (pos + 1 < data.Length)
        {
            if (data[pos] != 0xFF) return (ranges, false, unaccounted); // not at a marker: stray bytes a decoder may skip
            while (pos + 1 < data.Length && data[pos + 1] == 0xFF) pos++; // fill bytes
            if (pos + 1 >= data.Length) return (ranges, false, unaccounted);
            var start = pos;
            var marker = data[pos + 1];
            pos += 2;
            // 00 (a stuffed byte), 01 (TEM), the reserved 02–BF and a second start of image are no segment this walk
            // can measure.
            if (marker is < 0xC0 or 0xD8) return (ranges, false, unaccounted);
            if (marker == 0xD9) // end of image: what follows is no part of it
            {
                if (HasData(data[pos..])) ranges.Add((pos, data.Length, "trailing data", null));
                unaccounted |= iccData > 0 && (iccDeclared is not { } declared || iccData > declared);
                return (ranges, true, unaccounted);
            }
            if (marker is >= 0xD0 and <= 0xD7) continue; // restart markers: no length
            if (pos + 2 > data.Length) return (ranges, false, unaccounted);
            var length = (data[pos] << 8) | data[pos + 1];
            if (length < 2 || pos + length > data.Length) return (ranges, false, unaccounted);
            var end = pos + length;
            if (marker is >= 0xE0 and <= 0xEF or 0xFE)
            {
                var payload = data[(pos + 2)..end];
                if (marker == 0xE0 && payload.StartsWith("JFIF\0"u8))
                {
                    // Kept for its header; anything past it (a thumbnail, or bytes no field accounts for) goes.
                    if (payload.Length > JfifHeader) ranges.Add((start, end, "JFIF thumbnail", JfifWithoutThumbnail(payload)));
                }
                else if (!KeptApp(marker, payload)) ranges.Add((start, end, Kind(marker, payload), null));
                else if (marker == 0xEE) unaccounted |= payload.Length > AdobeLength;
                else if (payload.Length > IccHeader)
                {
                    iccData += payload.Length - IccHeader;
                    if (payload[12] == 1 && payload.Length >= IccHeader + 4)
                    {
                        unaccounted |= iccDeclared is not null; // two first chunks: which one a decoder takes is unknown
                        iccDeclared = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(IccHeader, 4));
                    }
                }
            }
            pos = end;
            if (marker == 0xDA) // start of scan: entropy-coded data runs to the next marker that is not a restart
            {
                while (pos + 1 < data.Length && !(data[pos] == 0xFF && data[pos + 1] is not 0x00 and not 0xFF and not (>= 0xD0 and <= 0xD7)))
                    pos++;
                if (pos + 1 >= data.Length) return (ranges, false, unaccounted); // no end-of-image marker
            }
        }
        return (ranges, false, unaccounted);
    }

    private static bool HasData(ReadOnlySpan<byte> tail)
    {
        foreach (var b in tail)
            if (b is not (0 or (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')) return true;
        return false;
    }

    /// <summary>The kinds of metadata boxes in a JPEG 2000 file (JP2/JPX: "xml ", "uuid", "uinf", "jp2i", "asoc",
    /// "lbl "), and "COM" for comments in its codestream's main header (or a bare codestream's), each once; always with
    /// <see cref="NotChecked"/> last. This parser reads the top-level boxes and the codestream's main header only: comments
    /// in tile-part headers, boxes of other types and boxes nested in others (jp2h, asoc…) are never read, and JPEG 2000
    /// data is never stripped, so no JPEG 2000 image is ever reported clean.</summary>
    public static List<string> InJpeg2000(ReadOnlySpan<byte> data)
    {
        var kinds = new List<string>();
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0x4F)
        {
            if (CodestreamComment(data)) kinds.Add("COM");
        }
        else if (data.Length >= 12 && data[4..8].SequenceEqual("jP  "u8))
        {
            var pos = 0;
            while (pos + 8 <= data.Length)
            {
                long length = (uint)((data[pos] << 24) | (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3]);
                var type = System.Text.Encoding.Latin1.GetString(data.Slice(pos + 4, 4));
                var header = 8;
                if (length == 1)
                {
                    if (pos + 16 > data.Length) break;
                    length = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
                    header = 16;
                }
                else if (length == 0) length = data.Length - pos;
                if (length < header || length > data.Length - pos) break;
                if (type is "xml " or "uuid" or "uinf" or "jp2i" or "asoc" or "lbl " && !kinds.Contains(type.Trim())) kinds.Add(type.Trim());
                if (type == "jp2c" && CodestreamComment(data.Slice(pos + header, (int)length - header)) && !kinds.Contains("COM")) kinds.Add("COM");
                pos += (int)length;
            }
        }
        kinds.Add(NotChecked);
        return kinds;
    }

    /// <summary>Whether the main header of a codestream (SOC, then marker segments up to the first tile part, SOT) has a
    /// comment (COM), as far as it can be walked.</summary>
    private static bool CodestreamComment(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2 || data[0] != 0xFF || data[1] != 0x4F) return false;
        var pos = 2;
        while (pos + 2 <= data.Length && data[pos] == 0xFF)
        {
            var marker = data[pos + 1];
            if (marker == 0x90) return false; // SOT: main header over
            if (marker == 0x64) return true; // COM
            if (pos + 4 > data.Length) return false;
            var length = (data[pos + 2] << 8) | data[pos + 3];
            if (length < 2) return false;
            pos += 2 + length;
        }
        return false;
    }
}
