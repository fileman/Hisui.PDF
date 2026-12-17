using System.Buffers.Binary;
using System.Globalization;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// Glyph id → Unicode, recovered from an embedded TrueType / OpenType font program: the inverse of its Unicode
/// <c>cmap</c> subtables, then the glyph names of its <c>post</c> table, then its Mac Roman <c>cmap</c>; a font
/// with neither table is taken to be in the standard Macintosh glyph order.
/// Used for text whose font has no /ToUnicode: such PDFs (a common output of report generators) draw with
/// Identity-H glyph ids, which PDFium can only report as raw codes, so copied text came out as gibberish
/// shifted by the font's glyph order ("VL ULFRUGD" for "si ricorda").
/// </summary>
internal static class SfntGlyphUnicode
{
    /// <summary>The map of <paramref name="font"/>, or null when it is no sfnt font or yields no mapping.</summary>
    public static IReadOnlyDictionary<int, int>? Read(ReadOnlySpan<byte> font)
    {
        try { return ReadCore(font); }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return null; // a truncated or malformed table: no mapping rather than a failed extraction
        }
    }

    private static Dictionary<int, int>? ReadCore(ReadOnlySpan<byte> font)
    {
        if (font.Length < 12) return null;
        var version = U32(font, 0);
        if (version is not (0x00010000 or 0x74727565 /* true */ or 0x4F54544F /* OTTO */)) return null;

        int cmap = -1, post = -1, postLength = 0, hhea = -1, hmtx = -1;
        var tables = U16(font, 4);
        for (var i = 0; i < tables; i++)
        {
            var record = 12 + 16 * i;
            var tag = U32(font, record);
            var offset = checked((int)U32(font, record + 8));
            var length = checked((int)U32(font, record + 12));
            if (offset < 0 || length < 0 || offset > font.Length || length > font.Length - offset) continue;
            if (tag == 0x636D6170) cmap = offset;                              // cmap
            else if (tag == 0x706F7374) { post = offset; postLength = length; } // post
            else if (tag == 0x68686561 && length >= 36) hhea = offset;          // hhea
            else if (tag == 0x686D7478) hmtx = offset;                          // hmtx
        }

        var map = new Dictionary<int, int>();
        if (cmap < 0 && post < 0)
        {
            // A subset that kept neither table (as PDFsharp and many report generators write them) says nothing
            // about its glyphs, but such subsets keep the glyph ids of the full font, and the usual text fonts all
            // start in the standard Macintosh order up to "asciitilde". Past it Arial and Times New Roman go on in
            // that order while Liberation and others follow Latin-1: the order under which accented letters are
            // as wide as their base letters (è as e) is taken; with no evidence either way only ASCII is mapped.
            for (var g = 3; g < 98; g++) map[g] = MacGlyphUnicode(g);
            var widths = AdvanceWidths(font, hhea, hmtx);
            if (widths is not null)
            {
                var mac = AccentedWidthMatches(widths, MacGlyphUnicode);
                var latin1 = AccentedWidthMatches(widths, Latin1GlyphUnicode);
                Func<int, int>? order = mac > latin1 ? MacGlyphUnicode : latin1 > mac ? Latin1GlyphUnicode : null;
                if (order is not null)
                    for (var g = 98; g < MacGlyphNames.Length; g++)
                        if (order(g) is > 0 and var u) map[g] = u;
            }
            return map;
        }
        if (cmap >= 0) AddCmap(font, cmap, map, unicode: true);
        if (post >= 0) AddPostNames(font.Slice(post, postLength), map);
        if (cmap >= 0) AddCmap(font, cmap, map, unicode: false);
        return map.Count > 0 ? map : null;
    }

    // ── glyph order guess ────────────────────────────────────────────────────

    /// <summary>Unicode of glyph <paramref name="gid"/> in a font that follows Latin-1 (U+00A0 …) after ASCII, 0 past it.</summary>
    internal static int Latin1GlyphUnicode(int gid) => gid switch
    {
        < 98 => MacGlyphUnicode(gid),
        < 98 + 96 => 0xA0 + gid - 98,
        _ => 0,
    };

    private static int[]? AdvanceWidths(ReadOnlySpan<byte> font, int hhea, int hmtx)
    {
        if (hhea < 0 || hmtx < 0) return null;
        var metrics = U16(font, hhea + 34);
        if (metrics == 0 || hmtx + 4 * metrics > font.Length) return null;
        var widths = new int[Math.Max(metrics, MacGlyphNames.Length)];
        for (var g = 0; g < widths.Length; g++) widths[g] = U16(font, hmtx + 4 * Math.Min(g, metrics - 1));
        return widths;
    }

    /// <summary>How many glyphs past ASCII, read in <paramref name="order"/>, are accented letters exactly as wide as their base letter.</summary>
    private static int AccentedWidthMatches(int[] widths, Func<int, int> order)
    {
        var matches = 0;
        for (var g = 98; g < MacGlyphNames.Length; g++)
        {
            var u = order(g);
            if (u is < 0xC0 or > 0x17F || widths[g] == 0) continue;
            var decomposed = char.ConvertFromUtf32(u).Normalize(System.Text.NormalizationForm.FormD);
            if (decomposed.Length < 2 || decomposed[0] is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z')) continue;
            if (widths[MacGlyphIndexOfAscii(decomposed[0])] == widths[g]) matches++;
        }
        return matches;
    }

    private static int MacGlyphIndexOfAscii(char c) => c - 29;

    // ── cmap ─────────────────────────────────────────────────────────────────

    private static void AddCmap(ReadOnlySpan<byte> font, int cmap, Dictionary<int, int> map, bool unicode)
    {
        var count = U16(font, cmap + 2);
        for (var i = 0; i < count; i++)
        {
            var record = cmap + 4 + 8 * i;
            int platform = U16(font, record), encoding = U16(font, record + 2);
            var isUnicode = platform == 0 || (platform == 3 && encoding is 1 or 10);
            var isMacRoman = platform == 1 && encoding == 0;
            if (unicode ? !isUnicode : !isMacRoman) continue;
            var offset = cmap + checked((int)U32(font, record + 4));
            if (offset < 0 || offset + 4 > font.Length) continue;
            foreach (var (code, glyph) in Subtable(font, offset))
            {
                if (glyph == 0) continue;
                var u = isMacRoman ? MacRoman(code) : code;
                if (u <= 0 || !IsUsable(u)) continue;
                // A glyph reached by several code points keeps the first; a private-use one gives way to a real one.
                if (!map.TryGetValue(glyph, out var existing) || (IsPrivateUse(existing) && !IsPrivateUse(u)))
                    map[glyph] = u;
            }
        }
    }

    private static List<(int Code, int Glyph)> Subtable(ReadOnlySpan<byte> font, int at)
    {
        var result = new List<(int, int)>();
        switch (U16(font, at))
        {
            case 0:
                for (var c = 0; c < 256; c++) result.Add((c, font[at + 6 + c]));
                break;
            case 4:
            {
                var segments = U16(font, at + 6) / 2;
                int ends = at + 14, starts = ends + 2 * segments + 2, deltas = starts + 2 * segments, ranges = deltas + 2 * segments;
                for (var s = 0; s < segments; s++)
                {
                    int end = U16(font, ends + 2 * s), start = U16(font, starts + 2 * s);
                    var delta = (short)U16(font, deltas + 2 * s);
                    var rangeAt = ranges + 2 * s;
                    var range = U16(font, rangeAt);
                    for (var c = start; c <= end && c != 0xFFFF; c++)
                    {
                        int glyph;
                        if (range == 0) glyph = (c + delta) & 0xFFFF;
                        else
                        {
                            var g = U16(font, rangeAt + range + 2 * (c - start));
                            glyph = g == 0 ? 0 : (g + delta) & 0xFFFF;
                        }
                        result.Add((c, glyph));
                    }
                }
                break;
            }
            case 6:
            {
                int first = U16(font, at + 6), count = U16(font, at + 8);
                for (var i = 0; i < count; i++) result.Add((first + i, U16(font, at + 10 + 2 * i)));
                break;
            }
            case 12:
            {
                var groups = U32(font, at + 12);
                for (var g = 0; g < groups && g < 0x10000; g++)
                {
                    var record = at + 16 + 12 * (int)g;
                    uint start = U32(font, record), end = U32(font, record + 4), glyph = U32(font, record + 8);
                    if (end < start || end > 0x10FFFF || end - start > 0xFFFF) continue;
                    for (var c = start; c <= end; c++) result.Add(((int)c, (int)(glyph + c - start)));
                }
                break;
            }
        }
        return result;
    }

    private static int MacRoman(int code)
    {
        if (code < 0x80) return code;
        if (code > 0xFF) return 0;
        var mac = MacRomanEncoding.Value;
        return mac is null ? 0 : mac.GetChars([(byte)code])[0];
    }

    private static readonly Lazy<System.Text.Encoding?> MacRomanEncoding = new(() =>
    {
        try
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            return System.Text.Encoding.GetEncoding(10000);
        }
        catch (Exception) { return null; }
    });

    // ── post ─────────────────────────────────────────────────────────────────

    private static void AddPostNames(ReadOnlySpan<byte> post, Dictionary<int, int> map)
    {
        if (post.Length < 32) return;
        switch (U32(post, 0))
        {
            case 0x00010000: // the standard Macintosh glyph order
                for (var g = 0; g < MacGlyphNames.Length; g++)
                    if (NameToUnicode(MacGlyphNames[g]) is { } u) map.TryAdd(g, u);
                break;
            case 0x00020000:
            {
                var count = U16(post, 32);
                var names = 34 + 2 * count;
                if (names > post.Length) return;
                var custom = new List<string>();
                for (var at = names; at < post.Length;)
                {
                    var length = post[at];
                    if (at + 1 + length > post.Length) break;
                    custom.Add(System.Text.Encoding.ASCII.GetString(post.Slice(at + 1, length)));
                    at += 1 + length;
                }
                for (var g = 0; g < count; g++)
                {
                    var index = U16(post, 34 + 2 * g);
                    var name = index < MacGlyphNames.Length ? MacGlyphNames[index]
                        : index - MacGlyphNames.Length < custom.Count ? custom[index - MacGlyphNames.Length] : null;
                    if (name is not null && NameToUnicode(name) is { } u) map.TryAdd(g, u);
                }
                break;
            }
        }
    }

    /// <summary>The character a glyph name stands for: a standard name, <c>uniXXXX</c>, <c>uXXXX[XX]</c>, or a one-letter name; suffixes (".sc", "_alt") are dropped.</summary>
    internal static int? NameToUnicode(string name)
    {
        var cut = name.IndexOfAny(['.', '_']);
        if (cut > 0) name = name[..cut];
        if (name.Length == 0) return null;
        if (MacNameIndex.Value.TryGetValue(name, out var gid)) return MacGlyphUnicode(gid);
        if (name.Length == 7 && name.StartsWith("uni", StringComparison.Ordinal) && Hex(name.AsSpan(3)) is { } uni) return Usable(uni);
        if (name.Length is >= 5 and <= 7 && name[0] == 'u' && Hex(name.AsSpan(1)) is { } u) return Usable(u);
        if (name.Length == 1 && name[0] < 0x80 && char.IsLetterOrDigit(name[0])) return name[0];
        return null;
    }

    private static int? Usable(int u) => u > 0 && IsUsable(u) ? u : null;

    private static int? Hex(ReadOnlySpan<char> s) =>
        int.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static bool IsUsable(int u) => u is >= 0x20 and <= 0x10FFFF and not (>= 0x7F and < 0xA0) and not (>= 0xD800 and <= 0xDFFF);

    private static bool IsPrivateUse(int u) => u is >= 0xE000 and <= 0xF8FF;

    private static readonly Lazy<Dictionary<string, int>> MacNameIndex = new(() =>
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var g = 3; g < MacGlyphNames.Length; g++) index.TryAdd(MacGlyphNames[g], g);
        return index;
    });

    /// <summary>Unicode of the standard Macintosh glyph <paramref name="gid"/> (0 for the three control glyphs).</summary>
    internal static int MacGlyphUnicode(int gid) => gid switch
    {
        < 3 => 0,
        < 98 => gid + 29, // space … asciitilde follow ASCII
        _ => MacHighUnicode[gid - 98],
    };

    /// <summary>The 258 glyph names of the standard Macintosh order (the TrueType <c>post</c> table, format 1).</summary>
    internal static readonly string[] MacGlyphNames = (
        ".notdef .null nonmarkingreturn space exclam quotedbl numbersign dollar percent ampersand quotesingle " +
        "parenleft parenright asterisk plus comma hyphen period slash zero one two three four five six seven eight nine " +
        "colon semicolon less equal greater question at A B C D E F G H I J K L M N O P Q R S T U V W X Y Z " +
        "bracketleft backslash bracketright asciicircum underscore grave a b c d e f g h i j k l m n o p q r s t u v w x y z " +
        "braceleft bar braceright asciitilde Adieresis Aring Ccedilla Eacute Ntilde Odieresis Udieresis aacute agrave " +
        "acircumflex adieresis atilde aring ccedilla eacute egrave ecircumflex edieresis iacute igrave icircumflex " +
        "idieresis ntilde oacute ograve ocircumflex odieresis otilde uacute ugrave ucircumflex udieresis dagger degree " +
        "cent sterling section bullet paragraph germandbls registered copyright trademark acute dieresis notequal AE " +
        "Oslash infinity plusminus lessequal greaterequal yen mu partialdiff summation product pi integral ordfeminine " +
        "ordmasculine Omega ae oslash questiondown exclamdown logicalnot radical florin approxequal Delta guillemotleft " +
        "guillemotright ellipsis nonbreakingspace Agrave Atilde Otilde OE oe endash emdash quotedblleft quotedblright " +
        "quoteleft quoteright divide lozenge ydieresis Ydieresis fraction currency guilsinglleft guilsinglright fi fl " +
        "daggerdbl periodcentered quotesinglbase quotedblbase perthousand Acircumflex Ecircumflex Aacute Edieresis " +
        "Egrave Iacute Icircumflex Idieresis Igrave Oacute Ocircumflex apple Ograve Uacute Ucircumflex Ugrave dotlessi " +
        "circumflex tilde macron breve dotaccent ring cedilla hungarumlaut ogonek caron Lslash lslash Scaron scaron " +
        "Zcaron zcaron brokenbar Eth eth Yacute yacute Thorn thorn minus multiply onesuperior twosuperior threesuperior " +
        "onehalf onequarter threequarters franc Gbreve gbreve Idotaccent Scedilla scedilla Cacute cacute Ccaron ccaron dcroat")
        .Split(' ');

    /// <summary>Unicode of <see cref="MacGlyphNames"/> from index 98 (Adieresis) on.</summary>
    private static readonly int[] MacHighUnicode =
    [
        0xC4, 0xC5, 0xC7, 0xC9, 0xD1, 0xD6, 0xDC, 0xE1, 0xE0, 0xE2, 0xE4, 0xE3, 0xE5, 0xE7, 0xE9, 0xE8,
        0xEA, 0xEB, 0xED, 0xEC, 0xEE, 0xEF, 0xF1, 0xF3, 0xF2, 0xF4, 0xF6, 0xF5, 0xFA, 0xF9, 0xFB, 0xFC,
        0x2020, 0xB0, 0xA2, 0xA3, 0xA7, 0x2022, 0xB6, 0xDF, 0xAE, 0xA9, 0x2122, 0xB4, 0xA8, 0x2260, 0xC6, 0xD8,
        0x221E, 0xB1, 0x2264, 0x2265, 0xA5, 0xB5, 0x2202, 0x2211, 0x220F, 0x3C0, 0x222B, 0xAA, 0xBA, 0x3A9,
        0xE6, 0xF8, 0xBF, 0xA1, 0xAC, 0x221A, 0x192, 0x2248, 0x2206, 0xAB, 0xBB, 0x2026, 0xA0, 0xC0, 0xC3, 0xD5,
        0x152, 0x153, 0x2013, 0x2014, 0x201C, 0x201D, 0x2018, 0x2019, 0xF7, 0x25CA, 0xFF, 0x178, 0x2044, 0xA4, 0x2039, 0x203A,
        0xFB01, 0xFB02, 0x2021, 0xB7, 0x201A, 0x201E, 0x2030, 0xC2, 0xCA, 0xC1, 0xCB, 0xC8, 0xCD, 0xCE, 0xCF, 0xCC,
        0xD3, 0xD4, 0xF8FF, 0xD2, 0xDA, 0xDB, 0xD9, 0x131, 0x2C6, 0x2DC, 0xAF, 0x2D8, 0x2D9, 0x2DA, 0xB8, 0x2DD,
        0x2DB, 0x2C7, 0x141, 0x142, 0x160, 0x161, 0x17D, 0x17E, 0xA6, 0xD0, 0xF0, 0xDD, 0xFD, 0xDE, 0xFE, 0x2212,
        0xD7, 0xB9, 0xB2, 0xB3, 0xBD, 0xBC, 0xBE, 0x20A3, 0x11E, 0x11F, 0x130, 0x15E, 0x15F, 0x106, 0x107, 0x10C,
        0x10D, 0x111,
    ];

    private static ushort U16(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt16BigEndian(s[at..]);

    private static uint U32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt32BigEndian(s[at..]);
}
