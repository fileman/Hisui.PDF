using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>#85: a comment added on selected text (or a captured area) asks for its text, quoting what it is on, and
/// lands as a note where it was asked.</summary>
public class AddCommentOnSelectionTests(UiSession ui)
{
    private static async Task<MainViewModel> OpenAsync(ServiceProvider services, TempFolder temp)
    {
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("doc.pdf", TestPdf.Create(1)));
        Assert.True(vm.IsDocumentLoaded);
        return vm;
    }

    private static async Task<IReadOnlyList<CommentItem>> CommentsAsync(MainViewModel vm)
    {
        vm.RibbonTab = RibbonTab.Comments;
        vm.IsToolPanelOpen = true;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (vm.CommentList.Count == 0 && watch.ElapsedMilliseconds < 10_000) await Task.Delay(20);
        return vm.CommentList;
    }

    [Fact]
    public Task TheNoteIsAddedWhereAsked_AndThePromptQuotesTheText() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = await OpenAsync(services, temp);
        try
        {
            string? title = null;
            vm.PromptTextAsync = (t, _, _) => { title = t; return Task.FromResult<string?>("check this"); };

            var added = await vm.AddCommentWithPromptAsync(vm.Pages[0], PdfRect.FromLTWH(0.6, 0.3, 0, 0), "the quoted\r\nwords");

            Assert.True(added);
            Assert.Equal("Comments.AddOn(the quoted words)", title);
            Assert.True(vm.HasUnsavedChanges);
            var note = Assert.Single(await CommentsAsync(vm)).Comment;
            Assert.Equal("Text", note.Subtype);
            Assert.Equal("check this", note.Text);
            Assert.Equal(0.6, note.Rect.Left, 2);
            Assert.Equal(0.3, note.Rect.Top, 2);
        }
        finally { vm.Close(); }
    });

    [Fact]
    public Task ALongQuote_IsShortenedInThePrompt() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = await OpenAsync(services, temp);
        try
        {
            string? title = null;
            vm.PromptTextAsync = (t, _, _) => { title = t; return Task.FromResult<string?>(null); };

            await vm.AddCommentWithPromptAsync(vm.Pages[0], PdfRect.FromLTWH(0.5, 0.5, 0, 0), new string('x', 200));

            Assert.NotNull(title);
            Assert.EndsWith("…)", title, StringComparison.Ordinal);
            Assert.True(title!.Length < 100);
        }
        finally { vm.Close(); }
    });

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public Task CancellingOrAnEmptyText_AddsNothing(string? answer) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = await OpenAsync(services, temp);
        try
        {
            vm.PromptTextAsync = (_, _, _) => Task.FromResult(answer);

            var added = await vm.AddCommentWithPromptAsync(vm.Pages[0], PdfRect.FromLTWH(0.5, 0.5, 0, 0), "words");

            Assert.False(added);
            Assert.False(vm.HasUnsavedChanges);
        }
        finally { vm.Close(); }
    });
}
