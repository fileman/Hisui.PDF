namespace Hisui.Pdf.Core.Model;

/// <summary>Which side of the page a viewer keeps fitted to its viewport.</summary>
public enum PageFitMode
{
    /// <summary>A zoom chosen by the user: nothing is fitted.</summary>
    None,
    Width,
    Height,
}

/// <summary>Zoom maths for fit-width / fit-height. The viewer shows a page rotated by a layout transform, so a page
/// turned sideways (90° or 270°) fills the viewport with its height across and its width down.</summary>
public static class PageFit
{
    /// <summary>
    /// The zoom at which a page whose unrotated, unzoomed size is <paramref name="pageWidth"/> x
    /// <paramref name="pageHeight"/>, shown turned by <paramref name="rotationDegrees"/> clockwise, fills the viewport
    /// side <paramref name="mode"/> names, less <paramref name="padding"/>. Null when nothing is fitted or a size is
    /// not known yet (zero).
    /// </summary>
    public static double? Zoom(PageFitMode mode, double pageWidth, double pageHeight, double rotationDegrees,
        double viewportWidth, double viewportHeight, double padding)
    {
        var (shownWidth, shownHeight) = IsSideways(rotationDegrees) ? (pageHeight, pageWidth) : (pageWidth, pageHeight);
        return mode switch
        {
            PageFitMode.Width when shownWidth > 0 && viewportWidth > 0 => (viewportWidth - padding) / shownWidth,
            PageFitMode.Height when shownHeight > 0 && viewportHeight > 0 => (viewportHeight - padding) / shownHeight,
            _ => null,
        };
    }

    /// <summary>True for a quarter turn either way (90°, 270°, -90°, ...): the page's width and height swap on screen.</summary>
    public static bool IsSideways(double rotationDegrees) => (((int)Math.Round(rotationDegrees) % 360) + 360) % 360 is 90 or 270;
}
