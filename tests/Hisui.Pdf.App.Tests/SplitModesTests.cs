using System.Text.Json;
using Avalonia.Platform;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>The Split command: each mode writes its files, named as announced, into the chosen folder.</summary>
public class SplitModesTests(UiSession ui)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Result(string[] Files, string? Status, int[] PageCounts);

    private async Task<Result> RunAsync(byte[] pdf, SplitChoice? choice, Func<IPdfNavigationService, byte[], Task<byte[]>>? prepare = null, bool pickFolder = true)
    {
        Result? result = null;
        await ui.RunAsync(async () =>
        {
            using var temp = new TempFolder();
            var folder = Path.Combine(temp.Path, "parts");
            Directory.CreateDirectory(folder);
            var dialogs = new Mock<IFileDialogService>();
            dialogs.Setup(d => d.PickFolderAsync()).ReturnsAsync(pickFolder ? folder : null);
            using var services = TestHost.Build(s =>
            {
                s.AddSingleton(dialogs.Object);
                s.AddSingleton<ILocalizer>(new KeyLocalizer());
            });
            if (prepare is not null) pdf = await prepare(services.GetRequiredService<IPdfNavigationService>(), pdf);
            var vm = services.GetRequiredService<MainViewModel>();
            await vm.OpenPathAsync(temp.Write("in.pdf", pdf));
            try
            {
                SplitPrompt? shown = null;
                vm.PromptSplitAsync = prompt =>
                {
                    shown = prompt;
                    return Task.FromResult(choice);
                };
                await vm.SplitCommand.ExecuteAsync(null);
                Assert.NotNull(shown);
                var files = Directory.GetFiles(folder).Order().ToArray();
                var pages = services.GetRequiredService<IPdfPageService>();
                var counts = new List<int>();
                foreach (var file in files) counts.Add(await pages.GetPageCountAsync(await File.ReadAllBytesAsync(file, Ct), Ct));
                result = new Result(files.Select(Path.GetFileName).ToArray()!, vm.StatusMessage, [.. counts]);
            }
            finally { vm.Close(); }
        });
        return result!;
    }

    [Fact]
    public async Task OneFilePerPage_IsStillThere()
    {
        var r = await RunAsync(TestPdf.Create(3), new SplitChoice(SplitMode.SinglePages));

        Assert.Equal(["pagina-001.pdf", "pagina-002.pdf", "pagina-003.pdf"], r.Files);
        Assert.StartsWith("Status.Split(3|", r.Status);
    }

    [Fact]
    public async Task ByRanges_WritesOneFilePerRange()
    {
        var r = await RunAsync(TestPdf.Create(10), new SplitChoice(SplitMode.Ranges, SplitPlan.ParseRanges("1-3, 4-10", 10)));

        Assert.Equal(["pagine-001-003.pdf", "pagine-004-010.pdf"], r.Files);
        Assert.Equal(new[] { 3, 7 }, r.PageCounts);
        Assert.StartsWith("Status.Split(2|", r.Status);
    }

    [Fact]
    public async Task EveryN_WritesChunksOfN_TheLastShorter()
    {
        var r = await RunAsync(TestPdf.Create(7), new SplitChoice(SplitMode.EveryN, PagesPerFile: 3));

        Assert.Equal(["pagine-001-003.pdf", "pagine-004-006.pdf", "pagine-007.pdf"], r.Files);
        Assert.Equal(new[] { 3, 3, 1 }, r.PageCounts);
    }

    [Fact]
    public async Task ByBookmarks_WritesOneFilePerTopLevelBookmark_NamedByTitle()
    {
        var r = await RunAsync(TestPdf.Create(6), new SplitChoice(SplitMode.Bookmarks),
            (nav, pdf) => nav.WriteOutlineAsync(pdf,
            [
                new PdfBookmark("Introduzione", 0, [new PdfBookmark("Sotto", 1)]),
                new PdfBookmark("Capitolo 1", 2),
                new PdfBookmark("Capitolo 2", 5),
            ], Ct));

        Assert.Equal(["01-Introduzione.pdf", "02-Capitolo 1.pdf", "03-Capitolo 2.pdf"], r.Files);
        Assert.Equal(new[] { 2, 3, 1 }, r.PageCounts);
    }

    [Fact]
    public async Task ByBookmarks_TheDialogIsToldHowManyBookmarksTheDocumentHas()
    {
        SplitPrompt? prompt = null;
        await ui.RunAsync(async () =>
        {
            using var temp = new TempFolder();
            using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
            var pdf = await services.GetRequiredService<IPdfNavigationService>()
                .WriteOutlineAsync(TestPdf.Create(4), [new PdfBookmark("A", 0), new PdfBookmark("B", 2)], Ct);
            var vm = services.GetRequiredService<MainViewModel>();
            await vm.OpenPathAsync(temp.Write("in.pdf", pdf));
            try
            {
                vm.PromptSplitAsync = p => { prompt = p; return Task.FromResult<SplitChoice?>(null); };
                await vm.SplitCommand.ExecuteAsync(null);
            }
            finally { vm.Close(); }
        });

        Assert.Equal(new SplitPrompt(4, 2), prompt);
    }

    [Fact]
    public async Task ByBookmarks_ADocumentWithoutBookmarks_WritesNothingAndSaysSo()
    {
        var r = await RunAsync(TestPdf.Create(4), new SplitChoice(SplitMode.Bookmarks));

        Assert.Empty(r.Files);
        Assert.Equal("Split.NoBookmarks", r.Status);
    }

    [Fact]
    public async Task ByMaxSize_WritesFilesWithinTheLimit()
    {
        var pdf = TestPdf.Create(12);
        var pages = new PdfPageServiceProbe();
        var limit = await pages.LimitForSeveralFilesAsync(pdf);

        var r = await RunAsync(pdf, new SplitChoice(SplitMode.MaxSize, MaxBytes: limit));

        Assert.True(r.Files.Length > 1);
        Assert.Equal(12, r.PageCounts.Sum());
        Assert.StartsWith("Status.Split(" + r.Files.Length + "|", r.Status);
        Assert.StartsWith("pagine-001-", r.Files[0]);
    }

    [Fact]
    public async Task ByMaxSize_APageOverTheLimit_IsReportedAsOversize()
    {
        var r = await RunAsync(TestPdf.Create(2), new SplitChoice(SplitMode.MaxSize, MaxBytes: 1));

        Assert.Equal(["pagina-001.pdf", "pagina-002.pdf"], r.Files);
        Assert.StartsWith("Status.SplitOversize(2|", r.Status);
        Assert.EndsWith("|2)", r.Status);
    }

    [Fact]
    public async Task ACancelledDialogOrFolder_WritesNothing()
    {
        var dialogCancelled = await RunAsync(TestPdf.Create(3), null);
        var folderCancelled = await RunAsync(TestPdf.Create(3), new SplitChoice(SplitMode.SinglePages), pickFolder: false);

        Assert.Empty(dialogCancelled.Files);
        Assert.Empty(folderCancelled.Files);
    }

    // ── What the dialog accepts ──────────────────────────────────────────────

    [Theory]
    [InlineData("", "Split.BadRanges")]
    [InlineData("abc", "Split.BadRanges")]
    [InlineData("0-3", "Split.BadRanges")]
    [InlineData("1-11", "Split.BadRanges")]
    [InlineData("3-", "Split.BadRanges")]
    public void Choice_BadRanges_IsRefused(string text, string key)
    {
        Assert.Null(SplitChoice.Create(SplitMode.Ranges, new SplitPrompt(10, 0), text, 2, 5, out var error));
        Assert.Equal(key, error);
    }

    [Fact]
    public void Choice_OtherModesCheckTheirOwnInput()
    {
        var prompt = new SplitPrompt(10, 0);

        Assert.Null(SplitChoice.Create(SplitMode.EveryN, prompt, null, 0, 5, out var every));
        Assert.Equal("Split.BadPagesPerFile", every);
        Assert.Null(SplitChoice.Create(SplitMode.Bookmarks, prompt, null, 2, 5, out var bookmarks));
        Assert.Equal("Split.NoBookmarks", bookmarks);
        Assert.Null(SplitChoice.Create(SplitMode.MaxSize, prompt, null, 2, 0, out var size));
        Assert.Equal("Split.BadMaxSize", size);

        Assert.Equal(3 * 1024 * 1024, SplitChoice.Create(SplitMode.MaxSize, prompt, null, 2, 3, out _)!.MaxBytes);
        Assert.Equal(4, SplitChoice.Create(SplitMode.EveryN, prompt, null, 4, 5, out _)!.PagesPerFile);
        Assert.NotNull(SplitChoice.Create(SplitMode.Bookmarks, prompt with { BookmarkCount = 1 }, null, 2, 5, out _));
        Assert.Equal(SplitMode.SinglePages, SplitChoice.Create(SplitMode.SinglePages, prompt, "garbage", 0, 0, out _)!.Mode);
    }

    /// <summary>Every text of the dialog is in both shipped dictionaries (Italian is the main language).</summary>
    [Fact]
    public Task TheTexts_AreInBothDictionaries() => ui.RunAsync(() =>
    {
        string[] keys =
        [
            "Split.Title", "Split.Intro", "Split.SinglePages", "Split.Ranges", "Split.RangesHint", "Split.EveryN", "Split.PagesPerFile",
            "Split.Bookmarks", "Split.BookmarksNone", "Split.MaxSize", "Split.MaxSizeMb", "Split.MaxSizeHint", "Split.Names",
            "Split.BadRanges", "Split.BadPagesPerFile", "Split.BadMaxSize", "Split.NoBookmarks", "Status.Split", "Status.SplitOversize",
            "Status.Splitting", "Cmd.Split", "Cmd.Split.Tooltip",
        ];
        foreach (var language in new[] { "en", "it" })
        {
            using var stream = AssetLoader.Open(new Uri($"avares://Hisui.Pdf.App/Assets/i18n/{language}.json"));
            var dictionary = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
            foreach (var key in keys) Assert.True(dictionary.TryGetValue(key, out var text) && text.Length > 0, $"{key} missing from {language}.json");
        }
        return Task.CompletedTask;
    });

    /// <summary>Size of the document as the page service writes it whole.</summary>
    private sealed class PdfPageServiceProbe
    {
        /// <summary>A limit one page fits in and the whole document does not.</summary>
        public async Task<long> LimitForSeveralFilesAsync(byte[] pdf)
        {
            using var services = TestHost.Build();
            var pages = services.GetRequiredService<IPdfPageService>();
            var count = await pages.GetPageCountAsync(pdf, Ct);
            var whole = (await pages.SplitEveryAsync(pdf, count, Ct))[0].LongLength;
            var one = (await pages.SplitEveryAsync(pdf, 1, Ct)).Max(f => f.LongLength);
            return (whole + one) / 2;
        }
    }
}
