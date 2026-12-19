using System.IO;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>How a document is split into files.</summary>
public enum SplitMode { SinglePages, Ranges, EveryN, Bookmarks, MaxSize }

/// <summary>What the split dialog starts from: the document's page count and how many top-level bookmarks open one of
/// its pages (0: that mode is not offered).</summary>
public sealed record SplitPrompt(int PageCount, int BookmarkCount);

/// <summary>The split dialog's answer: the mode and what it needs (<see cref="Ranges"/> for <see cref="SplitMode.Ranges"/>,
/// <see cref="PagesPerFile"/> for <see cref="SplitMode.EveryN"/>, <see cref="MaxBytes"/> for <see cref="SplitMode.MaxSize"/>).</summary>
public sealed record SplitChoice(SplitMode Mode, IReadOnlyList<PageSpan>? Ranges = null, int PagesPerFile = 1, long MaxBytes = 0)
{
    /// <summary>The smallest size limit accepted (an empty one-page PDF is already several hundred bytes).</summary>
    public const double MinMegabytes = 0.01;

    /// <summary>
    /// The choice for what the dialog holds, or null with the key of the message to show (and its argument) when the
    /// input for the chosen mode is not usable: ranges that do not parse for <paramref name="prompt"/>'s page count, a
    /// page count per file below 1, a document without bookmarks, a size below <see cref="MinMegabytes"/>.
    /// </summary>
    public static SplitChoice? Create(SplitMode mode, SplitPrompt prompt, string? rangesText, int pagesPerFile, double megabytes,
        out string? errorKey)
    {
        errorKey = null;
        switch (mode)
        {
            case SplitMode.Ranges:
                if (SplitPlan.ParseRanges(rangesText, prompt.PageCount) is { } ranges) return new SplitChoice(mode, ranges);
                errorKey = "Split.BadRanges";
                return null;
            case SplitMode.EveryN:
                if (pagesPerFile >= 1) return new SplitChoice(mode, PagesPerFile: pagesPerFile);
                errorKey = "Split.BadPagesPerFile";
                return null;
            case SplitMode.Bookmarks:
                if (prompt.BookmarkCount > 0) return new SplitChoice(mode);
                errorKey = "Split.NoBookmarks";
                return null;
            case SplitMode.MaxSize:
                if (megabytes >= MinMegabytes && !double.IsInfinity(megabytes)) return new SplitChoice(mode, MaxBytes: (long)(megabytes * 1024 * 1024));
                errorKey = "Split.BadMaxSize";
                return null;
            default:
                return new SplitChoice(SplitMode.SinglePages);
        }
    }
}

/// <summary>
/// Split: the document as it is now (pages deleted, moved and rotated as shown) written as several PDFs into a folder
/// the user picks — one per page, per typed range, every N pages, per top-level bookmark, or as many pages as fit a
/// size. The names come from <see cref="SplitPlan"/>; a file already there with the same name is replaced.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Set by the view: the split dialog (null = cancelled).</summary>
    public Func<SplitPrompt, Task<SplitChoice?>>? PromptSplitAsync { get; set; }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private async Task SplitAsync()
    {
        if (!HasDocument || _session is not { } session || PromptSplitAsync is null) return;

        var pageCount = Pages.Count;
        var bookmarks = await TopLevelBookmarksAsync(session);
        var choice = await PromptSplitAsync(new SplitPrompt(pageCount, bookmarks.Count));
        if (choice is null || !ReferenceEquals(_session, session)) return;
        if (choice.Mode == SplitMode.Bookmarks && bookmarks.Count == 0)
        {
            StatusMessage = _loc["Split.NoBookmarks"];
            return;
        }

        var folder = await _dialogs.PickFolderAsync();
        if (folder is null) return;

        var zone = MostRestrictiveSourceZone();
        var password = DocumentOutputPassword();
        await RunBusyAsync(_loc["Status.Splitting"], async ct =>
        {
            var leftOut = new LeftOutContentReport();
            var current = await _pageService.BuildFromSessionAsync(_session!, ct, leftOut);
            IReadOnlyList<byte[]> files;
            IReadOnlyList<string> names;
            var oversize = 0;
            switch (choice.Mode)
            {
                case SplitMode.Ranges:
                    var ranges = choice.Ranges ?? [];
                    files = await _pageService.SplitRangesAsync(current, ranges, ct, leftOut);
                    names = SplitPlan.FileNames(ranges, pageCount);
                    break;
                case SplitMode.Bookmarks:
                    var parts = SplitPlan.ByBookmarks(bookmarks, pageCount);
                    files = await _pageService.SplitRangesAsync(current, parts.Select(p => p.Pages).ToList(), ct, leftOut);
                    names = SplitPlan.BookmarkFileNames(parts, pageCount);
                    break;
                case SplitMode.MaxSize:
                    var chunks = await _pageService.SplitByMaxSizeAsync(current, choice.MaxBytes, ct, leftOut);
                    files = chunks.Select(c => c.Pdf).ToList();
                    names = SplitPlan.FileNames(chunks.Select(c => c.Pages).ToList(), pageCount);
                    oversize = chunks.Count(c => c.Pdf.LongLength > choice.MaxBytes);
                    break;
                default:
                    var perFile = choice.Mode == SplitMode.EveryN ? Math.Max(1, choice.PagesPerFile) : 1;
                    files = await _pageService.SplitEveryAsync(current, perFile, ct, leftOut);
                    names = SplitPlan.FileNames(SplitPlan.Every(files.Count == 0 ? 0 : pageCount, perFile), pageCount);
                    break;
            }

            var outcome = OutputProtection.AsBefore;
            for (var i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                outcome = await WriteOutputAsync(Path.Combine(folder, names[i]), zone, password, OutputKind.Pdf, files[i], ct);
            }
            var status = oversize > 0
                ? _loc.Format("Status.SplitOversize", files.Count, folder, oversize)
                : _loc.Format("Status.Split", files.Count, folder);
            StatusMessage = LeftOutNotice(OutputProtections.Notice(_loc, status, outcome), leftOut);
        });
    }

    /// <summary>The top-level bookmarks of the document's sources that open a page still in the document, by the page's
    /// place in it now (sources in the order their first page appears). Empty when there are none, or the outline can't
    /// be read.</summary>
    private async Task<IReadOnlyList<SplitBookmark>> TopLevelBookmarksAsync(PdfDocumentSession session)
    {
        var place = new Dictionary<(int Source, int Page), int>();
        for (var i = 0; i < Pages.Count; i++) place.TryAdd((Pages[i].SourceDocumentId, Pages[i].SourcePageIndex), i);
        var found = new List<SplitBookmark>();
        try
        {
            foreach (var id in Pages.Select(p => p.SourceDocumentId).Distinct().ToList())
                foreach (var bookmark in await _navigation.ReadOutlineAsync(session.GetSource(id)))
                    if (place.TryGetValue((id, bookmark.PageIndex), out var index))
                        found.Add(new SplitBookmark(bookmark.Title, index));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning($"Hisui.Pdf: outline not read for the split ({ex.GetType().Name}).");
            return [];
        }
        return found;
    }
}
