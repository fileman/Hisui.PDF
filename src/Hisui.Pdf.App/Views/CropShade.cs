using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// Shades what a page's crop hides and outlines the crop, over the page's render. The crop is not applied to the render
/// itself: the whole page stays visible (and editable) underneath, as the crop hides content without deleting it.
/// <see cref="Crop"/> is normalized over the control (top-left origin), like the render it lies on.
/// </summary>
public sealed class CropShade : Control
{
    public static readonly StyledProperty<PdfRect?> CropProperty = AvaloniaProperty.Register<CropShade, PdfRect?>(nameof(Crop));

    private static readonly IBrush Shade = new ImmutableSolidColorBrush(Color.FromArgb(0x80, 0x30, 0x30, 0x30));
    private static readonly IPen Edge = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xD9, 0x3A, 0x3A)), 1.2, new ImmutableDashStyle([4, 3], 0));

    static CropShade()
    {
        AffectsRender<CropShade>(CropProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<CropShade>(false);
    }

    public PdfRect? Crop
    {
        get => GetValue(CropProperty);
        set => SetValue(CropProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Crop is not { } crop) return;
        var (w, h) = (Bounds.Width, Bounds.Height);
        if (w <= 0 || h <= 0) return;
        var inner = new Rect(crop.Left * w, crop.Top * h, Math.Max(0, crop.Width * w), Math.Max(0, crop.Height * h));
        context.FillRectangle(Shade, new Rect(0, 0, w, inner.Top));
        context.FillRectangle(Shade, new Rect(0, inner.Bottom, w, Math.Max(0, h - inner.Bottom)));
        context.FillRectangle(Shade, new Rect(0, inner.Top, inner.Left, inner.Height));
        context.FillRectangle(Shade, new Rect(inner.Right, inner.Top, Math.Max(0, w - inner.Right), inner.Height));
        context.DrawRectangle(null, Edge, inner);
    }
}
