using System.Globalization;

namespace Hisui.Pdf.Core.Model;

/// <summary>How the viewer colours pages on screen. Display only: the document, printing and export never change.</summary>
public enum PageColorMode
{
    /// <summary>The page's own colours.</summary>
    Off,
    /// <summary>Lightness inverted (white paper turns black, black text white), hues kept.</summary>
    Night,
    /// <summary>Warm paper and dark brown ink.</summary>
    Sepia,
    /// <summary>The user's paper and ink colours.</summary>
    Custom,
}

/// <summary>An opaque sRGB colour.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb White => new(255, 255, 255);
    public static Rgb Black => new(0, 0, 0);

    /// <summary>Relative lightness 0..1 (the W3C blend-mode luminosity weights).</summary>
    public double Luminosity => (0.3 * R + 0.59 * G + 0.11 * B) / 255.0;

    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";

    /// <summary>Reads "#RRGGBB" (the '#' is optional, surrounding blanks are ignored).</summary>
    public static bool TryParse(string? text, out Rgb color)
    {
        color = default;
        var s = text?.Trim() ?? "";
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length != 6 || !int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return false;
        color = new Rgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }
}

/// <summary>
/// How the viewer recolours a page while drawing it, as layers composed over the page's render instead of a recoloured
/// copy of it (no second bitmap, no per-pixel pass on the CPU): first, when <see cref="Invert"/>, white with the
/// Difference blend (each channel c becomes 1 - c); then <see cref="Multiply"/> with the Multiply blend; then
/// <see cref="Screen"/> with the Screen blend; last, when <see cref="KeepHue"/>, the page render again with the Hue blend
/// (the original hue on the inverted lightness). <see cref="Apply"/> computes the same composition for one colour.
/// </summary>
public sealed record PageColorRecipe(bool Invert, Rgb? Multiply, Rgb? Screen, bool KeepHue)
{
    public static readonly PageColorRecipe None = new(false, null, null, false);

    public static readonly Rgb SepiaPaper = new(0xF4, 0xEC, 0xD8);
    public static readonly Rgb SepiaInk = new(0x5B, 0x46, 0x36);
    public static readonly Rgb DefaultCustomPaper = new(0x1E, 0x24, 0x2B);
    public static readonly Rgb DefaultCustomInk = new(0xD8, 0xDE, 0xE4);

    public bool IsNone => !Invert && Multiply is null && Screen is null && !KeepHue;

    /// <summary>The recipe for <paramref name="mode"/>; <paramref name="paper"/> and <paramref name="ink"/> are used by
    /// <see cref="PageColorMode.Custom"/> only.</summary>
    public static PageColorRecipe For(PageColorMode mode, Rgb paper, Rgb ink) => mode switch
    {
        PageColorMode.Night => new PageColorRecipe(true, null, null, true),
        PageColorMode.Sepia => Tint(SepiaPaper, SepiaInk),
        PageColorMode.Custom => Tint(paper, ink),
        _ => None,
    };

    /// <summary>
    /// Maps white paper to <paramref name="paper"/> and black ink to <paramref name="ink"/>, the greys in between linearly
    /// per channel. Multiply by m then Screen with s turns a channel x into s + x·m·(1 - s), the line from s (x = 0) to
    /// s + m·(1 - s) (x = 1); so s is the colour black maps to and m = (target - s) / (1 - s). Dark paper with light ink
    /// first inverts, so the line runs from the paper (old white, now 0) to the ink. A channel whose ink and paper run
    /// against the rest (lighter ink than paper there, on light paper) cannot be mapped by this line and stays flat.
    /// </summary>
    public static PageColorRecipe Tint(Rgb paper, Rgb ink)
    {
        var invert = paper.Luminosity < ink.Luminosity;
        var (low, high) = invert ? (paper, ink) : (ink, paper);
        var multiply = new Rgb(Gain(low.R, high.R), Gain(low.G, high.G), Gain(low.B, high.B));
        return new PageColorRecipe(invert, multiply == Rgb.White ? null : multiply, low == Rgb.Black ? null : low, false);

        static byte Gain(byte low, byte high) =>
            low >= 255 ? (byte)0 : (byte)Math.Clamp(Math.Round(255.0 * (high - low) / (255 - low)), 0, 255);
    }

    /// <summary>The colour a page pixel of colour <paramref name="c"/> shows with this recipe (the blend formulas of the
    /// W3C Compositing specification, which the renderer's blend modes implement).</summary>
    public Rgb Apply(Rgb c)
    {
        var x = ToUnit(c);
        if (Invert) x = (1 - x.R, 1 - x.G, 1 - x.B);
        if (Multiply is { } m)
        {
            var u = ToUnit(m);
            x = (x.R * u.R, x.G * u.G, x.B * u.B);
        }
        if (Screen is { } s)
        {
            var u = ToUnit(s);
            x = (Scr(x.R, u.R), Scr(x.G, u.G), Scr(x.B, u.B));
        }
        if (KeepHue) x = SetLum(SetSat(ToUnit(c), Sat(x)), Lum(x)); // Hue blend: source = the page, backdrop = x
        return new Rgb(ToByte(x.R), ToByte(x.G), ToByte(x.B));

        static double Scr(double b, double s) => b + s - b * s;
    }

    private static (double R, double G, double B) ToUnit(Rgb c) => (c.R / 255.0, c.G / 255.0, c.B / 255.0);

    private static byte ToByte(double v) => (byte)Math.Clamp(Math.Round(v * 255), 0, 255);

    private static double Lum((double R, double G, double B) c) => 0.3 * c.R + 0.59 * c.G + 0.11 * c.B;

    private static double Sat((double R, double G, double B) c) => Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));

    private static (double R, double G, double B) SetLum((double R, double G, double B) c, double l)
    {
        var d = l - Lum(c);
        return Clip((c.R + d, c.G + d, c.B + d));
    }

    private static (double R, double G, double B) Clip((double R, double G, double B) c)
    {
        var l = Lum(c);
        var n = Math.Min(c.R, Math.Min(c.G, c.B));
        var x = Math.Max(c.R, Math.Max(c.G, c.B));
        if (n < 0 && l - n > 0) c = (l + (c.R - l) * l / (l - n), l + (c.G - l) * l / (l - n), l + (c.B - l) * l / (l - n));
        if (x > 1 && x - l > 0) c = (l + (c.R - l) * (1 - l) / (x - l), l + (c.G - l) * (1 - l) / (x - l), l + (c.B - l) * (1 - l) / (x - l));
        return c;
    }

    private static (double R, double G, double B) SetSat((double R, double G, double B) c, double s)
    {
        var max = Math.Max(c.R, Math.Max(c.G, c.B));
        var min = Math.Min(c.R, Math.Min(c.G, c.B));
        if (max <= min) return (0, 0, 0);
        double Scale(double v) => (v - min) * s / (max - min);
        return (Scale(c.R), Scale(c.G), Scale(c.B));
    }
}
