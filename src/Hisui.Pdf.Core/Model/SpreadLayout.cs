namespace Hisui.Pdf.Core.Model;

/// <summary>One row of a two-page view: <see cref="Count"/> (1 or 2) pages from page index <see cref="First"/>.</summary>
public readonly record struct Spread(int First, int Count)
{
    public int Last => First + Count - 1;

    public bool Contains(int pageIndex) => pageIndex >= First && pageIndex <= Last;
}

/// <summary>A page as a spread lays it out: its unrotated, unzoomed size and its on-screen turn (clockwise degrees).</summary>
public readonly record struct SpreadPage(double Width, double Height, double RotationDegrees)
{
    public double ShownWidth => PageFit.IsSideways(RotationDegrees) ? Height : Width;

    public double ShownHeight => PageFit.IsSideways(RotationDegrees) ? Width : Height;
}

/// <summary>Where one page of a spread goes, relative to the spread's top-left corner.</summary>
public readonly record struct SpreadSlot(double X, double Y, double Width, double Height);

/// <summary>
/// Two-page view: which pages pair up, and how a pair is laid out. Without a cover pages pair as (1,2), (3,4), ...; with the
/// cover alone the first page stands by itself, then (2,3), (4,5), ... (a printed book's spreads). The last spread holds
/// one page when the pages run out. Indexes are zero-based.
/// </summary>
public static class SpreadLayout
{
    /// <summary>Number of spreads for <paramref name="pageCount"/> pages (0 for none).</summary>
    public static int Count(int pageCount, bool coverAlone) =>
        pageCount <= 0 ? 0 : coverAlone ? 1 + pageCount / 2 : (pageCount + 1) / 2;

    /// <summary>The spread holding page <paramref name="pageIndex"/>; -1 when the page is out of range.</summary>
    public static int SpreadOf(int pageIndex, int pageCount, bool coverAlone) =>
        (uint)pageIndex >= (uint)Math.Max(0, pageCount) ? -1 : coverAlone ? (pageIndex + 1) / 2 : pageIndex / 2;

    /// <summary>The pages of spread <paramref name="spreadIndex"/>.</summary>
    public static Spread Get(int spreadIndex, int pageCount, bool coverAlone)
    {
        if ((uint)spreadIndex >= (uint)Count(pageCount, coverAlone)) throw new ArgumentOutOfRangeException(nameof(spreadIndex));
        if (coverAlone && spreadIndex == 0) return new Spread(0, 1);
        var first = coverAlone ? spreadIndex * 2 - 1 : spreadIndex * 2;
        return new Spread(first, Math.Min(2, pageCount - first));
    }

    /// <summary>Every spread, in page order.</summary>
    public static IReadOnlyList<Spread> Build(int pageCount, bool coverAlone)
    {
        var spreads = new Spread[Count(pageCount, coverAlone)];
        for (var i = 0; i < spreads.Length; i++) spreads[i] = Get(i, pageCount, coverAlone);
        return spreads;
    }

    /// <summary>The first page of the spread <paramref name="delta"/> spreads away from the one holding
    /// <paramref name="pageIndex"/>; -1 when there is none.</summary>
    public static int StepFrom(int pageIndex, int delta, int pageCount, bool coverAlone)
    {
        var spread = SpreadOf(pageIndex, pageCount, coverAlone);
        if (spread < 0) return -1;
        var target = spread + delta;
        return (uint)target < (uint)Count(pageCount, coverAlone) ? Get(target, pageCount, coverAlone).First : -1;
    }

    /// <summary>The zoomable size of a spread (pages side by side: widths add up, the tallest page sets the height) and
    /// its fixed width (the gaps, which do not zoom).</summary>
    public static (double Width, double Height, double FixedWidth) Measure(IReadOnlyList<SpreadPage> pages, double gap)
    {
        double width = 0, height = 0;
        foreach (var page in pages)
        {
            width += page.ShownWidth;
            height = Math.Max(height, page.ShownHeight);
        }
        return (width, height, pages.Count > 1 ? gap * (pages.Count - 1) : 0);
    }

    /// <summary>
    /// Lays out pages already turned and zoomed (<paramref name="shown"/>: each page's on-screen width and height) side by
    /// side, <paramref name="gap"/> apart, each centred on the row's height, so pages of mixed sizes line up on their
    /// middles and never overlap. Returns the row's size and each page's slot, in order.
    /// </summary>
    public static (double Width, double Height, IReadOnlyList<SpreadSlot> Slots) Arrange(IReadOnlyList<(double Width, double Height)> shown, double gap)
    {
        var height = 0.0;
        foreach (var (_, h) in shown) height = Math.Max(height, Math.Max(0, h));
        var slots = new SpreadSlot[shown.Count];
        var x = 0.0;
        for (var i = 0; i < shown.Count; i++)
        {
            var (w, h) = (Math.Max(0, shown[i].Width), Math.Max(0, shown[i].Height));
            if (i > 0) x += gap;
            slots[i] = new SpreadSlot(x, (height - h) / 2, w, h);
            x += w;
        }
        return (x, height, slots);
    }
}
