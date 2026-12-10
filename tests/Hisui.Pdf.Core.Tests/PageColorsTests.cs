using Hisui.Pdf.Core.Model;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Page display colours: the blend layers the viewer draws over a page must take white paper to the paper colour
/// and black ink to the ink colour, and night mode must invert lightness while keeping hues.</summary>
public class PageColorsTests
{
    private static void Near(Rgb expected, Rgb actual, int tolerance = 2)
    {
        Assert.InRange(actual.R, Math.Max(0, expected.R - tolerance), Math.Min(255, expected.R + tolerance));
        Assert.InRange(actual.G, Math.Max(0, expected.G - tolerance), Math.Min(255, expected.G + tolerance));
        Assert.InRange(actual.B, Math.Max(0, expected.B - tolerance), Math.Min(255, expected.B + tolerance));
    }

    [Fact]
    public void Off_DrawsNothing()
    {
        var recipe = PageColorRecipe.For(PageColorMode.Off, Rgb.White, Rgb.Black);

        Assert.True(recipe.IsNone);
        Assert.Equal(new Rgb(12, 200, 99), recipe.Apply(new Rgb(12, 200, 99)));
    }

    [Fact]
    public void Sepia_MapsPaperAndInk()
    {
        var recipe = PageColorRecipe.For(PageColorMode.Sepia, Rgb.White, Rgb.Black);

        Assert.False(recipe.Invert);
        Near(PageColorRecipe.SepiaPaper, recipe.Apply(Rgb.White));
        Near(PageColorRecipe.SepiaInk, recipe.Apply(Rgb.Black));
    }

    [Fact]
    public void Custom_DarkPaperLightInk_InvertsThenMaps()
    {
        var paper = new Rgb(0x10, 0x20, 0x30);
        var ink = new Rgb(0xE0, 0xD0, 0xC0);
        var recipe = PageColorRecipe.For(PageColorMode.Custom, paper, ink);

        Assert.True(recipe.Invert);
        Near(paper, recipe.Apply(Rgb.White));
        Near(ink, recipe.Apply(Rgb.Black));
    }

    [Fact]
    public void Custom_GreysMapLinearlyBetweenInkAndPaper()
    {
        var paper = new Rgb(250, 240, 220);
        var ink = new Rgb(40, 30, 20);
        var recipe = PageColorRecipe.Tint(paper, ink);

        var mid = recipe.Apply(new Rgb(128, 128, 128));

        Near(new Rgb((byte)(40 + 210 * 128 / 255.0), (byte)(30 + 210 * 128 / 255.0), (byte)(20 + 200 * 128 / 255.0)), mid, tolerance: 3);
    }

    [Fact]
    public void Custom_WhiteOnBlack_IsPlainInversion()
    {
        var recipe = PageColorRecipe.Tint(Rgb.Black, Rgb.White);

        Assert.True(recipe.Invert);
        Assert.Null(recipe.Screen);   // black maps to black: no screen layer
        Assert.Null(recipe.Multiply); // full range: no multiply layer
        Assert.Equal(Rgb.Black, recipe.Apply(Rgb.White));
        Assert.Equal(Rgb.White, recipe.Apply(Rgb.Black));
    }

    [Fact]
    public void Night_InvertsLightness()
    {
        var recipe = PageColorRecipe.For(PageColorMode.Night, Rgb.White, Rgb.Black);

        Assert.True(recipe.Invert && recipe.KeepHue);
        Assert.Equal(Rgb.Black, recipe.Apply(Rgb.White));
        Assert.Equal(Rgb.White, recipe.Apply(Rgb.Black));
        Near(new Rgb(178, 178, 178), recipe.Apply(new Rgb(77, 77, 77)), tolerance: 1); // greys stay grey
    }

    [Theory]
    [InlineData(0, 0, 255)]   // blue
    [InlineData(200, 30, 30)] // dark red
    [InlineData(20, 140, 40)] // green
    public void Night_KeepsHue_WhereAPlainInversionWouldFlipIt(byte r, byte g, byte b)
    {
        var original = new Rgb(r, g, b);

        var night = PageColorRecipe.For(PageColorMode.Night, Rgb.White, Rgb.Black).Apply(original);

        Assert.Equal(Dominant(original), Dominant(night)); // a plain inversion turns blue into yellow
        Assert.NotEqual(original, night);
    }

    [Fact]
    public void Night_DarkColourBecomesLight()
    {
        var night = PageColorRecipe.For(PageColorMode.Night, Rgb.White, Rgb.Black).Apply(new Rgb(0, 0, 128));

        Assert.True(night.Luminosity > 0.5);
    }

    private static int Dominant(Rgb c) => c.R >= c.G && c.R >= c.B ? 0 : c.G >= c.B ? 1 : 2;

    [Theory]
    [InlineData("#1E242B", 0x1E, 0x24, 0x2B)]
    [InlineData("  f4ecd8 ", 0xF4, 0xEC, 0xD8)]
    public void Parse_HexColours(string text, byte r, byte g, byte b)
    {
        Assert.True(Rgb.TryParse(text, out var color));
        Assert.Equal(new Rgb(r, g, b), color);
        Assert.True(Rgb.TryParse(color.ToHex(), out var again));
        Assert.Equal(color, again);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("#12345")]
    [InlineData("#GGHHII")]
    [InlineData("red")]
    public void Parse_RejectsNonHex(string? text) => Assert.False(Rgb.TryParse(text, out _));
}
