using System.IO;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.IO;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>What the compare dialog starts from: the open document's name (offered as the newer version).</summary>
public sealed record ComparePrompt(string OpenDocumentName);

/// <summary>How the result is shown: pages side by side in their own window, or text differences marked on the open
/// document (the earlier text comparison).</summary>
public enum CompareMode
{
    Visual,
    TextMarks,
}

/// <summary>The compare dialog's answer: the older file, the newer file (null = the open document) and the mode.</summary>
public sealed record CompareChoice(string OlderPath, string? NewerPath, CompareMode Mode);

/// <summary>
/// "Compare documents": an older and a newer version (by default the open document) aligned page by page, the changed,
/// inserted and deleted pages shown side by side with the changed areas highlighted, and a PDF report. Read-only: the
/// open document and its session are never changed; the comparison runs off the UI thread and can be cancelled.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Set by the view: the compare dialog (null = cancelled).</summary>
    public Func<ComparePrompt, Task<CompareChoice?>>? PromptCompareAsync { get; set; }

    /// <summary>Set by the view: shows a comparison result until the user closes it.</summary>
    public Func<VisualComparisonViewModel, Task>? ShowVisualComparisonAsync { get; set; }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task CompareAsync()
    {
        if (_session is not { } session || PromptCompareAsync is null) return;
        var choice = await PromptCompareAsync(new ComparePrompt(SaveAsName));
        if (choice is null || !ReferenceEquals(_session, session)) return;
        if (choice.Mode == CompareMode.TextMarks && choice.NewerPath is null) await CompareTextAsync(choice.OlderPath);
        else await CompareVisuallyAsync(session, choice);
    }

    private async Task CompareVisuallyAsync(PdfDocumentSession session, CompareChoice choice)
    {
        byte[]? older = null, newer = null;
        int? olderZone = null, newerZone = null;
        var differences = new List<PageComparison>();
        var summary = new VisualComparisonSummary();
        var openZone = MostRestrictiveSourceZone(); // UI thread: the table changes there
        var openFiles = DocumentFilePasswords(); // likewise
        SourcePassword? olderPassword = null;
        IReadOnlyList<SourcePassword?> newerFiles = openFiles;
        var newerName = choice.NewerPath is { } newerPath ? Path.GetFileName(newerPath) : SaveAsName;
        var completed = false;
        try
        {
            await RunBusyAsync(_loc["Compare.Running"], async ct =>
            {
                var read = await ReadAndDecryptAsync(choice.OlderPath, ct);
                if (read is null) { StatusMessage = _loc["Compare.PasswordMissing"]; return; }
                (older, olderZone, olderPassword) = (read.Value.Bytes, read.Value.Zone, read.Value.Password);
                if (choice.NewerPath is { } path)
                {
                    read = await ReadAndDecryptAsync(path, ct);
                    if (read is null) { StatusMessage = _loc["Compare.PasswordMissing"]; return; }
                    (newer, newerZone, newerFiles) = (read.Value.Bytes, read.Value.Zone, [read.Value.Password]);
                }
                else
                {
                    // The document as it would be saved (crops applied, as a file's crop box is when it renders).
                    newer = await _pageService.BuildFromSessionAsync(session, ct);
                    newerZone = openZone;
                }

                var progress = new Progress<VisualCompareProgress>(p =>
                {
                    if (IsBusy) StatusMessage = _loc.Format(p.Phase == VisualComparePhase.Reading ? "Compare.Reading" : "Compare.Comparing", p.Done, p.Total);
                });
                await foreach (var page in _visualComparer.CompareAsync(older, newer, progress, ct))
                {
                    summary.Add(page);
                    if (page.IsDifference) differences.Add(page);
                }
                completed = true;
            });
            if (!completed || older is null || newer is null) return;
            if (differences.Count == 0)
            {
                // Pages compared at a reduced resolution are named: "no differences" holds only for changes large enough to show.
                StatusMessage = summary.ReducedScale > 0
                    ? _loc.Format("Compare.NoDifferencesReducedScale", summary.OlderPages, summary.NewerPages, summary.ReducedScale)
                    : _loc.Format("Compare.NoDifferences", summary.OlderPages, summary.NewerPages);
                return;
            }
            // Pages that could not be compared count as differences: never "no differences found".
            StatusMessage = summary.NotCompared > 0
                ? _loc.Format("Compare.FoundNotCompared", summary.Differences, summary.NotCompared)
                : _loc.Format("Compare.Found", summary.Differences);
            if (ShowVisualComparisonAsync is null) return;

            // A report carries what its inputs came with: the most restrictive Mark of the Web of both, and the open password
            // of both when it is one (held by the comparison window until it closes; see OutputPassword.Of otherwise).
            var zone = ZoneIdentifier.MostRestrictive([olderZone, newerZone]);
            var password = OutputPassword.Of([olderPassword, .. newerFiles]);
            var view = new VisualComparisonViewModel(_visualComparer, _loc, older, newer, Path.GetFileName(choice.OlderPath), newerName,
                summary, differences, (path, write, ct) => WriteOutputAsync(path, zone, password, OutputKind.Pdf, write, ct));
            await ShowVisualComparisonAsync(view);
        }
        finally
        {
            // The comparison's own copies; a buffer the open document uses (its unchanged file) stays open.
            var mine = new HashSet<byte[]>(OpenBuffers(), ReferenceEqualityComparer.Instance);
            ReleaseBuffers(new[] { older, newer }.OfType<byte[]>().Where(b => !mine.Contains(b)).ToList());
        }
    }
}
