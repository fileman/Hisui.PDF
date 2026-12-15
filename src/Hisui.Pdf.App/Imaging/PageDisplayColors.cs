using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Imaging;

/// <summary>
/// The page display colours in force for every window (a user preference, UI thread only). Page views draw them with
/// <see cref="Views.PageColorLayer"/> over each page's render: display only, the document, printing, export and the
/// thumbnails keep their own colours.
/// </summary>
public static class PageDisplayColors
{
    public static PageColorRecipe Recipe { get; private set; } = PageColorRecipe.None;

    /// <summary>Raised on the UI thread when <see cref="Recipe"/> changes.</summary>
    public static event Action? Changed;

    public static void Apply(PageColorMode mode, Rgb paper, Rgb ink)
    {
        var recipe = PageColorRecipe.For(mode, paper, ink);
        if (recipe == Recipe) return;
        Recipe = recipe;
        Changed?.Invoke();
    }
}
