using System.Globalization;
using System.IO;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>
/// A finished comparison as the comparison window shows it: the differences (changed, inserted, deleted pages) with their
/// captions and details in the user's language, page images on demand, and the PDF report. Holds the two compared
/// documents (read-only copies, never the open session) until the window closes.
/// </summary>
public sealed class VisualComparisonViewModel
{
    /// <summary>Resolution pages are shown at (lower for a page too large for the comparer's pixel budget).</summary>
    public const int ViewDpi = 150;

    private readonly IPdfVisualComparer _comparer;
    private readonly ILocalizer _loc;
    private readonly byte[] _older;
    private readonly byte[] _newer;
    private readonly VisualComparisonSummary _summary;
    private readonly Func<string, Func<Stream, Task>, CancellationToken, Task<OutputProtection>> _writeOutput;

    public VisualComparisonViewModel(IPdfVisualComparer comparer, ILocalizer localizer, byte[] older, byte[] newer, string olderName,
        string newerName, VisualComparisonSummary summary, IReadOnlyList<PageComparison> differences,
        Func<string, Func<Stream, Task>, CancellationToken, Task<OutputProtection>> writeOutput)
    {
        _comparer = comparer;
        _loc = localizer;
        _older = older;
        _newer = newer;
        _summary = summary;
        _writeOutput = writeOutput;
        OlderName = olderName;
        NewerName = newerName;
        Differences = differences;
    }

    public string OlderName { get; }
    public string NewerName { get; }

    /// <summary>Changed (size changes included), inserted, deleted and not compared pages, in alignment order.</summary>
    public IReadOnlyList<PageComparison> Differences { get; }

    public string Title => _loc.Format("Compare.Visual.Title", OlderName, NewerName);

    /// <summary>"3 changed · 1 inserted · …", the two files with their page counts, and (when any) how many pages could not
    /// be compared and how many were compared at a reduced resolution.</summary>
    public IReadOnlyList<string> SummaryLines =>
    [
        _loc.Format("Compare.Visual.Files", OlderName, _summary.OlderPages, NewerName, _summary.NewerPages),
        _loc.Format("Compare.Visual.Summary", _summary.Changed, _summary.Inserted, _summary.Deleted, _summary.SizeChanged, _summary.Identical),
        .. _summary.NotCompared > 0 ? [_loc.Format("Compare.Visual.NotCompared", _summary.NotCompared)] : Array.Empty<string>(),
        .. _summary.ReducedScale > 0 ? [_loc.Format("Compare.Visual.ReducedScale", _summary.ReducedScale)] : Array.Empty<string>(),
    ];

    public string OlderLabel => _loc["Compare.Older"];
    public string NewerLabel => _loc["Compare.Newer"];
    public string NotInOlder => _loc["Compare.NotInOlder"];
    public string NotInNewer => _loc["Compare.NotInNewer"];

    /// <summary>The report's suggested file name.</summary>
    public string ReportFileName => Path.GetFileNameWithoutExtension(NewerName) + "-" + _loc["Compare.Report.FileSuffix"] + ".pdf";

    /// <summary>One line naming a difference: what happened, to which pages, how much.</summary>
    public string Caption(PageComparison d)
    {
        var what = d.Kind switch
        {
            PageDiffKind.Inserted => _loc.Format("Compare.Row.Inserted", d.NewerIndex!.Value + 1),
            PageDiffKind.Deleted => _loc.Format("Compare.Row.Deleted", d.OlderIndex!.Value + 1),
            PageDiffKind.NotCompared => _loc.Format("Compare.Row.NotCompared", d.OlderIndex!.Value + 1, d.NewerIndex!.Value + 1),
            _ => _loc.Format(d.SizeChanged ? "Compare.Row.SizeChanged" : "Compare.Row.Changed", d.OlderIndex!.Value + 1, d.NewerIndex!.Value + 1),
        };
        if (d.Kind != PageDiffKind.Changed) return what;
        if (d.Regions.Count > 0)
            what += _loc.Format(d.Regions.Count == 1 ? "Compare.Row.AreaOne" : "Compare.Row.Areas", d.Regions.Count, (d.ChangedAreaRatio * 100).ToString(d.ChangedAreaRatio < 0.01 ? "0.##" : "0.#", CultureInfo.CurrentCulture));
        if (d.Text is { RemovedCount: > 0 } or { AddedCount: > 0 })
            what += _loc.Format("Compare.Row.Words", d.Text.RemovedCount, d.Text.AddedCount);
        return what;
    }

    /// <summary>The details of a difference, one line each: what could not be compared, size change, lowered resolution, text
    /// layer, removed and added words.</summary>
    public IReadOnlyList<string> Details(PageComparison d)
    {
        var lines = new List<string>();
        switch (d.Kind)
        {
            case PageDiffKind.Inserted: lines.Add(NotInOlder); return lines;
            case PageDiffKind.Deleted: lines.Add(NotInNewer); return lines;
        }
        if (d.SizeChanged && d.OlderSize is { } a && d.NewerSize is { } b)
            lines.Add(_loc.Format("Compare.Detail.Size", Points(a.Width), Points(a.Height), Points(b.Width), Points(b.Height)));
        if (d.Reason is { } reason) lines.Add(_loc["Compare.Detail.NotCompared." + reason]);
        if (d.ReducedScale)
            lines.Add(_loc.Format("Compare.Detail.ReducedScale", d.ComparedDpi.ToString(d.ComparedDpi < 10 ? "0.##" : "0", CultureInfo.CurrentCulture)));
        if (d.Text is { } text)
        {
            if (text.TextLayer == TextLayerState.OnlyOlder) lines.Add(_loc["Compare.Detail.TextOnlyOlder"]);
            if (text.TextLayer == TextLayerState.OnlyNewer) lines.Add(_loc["Compare.Detail.TextOnlyNewer"]);
            if (text.RemovedCount > 0) lines.Add(_loc.Format("Compare.Detail.Removed", text.RemovedCount, Words(text.Removed, text.RemovedCount)));
            if (text.AddedCount > 0) lines.Add(_loc.Format("Compare.Detail.Added", text.AddedCount, Words(text.Added, text.AddedCount)));
            if (text.IsEmpty) lines.Add(_loc["Compare.Detail.TextOrder"]); // changed, with no word added or removed
        }
        if (lines.Count == 0 && d.Regions.Count > 0) lines.Add(_loc["Compare.Detail.VisualOnly"]);
        return lines;

        static string Points(double v) => Math.Round(v).ToString(CultureInfo.CurrentCulture);
    }

    private string Words(IReadOnlyList<string> words, int count) =>
        string.Join(' ', words) + (count > words.Count ? " " + _loc.Format("Compare.Detail.More", count - words.Count) : "");

    /// <summary>Both pages of <paramref name="d"/> rendered for display, each on its own (null for a missing side, a page
    /// without a usable size, or one that can't be rendered: its details say why).</summary>
    public async Task<(RenderedPage? Older, RenderedPage? Newer)> RenderAsync(PageComparison d, CancellationToken ct)
    {
        var older = d.OlderIndex is { } i ? await RenderSideAsync(_older, i, d.OlderSize, ct) : null;
        var newer = d.NewerIndex is { } j ? await RenderSideAsync(_newer, j, d.NewerSize, ct) : null;
        return (older, newer);
    }

    private async Task<RenderedPage?> RenderSideAsync(byte[] pdf, int pageIndex, PdfPageSize? size, CancellationToken ct)
    {
        if (size is not { } s) return null;
        try
        {
            return await _comparer.RenderPageAsync(pdf, pageIndex, s, ViewDpi, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Writes the PDF report to <paramref name="path"/> (through a temporary file, with the inputs' Mark of the
    /// Web, and their open password when they had one); <paramref name="progress"/> gets the number of difference pages
    /// done. The answer is the status line for the saved report, saying how it is protected.</summary>
    public async Task<string> SaveReportAsync(string path, IProgress<int> progress, CancellationToken ct)
    {
        var text = new VisualCompareReportText(
            Title, SummaryLines, OlderLabel, NewerLabel, NotInOlder, NotInNewer, _loc["Compare.Report.More"], Caption, Details);
        var outcome = await _writeOutput(path, stream => _comparer.WriteReportAsync(_older, _newer, Differences, text, stream, progress, ct), ct);
        return OutputProtections.Notice(_loc, _loc.Format("Compare.Report.Saved", Path.GetFileName(path)), outcome);
    }

    /// <summary>Difference pages a report shows (the rest are only listed).</summary>
    public int ReportPages => Math.Min(Differences.Count, IPdfVisualComparer.MaxReportPages);
}
