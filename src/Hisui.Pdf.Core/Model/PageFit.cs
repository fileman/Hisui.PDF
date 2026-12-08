namespace Hisui.Pdf.Core.Model;

/// <summary>Which side of the page a viewer keeps fitted to its viewport.</summary>
public enum PageFitMode
{
    /// <summary>A zoom chosen by the user: nothing is fitted.</summary>
    None,
    Width,
    Height,
    /// <summary>The whole page (or two-page spread) visible: the smaller of the width and height fits.</summary>
    Page,
}

/// <summary>Zoom maths for fit-width / fit-height / fit-page. The viewer shows a page rotated by a layout transform, so a
/// page turned sideways (90° or 270°) fills the viewport with its height across and its width down.</summary>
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
        return Fit(mode, shownWidth, shownHeight, 0, viewportWidth, viewportHeight, padding);
    }

    /// <summary>
    /// The zoom at which the pages of one two-page spread, laid side by side by <see cref="SpreadLayout"/> with
    /// <paramref name="gap"/> screen pixels between them (the gap does not zoom), fill the viewport side
    /// <paramref name="mode"/> names, less <paramref name="padding"/>. Null when nothing is fitted, the spread is empty or
    /// a size is not known yet.
    /// </summary>
    public static double? Zoom(PageFitMode mode, IReadOnlyList<SpreadPage> pages, double gap,
        double viewportWidth, double viewportHeight, double padding)
    {
        if (pages.Count == 0) return null;
        var (width, height, fixedWidth) = SpreadLayout.Measure(pages, gap);
        return Fit(mode, width, height, fixedWidth, viewportWidth, viewportHeight, padding);
    }

    /// <summary>Content <paramref name="width"/> x <paramref name="height"/> scales with the zoom, <paramref name="fixedWidth"/>
    /// (gaps) does not.</summary>
    private static double? Fit(PageFitMode mode, double width, double height, double fixedWidth,
        double viewportWidth, double viewportHeight, double padding)
    {
        double? byWidth = width > 0 && viewportWidth > 0 ? (viewportWidth - padding - fixedWidth) / width : null;
        double? byHeight = height > 0 && viewportHeight > 0 ? (viewportHeight - padding) / height : null;
        return mode switch
        {
            PageFitMode.Width => byWidth,
            PageFitMode.Height => byHeight,
            PageFitMode.Page when byWidth is { } w && byHeight is { } h => Math.Min(w, h),
            _ => null,
        };
    }

    /// <summary>True for a quarter turn either way (90°, 270°, -90°, ...): the page's width and height swap on screen.</summary>
    public static bool IsSideways(double rotationDegrees) => (((int)Math.Round(rotationDegrees) % 360) + 360) % 360 is 90 or 270;
}
