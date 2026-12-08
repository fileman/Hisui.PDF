using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Hisui.Pdf.App.Imaging;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// Recolours the page render beneath it for the page display colours (<see cref="PageDisplayColors"/>) while drawing: it
/// composes blend layers over what is already drawn (Difference with white to invert, Multiply and Screen with solid colours
/// to map paper and ink, the render again with the Hue blend to keep its hues), so there is no recoloured copy of the
/// bitmap and no pixel pass on the CPU. Must lie exactly over the page image (same bounds), after it and before the overlays
/// (fields, selection, annotations), which keep their own colours. Draws nothing, and is hidden, when the colours are off.
/// </summary>
public sealed class PageColorLayer : Control
{
    /// <summary>The page render beneath (for the hue layer of night mode).</summary>
    public static readonly StyledProperty<IImage?> SourceProperty = AvaloniaProperty.Register<PageColorLayer, IImage?>(nameof(Source));

    // 1x1 solid colours, stretched over the page with nearest-neighbour sampling (a few bytes each, shared by every page).
    private static readonly Dictionary<Rgb, Bitmap> Solids = [];

    static PageColorLayer()
    {
        AffectsRender<PageColorLayer>(SourceProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<PageColorLayer>(false);
    }

    public IImage? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        PageDisplayColors.Changed += OnColorsChanged;
        OnColorsChanged();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        PageDisplayColors.Changed -= OnColorsChanged;
    }

    private void OnColorsChanged()
    {
        IsVisible = !PageDisplayColors.Recipe.IsNone;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var recipe = PageDisplayColors.Recipe;
        var rect = new Rect(Bounds.Size);
        if (recipe.IsNone || rect.Width <= 0 || rect.Height <= 0) return;
        if (recipe.Invert) Draw(context, Solid(Rgb.White), rect, BitmapBlendingMode.Difference, solid: true);
        if (recipe.Multiply is { } multiply) Draw(context, Solid(multiply), rect, BitmapBlendingMode.Multiply, solid: true);
        if (recipe.Screen is { } screen) Draw(context, Solid(screen), rect, BitmapBlendingMode.Screen, solid: true);
        if (recipe.KeepHue && Source is { } source) Draw(context, source, rect, BitmapBlendingMode.Hue, solid: false);
    }

    private static void Draw(DrawingContext context, IImage image, Rect rect, BitmapBlendingMode mode, bool solid)
    {
        using (context.PushRenderOptions(new RenderOptions
               {
                   BitmapBlendingMode = mode,
                   // A solid stretched with filtering would fade at its edges; the page keeps the image's own quality.
                   BitmapInterpolationMode = solid ? BitmapInterpolationMode.None : BitmapInterpolationMode.Unspecified,
               }))
            context.DrawImage(image, new Rect(image.Size), rect);
    }

    private static Bitmap Solid(Rgb color)
    {
        if (Solids.TryGetValue(color, out var bitmap)) return bitmap;
        var bgra = GCHandle.Alloc(new byte[] { color.B, color.G, color.R, 255 }, GCHandleType.Pinned);
        try
        {
            bitmap = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, bgra.AddrOfPinnedObject(), new PixelSize(1, 1), new Vector(96, 96), 4);
        }
        finally
        {
            bgra.Free();
        }
        if (Solids.Count > 32) // custom colours tried one after another
        {
            // Safe while pages still show them: recorded render data holds its own clone of the bitmap reference.
            foreach (var old in Solids.Values) old.Dispose();
            Solids.Clear();
        }
        Solids[color] = bitmap;
        return bitmap;
    }
}
