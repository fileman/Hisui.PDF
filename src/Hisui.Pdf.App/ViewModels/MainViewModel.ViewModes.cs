using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.App.Imaging;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>A search match on one page, normalized over the page's unturned render.</summary>
public sealed record SearchMark(PdfRect Box, bool IsCurrent);

/// <summary>One row of the continuous two-page view: one or two pages side by side.</summary>
public sealed class SpreadRow(IReadOnlyList<PageItemViewModel> pages)
{
    public IReadOnlyList<PageItemViewModel> Pages { get; } = pages;
}

/// <summary>
/// View modes: two-page spread (single and continuous), full-screen reading (the window hides the chrome), presentation
/// (one page fit to a black screen, read-only) and page display colours. Spread, cover, fit and colours persist in the
/// settings; full screen and presentation never come back at startup.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Screen pixels between the pages of a spread and between the pages (or rows) of the stack; not zoomed.</summary>
    public const double PageGap = 12;

    // ── Two-page spread ──────────────────────────────────────────────────────

    /// <summary>Two pages side by side, in single-page and continuous view alike.</summary>
    [ObservableProperty] private bool _isSpreadView;

    /// <summary>The first page (the cover) stands alone in the two-page view.</summary>
    [ObservableProperty] private bool _isCoverAlone = true;

    /// <summary>The continuous two-page view's rows (empty unless <see cref="IsSpreadView"/>).</summary>
    [ObservableProperty] private IReadOnlyList<SpreadRow> _spreadRows = Array.Empty<SpreadRow>();

    /// <summary>The pages of the selected page's spread (empty unless <see cref="IsSpreadView"/>).</summary>
    [ObservableProperty] private IReadOnlyList<PageItemViewModel> _currentSpreadPages = Array.Empty<PageItemViewModel>();

    /// <summary>Pages show two by two now. A tool needs the single-page overlay and presentation shows one page, so both
    /// take over, as they do from continuous view.</summary>
    public bool ShowSpread => IsSpreadView && !IsAnnotationActive && !IsObjectEditMode && !IsPresenting;

    /// <summary>The single-spread view (two pages, no scrolling stack) is on screen.</summary>
    public bool ShowSpreadPage => IsDocumentLoaded && !ShowContinuous && ShowSpread;

    /// <summary>Pages on screen get their renders as items (<see cref="PageItemViewModel.Preview"/>), not through
    /// <see cref="PreviewImage"/>: the continuous stack and the single-spread view.</summary>
    private bool UsesPageStack => ShowContinuousPages || ShowSpreadPage;

    /// <summary>What the continuous stack lists: the pages, or the two-page rows.</summary>
    public System.Collections.IEnumerable StackItems => IsSpreadView ? SpreadRows : Pages;

    partial void OnIsSpreadViewChanged(bool value)
    {
        _settings.Settings.TwoPageSpread = value;
        _settings.Save();
        RebuildSpreadRows();
        OnViewModeChanged(); // re-fits: fit now measures the spread (or the page again)
    }

    partial void OnIsCoverAloneChanged(bool value)
    {
        _settings.Settings.SpreadCoverAlone = value;
        _settings.Save();
        RebuildSpreadRows();
        UpdateCurrentSpread();
        RaisePageNavigationChanged();
        RefitForViewMode();
    }

    partial void OnSpreadRowsChanged(IReadOnlyList<SpreadRow> value) => OnPropertyChanged(nameof(StackItems));

    partial void OnCurrentSpreadPagesChanged(IReadOnlyList<PageItemViewModel> value) => LoadSpreadPreviews();

    [RelayCommand] private void ToggleSpread() => IsSpreadView = !IsSpreadView;

    [RelayCommand] private void ToggleCoverAlone() => IsCoverAlone = !IsCoverAlone;

    [RelayCommand] private void ToggleContinuous() => IsContinuousView = !IsContinuousView;

    /// <summary>Everything that decides which page view shows changed (spread, continuous, tool, presentation).</summary>
    private void OnViewModeChanged()
    {
        OnPropertyChanged(nameof(ShowContinuous));
        OnPropertyChanged(nameof(ShowContinuousPages));
        OnPropertyChanged(nameof(ShowSinglePage));
        OnPropertyChanged(nameof(ShowSpread));
        OnPropertyChanged(nameof(ShowSpreadPage));
        OnPropertyChanged(nameof(StackItems));
        UpdateCurrentSpread();
        RaisePageNavigationChanged(); // previous / next move by spread or by page
        LoadSpreadPreviews();
        RefitForViewMode(); // a fit in force follows what is shown now (a single page after a fitted spread, and back)
    }

    private bool _spreadRowsQueued;

    /// <summary>
    /// The pages changed: drop the rows at once (they hold the old page items) and rebuild them once after the burst
    /// (a document rebuild adds its pages one by one; rebuilding the rows on each add would cost the square of the pages).
    /// </summary>
    private void OnPagesChangedForSpreads()
    {
        if (!IsSpreadView) return;
        if (SpreadRows.Count > 0) SpreadRows = Array.Empty<SpreadRow>();
        if (_spreadRowsQueued) return;
        _spreadRowsQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _spreadRowsQueued = false;
            if (_closed) return;
            RebuildSpreadRows();
            UpdateCurrentSpread();
        }, DispatcherPriority.Normal);
    }

    private void RebuildSpreadRows()
    {
        if (!IsSpreadView || Pages.Count == 0)
        {
            SpreadRows = Array.Empty<SpreadRow>();
            return;
        }
        var spreads = SpreadLayout.Build(Pages.Count, IsCoverAlone);
        var rows = new List<SpreadRow>(spreads.Count);
        foreach (var spread in spreads) rows.Add(new SpreadRow(PagesOf(spread)));
        SpreadRows = rows;
    }

    private IReadOnlyList<PageItemViewModel> PagesOf(Spread spread) =>
        spread.Count == 1 ? [Pages[spread.First]] : [Pages[spread.First], Pages[spread.Last]];

    /// <summary>The pages of <paramref name="page"/>'s spread (empty when it is not in the document).</summary>
    private IReadOnlyList<PageItemViewModel> SpreadPagesOf(PageItemViewModel? page)
    {
        if (page is null) return [];
        var spread = SpreadLayout.SpreadOf(Pages.IndexOf(page), Pages.Count, IsCoverAlone);
        return spread < 0 ? [] : PagesOf(SpreadLayout.Get(spread, Pages.Count, IsCoverAlone));
    }

    /// <summary>Keeps <see cref="CurrentSpreadPages"/> on the selected page's spread; unchanged (no re-layout) while the
    /// selection moves within it.</summary>
    private void UpdateCurrentSpread()
    {
        var pages = IsSpreadView ? SpreadPagesOf(SelectedPage) : [];
        if (!pages.SequenceEqual(CurrentSpreadPages)) CurrentSpreadPages = pages;
    }

    /// <summary>Single-spread view: renders the spread's pages (shared cache, one at a time) and lets the previews of pages
    /// away from it go, as the continuous stack does around its viewport.</summary>
    private void LoadSpreadPreviews()
    {
        if (!ShowSpreadPage || CurrentSpreadPages.Count == 0) return;
        TrimPagePreviews(CurrentSpreadPages);
        foreach (var page in CurrentSpreadPages) EnsurePagePreview(page);
    }

    /// <summary>Called by the view when a render was replaced (an edit re-rendered a page of the spread).</summary>
    public void RefreshSpreadPreviews() => LoadSpreadPreviews();

    /// <summary>Selects <paramref name="page"/> when the user clicks it in a two-page view (so tools and page commands
    /// act on the page clicked), without scrolling the stack.</summary>
    public void SelectClickedPage(PageItemViewModel page)
    {
        if (!ReferenceEquals(page, SelectedPage) && Pages.Contains(page)) SelectedPage = page;
    }

    // Stack helpers for the view: an item of the continuous stack is a page, or a row of the two-page view.

    public int StackCount => IsSpreadView ? SpreadRows.Count : Pages.Count;

    public int StackIndexOf(PageItemViewModel page)
    {
        var index = Pages.IndexOf(page);
        if (!IsSpreadView) return index;
        var row = SpreadLayout.SpreadOf(index, Pages.Count, IsCoverAlone);
        return row < SpreadRows.Count ? row : -1; // rows not rebuilt yet after a change
    }

    public IReadOnlyList<PageItemViewModel> StackPagesAt(int index) =>
        IsSpreadView
            ? (uint)index < (uint)SpreadRows.Count ? SpreadRows[index].Pages : []
            : (uint)index < (uint)Pages.Count ? [Pages[index]] : [];

    private int StepSpread(int delta) => SpreadLayout.StepFrom(SelectedIndex, delta, Pages.Count, IsCoverAlone);

    private IReadOnlyList<SpreadPage> SpreadGeometry(IReadOnlyList<PageItemViewModel> pages) =>
        pages.Select(p => new SpreadPage(p.BaseSize.Width, p.BaseSize.Height, p.RotationAngle)).ToList();

    // ── Search marks on the stacked pages ────────────────────────────────────

    private readonly HashSet<PageItemViewModel> _markedPages = [];
    private int? _searchMarksSignature;

    /// <summary>Puts the search matches on every page they are on (continuous and two-page views draw them per page).</summary>
    private void UpdateSearchMarks()
    {
        // Called on every selection change and preview resize: rebuild only when the matches, the current one, or the
        // pages they are on (and their turns) changed.
        var signature = new HashCode();
        signature.Add(_results);
        signature.Add(_currentMatch);
        foreach (var result in _results)
            if ((uint)result.PageIndex < (uint)Pages.Count)
            {
                signature.Add(Pages[result.PageIndex]);
                signature.Add(Pages[result.PageIndex].RotationAngle);
            }
        var hash = signature.ToHashCode();
        if (hash == _searchMarksSignature && (_results.Count > 0 || _markedPages.Count == 0)) return;
        _searchMarksSignature = hash;

        var current = (uint)_currentMatch < (uint)_results.Count ? _results[_currentMatch] : null;
        var marks = new Dictionary<PageItemViewModel, List<SearchMark>>();
        foreach (var result in _results)
        {
            if ((uint)result.PageIndex >= (uint)Pages.Count) continue;
            var page = Pages[result.PageIndex];
            if (!marks.TryGetValue(page, out var list)) marks[page] = list = [];
            // Matches come from the rotation-baked document; the layer turns with the page, so undo that turn.
            var turns = ((int)page.RotationAngle % 360 + 360) % 360;
            foreach (var box in result.Boxes) list.Add(new SearchMark(box.RotateClockwise(360 - turns), ReferenceEquals(result, current)));
        }
        foreach (var page in _markedPages)
            if (!marks.ContainsKey(page)) page.SearchMarks = [];
        _markedPages.Clear();
        foreach (var (page, list) in marks)
        {
            page.SearchMarks = list;
            _markedPages.Add(page);
        }
    }

    // ── Full screen ──────────────────────────────────────────────────────────

    /// <summary>Set by the window: it is in full-screen reading or presentation, so the ribbon, rail and side panels hide.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChrome))]
    private bool _isFullScreen;

    public bool ShowChrome => !IsFullScreen;

    /// <summary>Asks the window holding this tab to enter or leave full-screen reading.</summary>
    public event Action? FullScreenToggleRequested;

    [RelayCommand] private void ToggleFullScreen() => FullScreenToggleRequested?.Invoke();

    // ── Presentation ─────────────────────────────────────────────────────────

    /// <summary>One page fit to a black full screen. Read-only: no tool, no pending box, no editing shortcuts.</summary>
    [ObservableProperty] private bool _isPresenting;

    partial void OnIsPresentingChanged(bool value) => OnViewModeChanged();

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private void StartPresentation()
    {
        if (IsPresenting || IsBusy || SelectedPage is null) return;
        // A pending box or an armed tool is work in progress: finish or cancel it first rather than lose it.
        if (Pending is not null || IsAnnotationActive)
        {
            StatusMessage = _loc["Presentation.Blocked"];
            return;
        }
        _ = FlushFieldEditAsync(); // field text being typed is kept, not lost behind the black screen
        IsPresenting = true;
    }

    [RelayCommand] private void StopPresentation() => IsPresenting = false;

    /// <summary>Presentation: the page <paramref name="delta"/> pages away (clamped to the document).</summary>
    public void PresentationStep(int delta)
    {
        if (Pages.Count > 0) GoToPage(Math.Clamp(SelectedIndex + delta, 0, Pages.Count - 1));
    }

    public void PresentationJump(bool toEnd) => GoToPage(toEnd ? Pages.Count - 1 : 0);

    // ── Page display colours ─────────────────────────────────────────────────

    private static bool _pageColorsLoaded;

    /// <summary>Set by the view: asks for the custom paper and ink colours (null = cancelled).</summary>
    public Func<Rgb, Rgb, Task<(Rgb Paper, Rgb Ink)?>>? PromptPageColorsAsync { get; set; }

    /// <summary>The page colours in the settings (check marks in the menus).</summary>
    public PageColorMode CurrentPageColors => ParsePageColors(_settings.Settings.PageColors);

    private static PageColorMode ParsePageColors(string? value) =>
        Enum.TryParse<PageColorMode>(value, ignoreCase: true, out var mode) && Enum.IsDefined(mode) ? mode : PageColorMode.Off;

    private static (Rgb Paper, Rgb Ink) CustomColors(AppSettings s) =>
        (Rgb.TryParse(s.CustomPaperColor, out var paper) ? paper : PageColorRecipe.DefaultCustomPaper,
         Rgb.TryParse(s.CustomInkColor, out var ink) ? ink : PageColorRecipe.DefaultCustomInk);

    /// <summary>Once per process: the page colours saved last time (the state is shared by every window).</summary>
    private void LoadPageColors()
    {
        if (_pageColorsLoaded) return;
        _pageColorsLoaded = true;
        var (paper, ink) = CustomColors(_settings.Settings);
        PageDisplayColors.Apply(CurrentPageColors, paper, ink);
    }

    [RelayCommand]
    private void SetPageColors(string? mode) => ApplyPageColors(ParsePageColors(mode));

    /// <summary>Off → night → sepia → custom → off (keyboard).</summary>
    [RelayCommand]
    private void CyclePageColors() => ApplyPageColors((PageColorMode)(((int)CurrentPageColors + 1) % 4));

    [RelayCommand]
    private async Task ChooseCustomPageColorsAsync()
    {
        if (PromptPageColorsAsync is null) return;
        var (paper, ink) = CustomColors(_settings.Settings);
        if (await PromptPageColorsAsync(paper, ink) is not { } chosen) return;
        _settings.Settings.CustomPaperColor = chosen.Paper.ToHex();
        _settings.Settings.CustomInkColor = chosen.Ink.ToHex();
        ApplyPageColors(PageColorMode.Custom);
    }

    private void ApplyPageColors(PageColorMode mode)
    {
        _settings.Settings.PageColors = mode.ToString();
        _settings.Save();
        var (paper, ink) = CustomColors(_settings.Settings);
        PageDisplayColors.Apply(mode, paper, ink);
        OnPropertyChanged(nameof(CurrentPageColors));
    }
}
