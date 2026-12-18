using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>Document comparison and find-and-redact by pattern.</summary>
public partial class MainViewModel
{
    /// <summary>Set by the view: shows a long read-only report (title, text).</summary>
    public Func<string, string, Task>? ShowReportAsync { get; set; }

    /// <summary>Shows a report (title, text) with a notice under it and a command beside Close (notice, command text);
    /// true when the user chose the command.</summary>
    public Func<string, string, string, string, Task<bool>>? ShowReportWithActionAsync { get; set; }

    /// <summary>Set by the view: picks redaction patterns (built-in keys and/or a custom regex); null = cancelled.</summary>
    public Func<Task<IReadOnlyList<Regex>?>>? PromptRedactionPatternsAsync { get; set; }

    /// <summary>Compares the open document's text with the PDF at <paramref name="path"/> and marks the differences on the
    /// open document (navigate with F3 / Shift+F3); the "text marks" mode of <see cref="CompareAsync"/>.</summary>
    private async Task CompareTextAsync(string path)
    {
        if (_session is null) return;

        DocumentComparison? result = null;
        await RunBusyAsync(_loc["Compare.Running"], async ct =>
        {
            // Uncropped, as the preview shows the pages: the marks land where the preview draws them.
            var current = await _pageService.BuildUncroppedAsync(_session, ct);
            var other = await ReadAndDecryptAsync(path, ct);
            if (other is null) return;
            result = await _compare.CompareAsync(current, other.Value.Bytes, ct);
        });
        if (result is null) return;
        if (result.IsIdentical) { StatusMessage = _loc["Compare.Identical"]; return; }

        ShowMarks(result.Marks, _loc.Format("Compare.Summary", result.Pages.Count));
        if (ShowReportAsync is null) return;
        var report = new StringBuilder(_loc.Format("Compare.ReportHeader", Path.GetFileName(path))).AppendLine().AppendLine();
        foreach (var page in result.Pages)
        {
            report.AppendLine(_loc.Format("Compare.Page", page.PageIndex + 1) + (page.InOriginal ? "" : " " + _loc["Compare.OnlyRevised"])
                                                                              + (page.InRevised ? "" : " " + _loc["Compare.OnlyOriginal"]));
            if (page.Removed.Length > 0) report.Append("  − ").AppendLine(page.Removed);
            if (page.Added.Length > 0) report.Append("  + ").AppendLine(page.Added);
            report.AppendLine();
        }
        await ShowReportAsync(_loc["Compare.Title"], report.ToString());
    }

    /// <summary>Finds identifiers (tax codes, IBANs, e-mails…) or a custom pattern and, after a preview, redacts them.</summary>
    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task RedactPatternsAsync()
    {
        if (_session is null || PromptRedactionPatternsAsync is null || await PromptRedactionPatternsAsync() is not { Count: > 0 } patterns) return;

        // Preview on the document as shown, then redact each source (whose own coordinates the redaction needs).
        var preview = new List<TextSearchResult>();
        var outside = OutsideTextMatches.None; // matches where the redaction does not reach (#83): told, not redacted
        // A preview that was refused (a page tree read apart), failed or was cancelled found nothing: the status
        // bar keeps saying why, never "no matches".
        if (!await RunBusyAsync(_loc["Redact.Searching"], async ct =>
            {
                var current = await _pageService.BuildUncroppedAsync(_session, ct); // uncropped, as the preview shows it
                foreach (var p in patterns) preview.AddRange(await _textExtractor.SearchPatternAsync(current, p, ct));
                outside = await FindOutsidePageTextAsync(_session, patterns, ct);
            })) return;
        var elsewhere = OutsideNotice(outside);
        if (preview.Count == 0)
        {
            StatusMessage = _loc["Redact.NoneFound"];
            // Nothing on the pages, but found where this tool does not reach: said, so "no matches" is not taken for "clean".
            if (elsewhere.Length > 0 && ChooseAsync is not null)
                await ChooseAsync(_loc["Redact.NoneFoundOnPages"] + "\n\n" + elsewhere, [_loc["Dialog.Ok"]]);
            return;
        }
        ShowMarks(preview.OrderBy(r => r.PageIndex).ToList(), _loc.Format("Redact.Found", preview.Count));
        var confirm = _loc.Format("Redact.Confirm", preview.Count, preview.Select(r => r.PageIndex).Distinct().Count());
        if (elsewhere.Length > 0) confirm += "\n\n" + elsewhere;
        if (ChooseAsync is null || await ChooseAsync(confirm, [_loc["Dialog.Cancel"], _loc["Redact.Apply"]]) != 1) return;

        // The matches redacted are the ones each source's own search finds, which can differ
        // from the preview's (a source read apart). Counted as the preview counts them: once per page shown.
        var shown = _session.Pages.GroupBy(p => (p.SourceDocumentId, p.SourcePageIndex)).ToDictionary(g => g.Key, g => g.Count());
        var redacted = 0;
        int? left = null; // matches of the patterns still in the document after the redaction; null: not searched
        var images = new Dictionary<int, HashSet<int>>(); // by source: its pages made images (their crops moved onto them)
        var kept = await EditAllSourcesAsync(_loc["Redact.Applying"], async (id, src, ct) =>
        {
            var regions = new List<(int, PdfRect)>();
            foreach (var p in patterns)
                foreach (var hit in await _textExtractor.SearchPatternAsync(src, p, ct))
                {
                    regions.AddRange(hit.Boxes.Select(b => (hit.PageIndex, Inflate(b))));
                    if (hit.Boxes.Count > 0) redacted += shown.GetValueOrDefault((id, hit.PageIndex));
                }
            if (regions.Count == 0) return src;
            var made = images[id] = [];
            return await _redaction.RedactAsync(src, regions, 300, ct, made);
        }, imagePages: images, after: async ct =>
        {
            // The counts can agree while a match shown is still there (another one redacted in
            // its place): the document as now shown is searched again as the preview was, in the same busy operation.
            var current = await _pageService.BuildUncroppedAsync(_session, ct);
            var found = 0;
            foreach (var p in patterns) found += (await _textExtractor.SearchPatternAsync(current, p, ct)).Count;
            left = found;
        });
        InvalidateSearch();
        // Refused, failed, cancelled or overtaken: nothing was redacted, and the status bar keeps saying why
        // (as Search.cs ReplaceAllAsync). Only a redaction kept in the document is told done.
        // Not searched again (cancelled or failed after the redaction was kept): the status bar says why, never
        // "done".
        if (!kept || left is not { } remaining) return;
        // Told as many as were redacted; none, or fewer than the preview showed, said plainly. Done only
        // when no match is left.
        var gone = Math.Min(redacted, preview.Count - Math.Min(remaining, preview.Count));
        StatusMessage = remaining == 0 ? _loc.Format("Redact.Done", preview.Count)
            : gone <= 0 ? _loc["Redact.NothingRedacted"]
            : _loc.Format("Redact.Partial", gone, preview.Count);

        static PdfRect Inflate(PdfRect r) => new(Math.Max(0, r.Left - 0.002), Math.Max(0, r.Top - 0.002), Math.Min(1, r.Right + 0.002), Math.Min(1, r.Bottom + 0.002));
    }

    /// <summary>Matches of <paramref name="patterns"/> in each source's comments, field values, link addresses and attached
    /// files (#83). A source that cannot be read that way adds nothing (logged).</summary>
    private async Task<OutsideTextMatches> FindOutsidePageTextAsync(PdfDocumentSession session, IReadOnlyList<System.Text.RegularExpressions.Regex> patterns, CancellationToken ct)
    {
        var total = OutsideTextMatches.None;
        foreach (var id in session.SourceIds.ToList())
        {
            try { total += await PatternsOutsidePageText.FindAsync(session.GetSource(id), patterns, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(_log, ex, "Searching outside the page text failed for a source");
            }
        }
        return total;
    }

    /// <summary>"Also found, not redacted: …" for the places that hold matches; empty when there are none.</summary>
    private string OutsideNotice(OutsideTextMatches m)
    {
        if (m.Total == 0) return "";
        var parts = new List<string>();
        if (m.Comments > 0) parts.Add(_loc.Format("Redact.Outside.Comments", m.Comments));
        if (m.FieldValues > 0) parts.Add(_loc.Format("Redact.Outside.Fields", m.FieldValues));
        if (m.Links > 0) parts.Add(_loc.Format("Redact.Outside.Links", m.Links));
        if (m.Attachments > 0) parts.Add(_loc.Format("Redact.Outside.Attachments", m.Attachments));
        return _loc.Format("Redact.Outside", string.Join(", ", parts));
    }
}
