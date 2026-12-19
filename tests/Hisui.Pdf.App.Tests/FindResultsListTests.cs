using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>
/// The find widget's results list: one row per match (page and a snippet with the match apart from its context), the
/// current match is the selected row, picking a row goes to its match, and the rows follow a new search or a replace.
/// </summary>
public class FindResultsListTests(UiSession ui)
{
    // ── Snippets ─────────────────────────────────────────────────────────────

    [Fact]
    public void Snippet_ShortText_KeepsAllOfIt_WithNoEllipsis()
    {
        const string Text = "the quick alpha jumps";
        var s = TextSnippet.Around(Text, 10, 15);
        Assert.Equal(("the quick ", "alpha", " jumps"), (s.Before, s.Match, s.After));
    }

    [Fact]
    public void Snippet_LongText_IsCutAtWordBoundaries_WithEllipses()
    {
        const string Text = "uno due tre quattro cinque sei sette alpha otto nove dieci undici dodici tredici";
        var start = Text.IndexOf("alpha", StringComparison.Ordinal);
        var s = TextSnippet.Around(Text, start, start + 5, before: 12, after: 14);

        Assert.Equal("alpha", s.Match);
        // 12 characters back land inside "cinque": that word is left out, the snippet starts at "sei".
        Assert.Equal("…sei sette ", s.Before);
        // 14 characters on land inside "dieci": left out too.
        Assert.Equal(" otto nove…", s.After);
    }

    [Fact]
    public void Snippet_AtTheEdgesOfTheText_HasNoContextThere()
    {
        const string Text = "alpha in mezzo alpha";
        Assert.Equal("", TextSnippet.Around(Text, 0, 5).Before);
        Assert.Equal("", TextSnippet.Around(Text, 15, 20).After);
    }

    [Fact]
    public void Snippet_WithOneLongWordAround_KeepsAPieceOfIt()
    {
        var text = new string('x', 100) + "alpha" + new string('y', 100);
        var s = TextSnippet.Around(text, 100, 105, before: 10, after: 10);
        Assert.Equal("…" + new string('x', 10), s.Before);
        Assert.Equal(new string('y', 10) + "…", s.After);
    }

    [Fact]
    public void Snippet_DefaultLengths_AreBounded()
    {
        var text = string.Join(' ', Enumerable.Repeat("parola", 200));
        var s = TextSnippet.Around(text, 700, 706);
        Assert.InRange(s.Before.Length, 1, TextSnippet.DefaultBefore + 1);
        Assert.InRange(s.After.Length, 1, TextSnippet.DefaultAfter + 1);
        Assert.StartsWith("…", s.Before);
        Assert.EndsWith("…", s.After);
    }

    [Fact]
    public void Row_IsOneLine_AndNumbersPagesFromOne()
    {
        var row = SearchResultRow.From(new TextSearchResult
        {
            MatchedText = "al\npha", PageIndex = 4, Boxes = [], ContextBefore = "prima\r\n", ContextAfter = " dopo",
        }, 7);
        Assert.Equal((7, 5, "prima ", "al pha", " dopo"), (row.Index, row.PageNumber, row.Before, row.Match, row.After));
        Assert.Equal("prima al pha dopo", row.Text);
    }

    // ── Documents ────────────────────────────────────────────────────────────

    /// <summary>One page per entry, each with the given lines of text (Helvetica, no font resolver needed).</summary>
    private static byte[] TextPdf(params string[][] pages)
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        void Obj(string body) { offsets.Add(sb.Length); sb.Append($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        // 1 catalog, 2 pages, 3 font, then a page and its content per entry.
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj($"<< /Type /Pages /Kids [{string.Join(' ', pages.Select((_, i) => $"{4 + i * 2} 0 R"))}] /Count {pages.Length} >>");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        for (var i = 0; i < pages.Length; i++)
        {
            var content = "BT /F1 10 Tf 40 810 Td " + string.Join(" ", pages[i].Select(l => $"({l}) Tj 0 -16 Td")) + " ET";
            Obj($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents {5 + i * 2} 0 R /Resources << /Font << /F1 3 0 R >> >> >>");
            Obj($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }
        var xref = sb.Length;
        sb.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:0000000000} 00000 n \n");
        sb.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    /// <summary>Two pages: "alpha" twice on the first and once on the second, "beta" once on the second.</summary>
    private static byte[] SmallPdf() => TextPdf(
        ["The quick brown fox says alpha to the lazy dog", "second alpha line here"],
        ["page two has beta and one alpha more"]);

    private const int LinesPerPage = 40, AlphasPerLine = 5, ManyPages = 3;

    /// <summary>Three pages with 200 "alpha" each: more rows than the list can show at once.</summary>
    private static byte[] ManyMatchesPdf() => TextPdf(Enumerable.Range(0, ManyPages)
        .Select(p => Enumerable.Range(0, LinesPerPage).Select(l => $"alpha one alpha two alpha three alpha p{p}l{l} alpha").ToArray())
        .ToArray());

    private static async Task<MainViewModel> OpenAsync(ServiceProvider services, TempFolder temp, byte[] pdf)
    {
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("find.pdf", pdf));
        Assert.True(vm.IsDocumentLoaded);
        return vm;
    }

    private static async Task SearchAsync(MainViewModel vm, string query)
    {
        vm.SearchQuery = query;
        await vm.SearchCommand.ExecuteAsync(null);
    }

    /// <summary>A text edit that "replaces" by handing back the document with its second "alpha" turned into "omega": the
    /// engine refuses a page whose font is not embedded, as the hand-made documents here have.</summary>
    private sealed class SwapSecondAlpha : IPdfTextEditService
    {
        public Task<byte[]> ReplaceWordAsync(byte[] pdf, int pageIndex, PdfRect wordBounds, string newText, double fontSizePoints,
            CancellationToken ct = default) => Task.FromResult(pdf);

        public Task<TextReplacementResult> ApplyReplacementsAsync(byte[] pdf, IReadOnlyList<TextReplacement> replacements,
            CancellationToken ct = default) =>
            Task.FromResult(new TextReplacementResult(TextPdf(
                ["The quick brown fox says alpha to the lazy dog", "second omega line here"],
                ["page two has beta and one alpha more"]), replacements.Count, []));
    }

    // ── Rows ─────────────────────────────────────────────────────────────────

    [Fact]
    public Task Search_FillsTheRows_WithPageAndSnippet() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var vm = await OpenAsync(services, temp, SmallPdf());
        try
        {
            Assert.Empty(vm.SearchResults);
            Assert.Equal(-1, vm.CurrentSearchResultIndex);

            await SearchAsync(vm, "alpha");

            Assert.Equal([1, 1, 2], vm.SearchResults.Select(r => r.PageNumber));
            Assert.Equal([0, 1, 2], vm.SearchResults.Select(r => r.Index));
            Assert.All(vm.SearchResults, r => Assert.Equal("alpha", r.Match));
            Assert.Equal(0, vm.CurrentSearchResultIndex);

            var first = vm.SearchResults[0];
            Assert.EndsWith("fox says ", first.Before);
            Assert.StartsWith(" to the lazy dog", first.After);
            var last = vm.SearchResults[2];
            Assert.EndsWith("and one ", last.Before);
            Assert.Equal(" more", last.After);

            // The list shows only when asked for and there is something to list.
            Assert.False(vm.ShowSearchResultsList);
            vm.IsSearchResultsVisible = true;
            Assert.True(vm.ShowSearchResultsList);
        }
        finally
        {
            vm.Close();
        }
    });

    [Fact]
    public Task Rows_FollowANewSearch_AReplace_AndClearWithTheSearch() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build(s => s.AddSingleton<IPdfTextEditService>(new SwapSecondAlpha()));
        using var temp = new TempFolder();
        var vm = await OpenAsync(services, temp, SmallPdf());
        try
        {
            vm.IsSearchResultsVisible = true;
            await SearchAsync(vm, "alpha");
            Assert.Equal(3, vm.SearchResults.Count);

            // A new search replaces the rows.
            await SearchAsync(vm, "beta");
            var beta = Assert.Single(vm.SearchResults);
            Assert.Equal((2, "beta"), (beta.PageNumber, beta.Match));
            Assert.Equal(0, vm.CurrentSearchResultIndex);

            // No results: no rows, and no list.
            await SearchAsync(vm, "omega");
            Assert.Empty(vm.SearchResults);
            Assert.Equal(-1, vm.CurrentSearchResultIndex);
            Assert.False(vm.ShowSearchResultsList);

            // Replacing the second match leaves the other two, and the row that took its place is the current one.
            await SearchAsync(vm, "alpha");
            vm.GoToSearchResult(1);
            vm.ReplaceText = "omega";
            await vm.ReplaceCommand.ExecuteAsync(null);
            Assert.Equal([1, 2], vm.SearchResults.Select(r => r.PageNumber));
            Assert.Equal(1, vm.CurrentSearchResultIndex);
            Assert.Equal(2, vm.SearchResults[1].PageNumber);

            // Closing the find widget clears the search and its rows.
            vm.CloseFindCommand.Execute(null);
            Assert.Empty(vm.SearchResults);
            Assert.Equal(-1, vm.CurrentSearchResultIndex);
        }
        finally
        {
            vm.Close();
        }
    });

    // ── The list in the view ─────────────────────────────────────────────────

    private static async Task<(Window Window, DocumentView View, MainViewModel Vm)> ShowAsync(ServiceProvider services, TempFolder temp, byte[] pdf, int pages)
    {
        var view = services.GetRequiredService<DocumentView>();
        var window = new Window { Width = 1200, Height = 900, Content = view };
        window.Show();
        var vm = (MainViewModel)view.DataContext!;
        await vm.OpenPathAsync(temp.Write("find.pdf", pdf));
        await Ui.WaitUntilAsync(() => vm.Pages.Count == pages, window, 30_000);
        return (window, view, vm);
    }

    private static int CurrentMarks(PageItemViewModel page) => page.SearchMarks.Count(m => m.IsCurrent);

    /// <summary>A press and release of the left button on the middle of row <paramref name="index"/> (scrolled into view first).</summary>
    private static void Click(Window window, ListBox list, int index)
    {
        list.ScrollIntoView(index);
        Ui.Settle(window);
        var row = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(index));
        var point = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Ui.Settle(window);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClickingARow_GoesToItsMatch_AndTheListFollowsTheCurrentMatch(bool continuous) => ui.RunAsync(async () =>
    {
        const int PerPage = LinesPerPage * AlphasPerLine, Total = PerPage * ManyPages;
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, view, vm) = await ShowAsync(services, temp, ManyMatchesPdf(), ManyPages);
        try
        {
            vm.IsContinuousView = continuous;
            Ui.Settle(window);
            Assert.Equal(continuous, vm.ShowContinuous);

            var list = Assert.IsType<ListBox>(view.FindControl<Control>("SearchResultsList"));
            vm.IsFindVisible = true;
            await SearchAsync(vm, "alpha");
            Ui.Settle(window);
            Assert.False(list.IsEffectivelyVisible); // not asked for yet

            Assert.IsType<Avalonia.Controls.Primitives.ToggleButton>(view.FindControl<Control>("SearchResultsToggle")).IsChecked = true;
            Ui.Settle(window);
            Assert.True(vm.IsSearchResultsVisible);
            Assert.True(list.IsEffectivelyVisible);
            Assert.Equal(Total, list.ItemCount);
            Assert.Equal(0, list.SelectedIndex);
            Assert.Same(vm.Pages[0], vm.SelectedPage);

            // Virtualized: only the rows in view exist.
            var realized = list.GetVisualDescendants().OfType<ListBoxItem>().Count();
            Assert.InRange(realized, 1, 60);

            // A row shows its page and the snippet, the match in bold between its context.
            var firstRow = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(0));
            var texts = firstRow.GetVisualDescendants().OfType<TextBlock>().ToList();
            Assert.Contains(texts, t => t.Text == "1");
            var snippet = Assert.Single(texts, t => t.Inlines is { Count: 3 });
            var runs = snippet.Inlines!.OfType<Avalonia.Controls.Documents.Run>().ToList();
            Assert.Equal(("", "alpha", Avalonia.Media.FontWeight.Bold), (runs[0].Text ?? "", runs[1].Text, runs[1].FontWeight));
            Assert.StartsWith(" one alpha two", runs[2].Text);

            // Clicking a row on the last page goes there and makes that match the current one.
            var target = PerPage * 2 + 7;
            Click(window, list, target);
            Assert.Equal(target, vm.CurrentSearchResultIndex);
            Assert.Equal(target, list.SelectedIndex);
            Assert.Same(vm.Pages[2], vm.SelectedPage);
            Assert.Equal(Localizer.Instance.Format("Search.Count", target + 1, Total), vm.SearchSummary);
            Assert.Equal([0, 0, 1], vm.Pages.Select(CurrentMarks));

            // Clicking the current row again, after moving to another page, goes back to its match.
            vm.SelectedPage = vm.Pages[0];
            Ui.Settle(window);
            Click(window, list, target);
            Assert.Same(vm.Pages[2], vm.SelectedPage);
            Assert.Equal(target, vm.CurrentSearchResultIndex);

            // Next / previous move the selection, and the list keeps the current row in view.
            vm.NextMatchCommand.Execute(null);
            Ui.Settle(window);
            Assert.Equal(target + 1, list.SelectedIndex);
            vm.GoToSearchResult(3);
            Ui.Settle(window);
            Assert.Equal(3, list.SelectedIndex);
            Assert.NotNull(list.ContainerFromIndex(3));
            Assert.Same(vm.Pages[0], vm.SelectedPage);
            Assert.Equal([1, 0, 0], vm.Pages.Select(CurrentMarks));

            // A new search refills the list and selects its first row.
            await SearchAsync(vm, "p1l5");
            Ui.Settle(window);
            Assert.Equal(1, list.ItemCount);
            Assert.Equal(0, list.SelectedIndex);
            Assert.Same(vm.Pages[1], vm.SelectedPage);

            // Nothing found: the list goes away, the toggle stays on for the next search.
            await SearchAsync(vm, "nowhere");
            Ui.Settle(window);
            Assert.False(list.IsEffectivelyVisible);
            Assert.True(vm.IsSearchResultsVisible);
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    [Fact]
    public Task TheList_IsLocalized_InItalianAndEnglish() => ui.RunAsync(async () =>
    {
        var before = Localizer.Instance.Language;
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, view, vm) = await ShowAsync(services, temp, SmallPdf(), 2);
        try
        {
            var list = Assert.IsType<ListBox>(view.FindControl<Control>("SearchResultsList"));
            var toggle = Assert.IsAssignableFrom<Control>(view.FindControl<Control>("SearchResultsToggle"));
            vm.IsFindVisible = true;
            vm.IsSearchResultsVisible = true;
            await SearchAsync(vm, "alpha");
            Ui.Settle(window);

            foreach (var (language, tip, title, page) in new[]
                     {
                         ("it", "Elenco dei risultati", "Risultati della ricerca", "pag."),
                         ("en", "Results list", "Search results", "p."),
                     })
            {
                Localizer.Instance.SetLanguage(language);
                Ui.Settle(window);
                Assert.Equal(tip, ToolTip.GetTip(toggle));
                Assert.Equal(title, Avalonia.Automation.AutomationProperties.GetName(list));
                var row = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(2));
                Assert.Equal([page, "2"], row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Inlines is not { Count: > 0 }).Select(t => t.Text));
            }
        }
        finally
        {
            Localizer.Instance.SetLanguage(before);
            vm.Close();
            window.Close();
        }
    });
}
