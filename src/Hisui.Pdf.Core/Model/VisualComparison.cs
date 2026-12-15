namespace Hisui.Pdf.Core.Model;

/// <summary>What happened to one page between the older and the newer version.</summary>
public enum PageDiffKind
{
    /// <summary>Matched, and nothing visible, no text and no size changed.</summary>
    Identical,

    /// <summary>Matched, but pixels, text or the page size differ.</summary>
    Changed,

    /// <summary>Only in the newer version.</summary>
    Inserted,

    /// <summary>Only in the older version.</summary>
    Deleted,

    /// <summary>Matched, but the pair could not be (fully) compared: see <see cref="PageComparison.Reason"/>. Never taken
    /// for "no difference".</summary>
    NotCompared,
}

/// <summary>Why a matched pair could not be compared (or, on a changed pair, what could not be compared).</summary>
public enum NotComparedReason
{
    /// <summary>A page has no usable size (not a number, or empty).</summary>
    InvalidSize,

    /// <summary>A page could not be loaded or rendered.</summary>
    RenderFailed,

    /// <summary>A page's text could not be read, so invisible text changes can't be ruled out.</summary>
    TextUnreadable,
}

/// <summary>Which pages of a matched pair carry a text layer (a scan has none): explains a page whose text "changed"
/// because one side was scanned or OCRed.</summary>
public enum TextLayerState
{
    Both,
    OnlyOlder,
    OnlyNewer,
    Neither,
}

/// <summary>
/// A changed area, in points (1/72 inch) from the top-left corner of the pair's union box (both pages anchored top-left,
/// as large as the larger of the two in each direction), y downward. The same rectangle applies to both pages.
/// </summary>
public readonly record struct DiffRegion(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;
}

/// <summary>Words removed from (only in the older page) and added to (only in the newer page) a matched pair, in reading
/// order. The lists are capped; the counts are not.</summary>
public sealed record PageTextDiff(IReadOnlyList<string> Removed, IReadOnlyList<string> Added, int RemovedCount, int AddedCount,
    TextLayerState TextLayer)
{
    /// <summary>No word added or removed and both or neither page has text. On a pair's <see cref="PageComparison.Text"/>
    /// the text still changed: word order, places or characters outside the words.</summary>
    public bool IsEmpty => RemovedCount == 0 && AddedCount == 0 && TextLayer is TextLayerState.Both or TextLayerState.Neither;
}

/// <summary>
/// One step of a comparison: a matched pair (<see cref="OlderIndex"/> and <see cref="NewerIndex"/> both set), an
/// inserted page (newer only) or a deleted page (older only). Page indices are zero-based.
/// </summary>
public sealed record PageComparison(int? OlderIndex, int? NewerIndex, PageDiffKind Kind)
{
    public PdfPageSize? OlderSize { get; init; }
    public PdfPageSize? NewerSize { get; init; }

    /// <summary>The two pages differ in size by a whole point or more (the comparison ran on their union box).</summary>
    public bool SizeChanged { get; init; }

    /// <summary>Changed areas of a matched pair (merged, at most <see cref="Abstractions.IPdfVisualComparer.MaxRegions"/>).</summary>
    public IReadOnlyList<DiffRegion> Regions { get; init; } = [];

    /// <summary>Share of the union box that changed (0..1), measured on the comparison grid.</summary>
    public double ChangedAreaRatio { get; init; }

    /// <summary>Resolution the pair was compared at (below <see cref="Abstractions.IPdfVisualComparer.CompareDpi"/> for a
    /// page too large for the pixel budget, where small changes may go unseen); 0 when not rendered.</summary>
    public double ComparedDpi { get; init; }

    /// <summary>Rendered below <see cref="Abstractions.IPdfVisualComparer.CompareDpi"/> to fit the pixel budget (whatever
    /// the outcome): small changes may not show, so it is reported even on an identical pair.</summary>
    public bool ReducedScale => IsReduced(ComparedDpi);

    internal static bool IsReduced(double comparedDpi) => comparedDpi > 0 && comparedDpi < Abstractions.IPdfVisualComparer.CompareDpi - 0.5;

    /// <summary>Set on <see cref="PageDiffKind.NotCompared"/>; on a changed pair, a part that could not be compared.</summary>
    public NotComparedReason? Reason { get; init; }

    /// <summary>Text changes of a matched pair whose text differs; null when the text is the same.</summary>
    public PageTextDiff? Text { get; init; }

    public bool IsDifference => Kind != PageDiffKind.Identical;
}

/// <summary>The stage a comparison is in: reading every page's signature, then comparing the aligned pages.</summary>
public enum VisualComparePhase
{
    Reading,
    Comparing,
}

/// <summary>Progress of a comparison: <paramref name="Done"/> of <paramref name="Total"/> in <paramref name="Phase"/>.</summary>
public readonly record struct VisualCompareProgress(VisualComparePhase Phase, int Done, int Total);

/// <summary>Counts of a comparison, filled page by page as the results stream in.</summary>
public sealed class VisualComparisonSummary
{
    public int Identical { get; private set; }
    public int Changed { get; private set; }
    public int Inserted { get; private set; }
    public int Deleted { get; private set; }

    /// <summary>Matched pairs that could not be compared (counted as differences: never reported as "no difference").</summary>
    public int NotCompared { get; private set; }

    /// <summary>Pairs compared at a reduced resolution (<see cref="PageComparison.ReducedScale"/>), identical ones included.</summary>
    public int ReducedScale { get; private set; }

    /// <summary>Changed pairs whose page size changed (also counted in <see cref="Changed"/>).</summary>
    public int SizeChanged { get; private set; }

    public int OlderPages { get; private set; }
    public int NewerPages { get; private set; }

    public int Differences => Changed + Inserted + Deleted + NotCompared;

    public void Add(PageComparison page)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.OlderIndex is not null) OlderPages++;
        if (page.NewerIndex is not null) NewerPages++;
        if (page.ReducedScale) ReducedScale++;
        switch (page.Kind)
        {
            case PageDiffKind.Identical: Identical++; break;
            case PageDiffKind.Changed: Changed++; if (page.SizeChanged) SizeChanged++; break;
            case PageDiffKind.Inserted: Inserted++; break;
            case PageDiffKind.Deleted: Deleted++; break;
            case PageDiffKind.NotCompared: NotCompared++; break;
        }
    }
}

/// <summary>
/// The words of a comparison report, in the user's language (Core stays UI-agnostic). <see cref="Caption"/> names a
/// difference (summary list and page heading); <see cref="Details"/> gives its text lines (word changes, size change).
/// <see cref="MoreNotShown"/> is a format with {0} = differences listed but not shown page by page.
/// </summary>
public sealed record VisualCompareReportText(
    string Title,
    IReadOnlyList<string> SummaryLines,
    string OlderLabel,
    string NewerLabel,
    string NotInOlder,
    string NotInNewer,
    string MoreNotShown,
    Func<PageComparison, string> Caption,
    Func<PageComparison, IReadOnlyList<string>> Details);
