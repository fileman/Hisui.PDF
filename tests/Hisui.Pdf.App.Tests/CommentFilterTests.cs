using System.Text;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>The comments panel's filters (author, type, pages), its orders and the summary of what it shows.</summary>
public class CommentQueryTests
{
    private sealed record Row(int Page, PdfComment Comment);

    private static Row C(int page, string text, string? author = null, string subtype = "Text", DateTime? modified = null, int? replyTo = null, int index = 0) =>
        new(page, new PdfComment
        {
            PageIndex = page - 1, AnnotIndex = index, Subtype = subtype, Rect = PdfRect.FromLTWH(0, 0, 0, 0),
            Text = text, Author = author, Modified = modified, InReplyTo = replyTo,
        });

    private static readonly Row[] Sample =
    [
        C(1, "note by anna", "Anna", "Text", new DateTime(2026, 3, 1, 9, 0, 0)),
        C(1, "reply by bruno", "Bruno", "Text", new DateTime(2026, 3, 5, 9, 0, 0), replyTo: 0, index: 1),
        C(2, "highlight by bruno", "Bruno", "Highlight", new DateTime(2026, 1, 10, 9, 0, 0)),
        C(4, "undated, unsigned", null, "Square"),
        C(5, "highlight by anna", "anna", "Highlight", new DateTime(2026, 2, 1, 9, 0, 0)),
    ];

    private static string[] Shown(CommentFilter filter, CommentSort sort = CommentSort.Page) =>
        CommentQuery.Apply(Sample, r => r.Page, r => r.Comment, filter, sort).Select(r => r.Comment.Text).ToArray();

    [Fact]
    public void NoFilter_ShowsEverything_InPageOrderWithThreadsTogether()
    {
        Assert.True(CommentFilter.None.IsEmpty);
        Assert.Equal(Sample.Select(r => r.Comment.Text), Shown(CommentFilter.None));
    }

    [Fact]
    public void ByAuthor_IsExact_AndTheEmptyAuthorMeansUnsigned()
    {
        Assert.Equal(["reply by bruno", "highlight by bruno"], Shown(new CommentFilter(Author: "Bruno")));
        Assert.Equal(["note by anna"], Shown(new CommentFilter(Author: "Anna")));
        Assert.Equal(["undated, unsigned"], Shown(new CommentFilter(Author: "")));
    }

    [Fact]
    public void ByType_ShowsThatSubtypeOnly() =>
        Assert.Equal(["highlight by bruno", "highlight by anna"], Shown(new CommentFilter(Subtype: "Highlight")));

    [Fact]
    public void ByPages_ShowsTheCommentsOfThosePages()
    {
        Assert.True(CommentQuery.TryParsePages("1, 4-5", 5, out var pages));
        Assert.Equal(["note by anna", "reply by bruno", "undated, unsigned", "highlight by anna"], Shown(new CommentFilter(Pages: pages)));
    }

    [Fact]
    public void FiltersCombine()
    {
        Assert.True(CommentQuery.TryParsePages("2-5", 5, out var pages));
        var filter = new CommentFilter("Bruno", "Highlight", pages);
        Assert.False(filter.IsEmpty);
        Assert.Equal(["highlight by bruno"], Shown(filter));
        Assert.Empty(Shown(filter with { Subtype = "Square" }));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("2", true)]
    [InlineData("3-1", true)]
    [InlineData("6", false)]      // past the last page
    [InlineData("0", false)]
    [InlineData("two", false)]
    [InlineData("1-", false)]
    public void PageRange_IsCheckedAgainstTheDocument(string? text, bool valid)
    {
        Assert.Equal(valid, CommentQuery.TryParsePages(text, 5, out var pages));
        Assert.Equal(valid && !string.IsNullOrWhiteSpace(text), pages is not null); // empty = no filter
    }

    [Fact]
    public void ByDate_IsNewestFirst_WithUndatedLast() =>
        Assert.Equal(["reply by bruno", "note by anna", "highlight by anna", "highlight by bruno", "undated, unsigned"],
            Shown(CommentFilter.None, CommentSort.Date));

    [Fact]
    public void ByAuthor_IgnoresCase_KeepsPageOrderWithinAnAuthor_AndPutsUnsignedLast() =>
        Assert.Equal(["note by anna", "highlight by anna", "reply by bruno", "highlight by bruno", "undated, unsigned"],
            Shown(CommentFilter.None, CommentSort.Author));

    [Fact]
    public void ByPage_OrdersAListThatIsNotInPageOrder()
    {
        var shuffled = new[] { Sample[4], Sample[0], Sample[2], Sample[1] };
        Assert.Equal(["note by anna", "reply by bruno", "highlight by bruno", "highlight by anna"],
            CommentQuery.Apply(shuffled, r => r.Page, r => r.Comment, CommentFilter.None, CommentSort.Page).Select(r => r.Comment.Text));
    }

    [Fact]
    public void SortingAppliesToTheFilteredComments() =>
        Assert.Equal(["highlight by anna", "highlight by bruno"], Shown(new CommentFilter(Subtype: "Highlight"), CommentSort.Date));

    private static readonly CommentSummaryLabels Labels = new("Page", "Type", "Author", "Date", "Text");

    private static readonly CommentSummaryRow[] Rows =
    [
        new(1, "Note", "Anna", new DateTime(2026, 3, 1, 9, 5, 0), "plain"),
        new(2, "Highlight", null, null, "says \"hi\", twice\r\non two lines"),
        new(12, "Note", "=Eve", new DateTime(2026, 12, 31, 23, 59, 0), "=HYPERLINK(\"http://x\")"),
    ];

    [Fact]
    public void Csv_HasAHeaderAndOneQuotedRecordPerComment() =>
        Assert.Equal(
            "Page,Type,Author,Date,Text\r\n" +
            "1,Note,Anna,2026-03-01 09:05,plain\r\n" +
            "2,Highlight,,,\"says \"\"hi\"\", twice\r\non two lines\"\r\n" +
            "12,Note,'=Eve,2026-12-31 23:59,\"'=HYPERLINK(\"\"http://x\"\")\"\r\n", // a formula is written as text
            CommentQuery.ToCsv(Rows, Labels));

    [Fact]
    public void Csv_WithAnotherSeparator_QuotesThatSeparatorInstead() =>
        Assert.Equal(
            "Page;Type;Author;Date;Text\r\n" +
            "1;Note;Anna;2026-03-01 09:05;a, b\r\n" +
            "1;Note;Anna;;\"a; b\"\r\n",
            CommentQuery.ToCsv([Rows[0] with { Text = "a, b" }, Rows[0] with { Text = "a; b", Date = null }], Labels, ";"));

    [Fact]
    public void Text_ListsEachCommentUnderItsHeading() =>
        Assert.Equal(
            "Comments of doc.pdf\r\n" +
            "2 of 3 comments\r\n" +
            "\r\n" +
            "Page 1 · Note · Anna · 2026-03-01 09:05\r\n" +
            "plain\r\n" +
            "\r\n" +
            "Page 2 · Highlight · —\r\n" +
            "says \"hi\", twice\r\non two lines\r\n",
            CommentQuery.ToText(Rows.Take(2), Labels, "Comments of doc.pdf", "2 of 3 comments"));
}

/// <summary>The same through the view model and the panel: the list follows the filters, tells how many it shows,
/// and its export writes what is shown.</summary>
public class CommentFilterPanelTests(UiSession ui)
{
    private static async Task<MainViewModel> OpenWithCommentsAsync(ServiceProvider services, TempFolder temp)
    {
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("doc.pdf", TestPdf.Create(3)));
        Assert.True(vm.IsDocumentLoaded);
        await vm.AddCommentAsync(vm.Pages[0], PdfRect.FromLTWH(0.2, 0.2, 0, 0), "on the first page");
        await vm.AddCommentAsync(vm.Pages[2], PdfRect.FromLTWH(0.2, 0.2, 0, 0), "third, with \"quotes\"");
        var watch = System.Diagnostics.Stopwatch.StartNew(); // the list is read after the edit settles
        while ((vm.CommentList.Count < 2 || vm.VisibleComments.Count < 2) && watch.ElapsedMilliseconds < 10_000) await Task.Delay(20);
        Assert.Equal(2, vm.CommentList.Count);
        return vm;
    }

    private static string[] Texts(MainViewModel vm) => vm.VisibleComments.Select(c => c.Comment.Text).ToArray();

    [Fact]
    public Task TheListFollowsTheFilters_CountsWhatItShows_AndClearsInOneGo() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = await OpenWithCommentsAsync(services, temp);
        try
        {
            Assert.Equal(["on the first page", "third, with \"quotes\""], Texts(vm));
            Assert.Equal("Comments.Count(2|2)", vm.CommentCountText);
            Assert.False(vm.HasCommentFilters);
            Assert.False(vm.ClearCommentFiltersCommand.CanExecute(null));
            // The choices: "all" first, then what the document has.
            Assert.Equal([null, Environment.UserName], vm.CommentAuthorOptions.Select(o => o.Value));
            Assert.Equal(["Comments.Filter.AllTypes", "Comments.Type.Text"], vm.CommentTypeOptions.Select(o => o.Label));
            Assert.Null(vm.SelectedCommentAuthor?.Value);

            vm.CommentPageFilter = "2-3";
            Assert.Equal(["third, with \"quotes\""], Texts(vm));
            Assert.Equal("Comments.Count(1|2)", vm.CommentCountText);
            Assert.True(vm.HasCommentFilters);
            Assert.False(vm.IsCommentFilterResultEmpty);

            vm.CommentPageFilter = "2";
            Assert.Empty(vm.VisibleComments);
            Assert.True(vm.IsCommentFilterResultEmpty);
            Assert.False(vm.ExportCommentsCommand.CanExecute(null));

            vm.CommentPageFilter = "7"; // not a page of the document: said, and not applied
            Assert.True(vm.IsCommentPageFilterInvalid);
            Assert.Equal(2, vm.VisibleComments.Count);

            vm.CommentPageFilter = "1";
            vm.SelectedCommentAuthor = vm.CommentAuthorOptions[1];
            vm.SelectedCommentType = vm.CommentTypeOptions[1];
            Assert.Equal(["on the first page"], Texts(vm));

            vm.ClearCommentFiltersCommand.Execute(null);
            Assert.Equal(2, vm.VisibleComments.Count);
            Assert.Equal("", vm.CommentPageFilter);
            Assert.Null(vm.SelectedCommentAuthor?.Value);
            Assert.Null(vm.SelectedCommentType?.Value);
            Assert.False(vm.HasCommentFilters);
        }
        finally { vm.Close(); }
    });

    /// <summary>Two edits in a row start two reads of the comments; the first one's (one comment) may end after the
    /// second's (two). The list keeps the newer read: here the older one is held back until the newer is shown.</summary>
    [Fact]
    public Task AnOlderReadThatEndsLater_DoesNotReplaceTheNewerList() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var olderReadEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = System.Reflection.DispatchProxy.Create<IPdfCommentService, HoldingComments>();
        ((HoldingComments)(object)slow).Set(real.GetRequiredService<IPdfCommentService>(), async read =>
        {
            var comments = await read;
            if (comments.Count != 1) return comments;
            await held.Task; // the read of the document with its first comment only
            olderReadEnded.TrySetResult();
            return comments;
        });
        using var services = TestHost.Build(s => s.AddSingleton(slow));
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("doc.pdf", TestPdf.Create(3)));
        try
        {
            await vm.AddCommentAsync(vm.Pages[0], PdfRect.FromLTWH(0.2, 0.2, 0, 0), "first");
            await vm.AddCommentAsync(vm.Pages[2], PdfRect.FromLTWH(0.2, 0.2, 0, 0), "second");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (vm.CommentList.Count < 2 && watch.ElapsedMilliseconds < 10_000) await Task.Delay(20);
            Assert.Equal(2, vm.CommentList.Count);

            held.SetResult();
            await olderReadEnded.Task.WaitAsync(TimeSpan.FromSeconds(10));
            for (var i = 0; i < 10; i++) await Task.Delay(20); // its continuation on the UI thread has run
            Assert.Equal(["first", "second"], vm.CommentList.Select(c => c.Comment.Text));
        }
        finally { held.TrySetResult(); vm.Close(); }
    });

    [Fact]
    public Task ACommentHiddenByAFilter_IsShownWhenItsIconIsClicked() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = await OpenWithCommentsAsync(services, temp);
        try
        {
            vm.CommentPageFilter = "3";
            var hidden = vm.CommentList[0];
            Assert.DoesNotContain(hidden, vm.VisibleComments);

            vm.ShowComment(hidden);

            Assert.Same(hidden, vm.SelectedComment);
            Assert.Contains(hidden, vm.VisibleComments);
            Assert.False(vm.HasCommentFilters);
        }
        finally { vm.Close(); }
    });

    [Fact]
    public Task AFilterStaysWhenACommentIsAdded_AndTheSelectionWhenTheOrderChanges() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = await OpenWithCommentsAsync(services, temp);
        try
        {
            vm.SelectedCommentAuthor = vm.CommentAuthorOptions[1];
            vm.CommentPageFilter = "3";
            vm.SelectedComment = vm.VisibleComments[0];

            await vm.AddCommentAsync(vm.Pages[2], PdfRect.FromLTWH(0.6, 0.6, 0, 0), "another on the third");

            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (vm.CommentList.Count < 3 && watch.ElapsedMilliseconds < 10_000) await Task.Delay(20);
            Assert.Equal(3, vm.CommentList.Count);
            Assert.Equal(Environment.UserName, vm.SelectedCommentAuthor?.Value);
            Assert.Equal(["third, with \"quotes\"", "another on the third"], Texts(vm));
            Assert.Equal("Comments.Count(2|3)", vm.CommentCountText);
            Assert.Equal("third, with \"quotes\"", vm.SelectedComment?.Comment.Text);

            vm.CommentSortIndex = (int)CommentSort.Author;
            Assert.Equal(CommentSort.Author, vm.CommentSort);
            Assert.Equal("third, with \"quotes\"", vm.SelectedComment?.Comment.Text);
        }
        finally { vm.Close(); }
    });

    [Theory]
    [InlineData(0, ".csv")]
    [InlineData(1, ".txt")]
    public Task TheExport_WritesTheCommentsShown_InTheFormatChosen(int choice, string extension) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var target = Path.Combine(temp.Path, "summary" + extension);
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SaveFileAsync(It.IsAny<string>(), extension, It.IsAny<string>())).ReturnsAsync(target);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
            s.AddSingleton(dialogs.Object);
        });
        var vm = await OpenWithCommentsAsync(services, temp);
        try
        {
            vm.ChooseAsync = (_, _) => Task.FromResult(choice);
            vm.CommentPageFilter = "3";
            Assert.True(vm.ExportCommentsCommand.CanExecute(null));

            await vm.ExportCommentsCommand.ExecuteAsync(null);

            dialogs.Verify(d => d.SaveFileAsync("Comments.Export.FileName(doc)" + extension, extension, It.IsAny<string>()), Times.Once);
            var bytes = await File.ReadAllBytesAsync(target);
            Assert.Equal(Encoding.UTF8.GetPreamble(), bytes.Take(3)); // a spreadsheet needs the mark to read UTF-8
            var written = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            var date = CommentQuery.FormatDate(vm.VisibleComments[0].Comment.Modified);
            Assert.NotEqual("", date);
            var expected = choice == 0
                ? "Comments.Column.Page,Comments.Column.Type,Comments.Column.Author,Comments.Column.Date,Comments.Column.Text\r\n" +
                  $"3,Comments.Type.Text,{Environment.UserName},{date},\"third, with \"\"quotes\"\"\"\r\n"
                : "Comments.Export.Title(doc.pdf)\r\nComments.Count(1|2)\r\n\r\n" +
                  $"Comments.Column.Page 3 · Comments.Type.Text · {Environment.UserName} · {date}\r\nthird, with \"quotes\"\r\n";
            Assert.Equal(expected, written);
            Assert.DoesNotContain("on the first page", written, StringComparison.Ordinal); // filtered out
        }
        finally { vm.Close(); }
    });

    [Fact]
    public Task ACancelledExport_WritesNothing() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var dialogs = new Mock<IFileDialogService>();
        using var services = TestHost.Build(s => s.AddSingleton(dialogs.Object));
        var vm = await OpenWithCommentsAsync(services, temp);
        try
        {
            vm.ChooseAsync = (_, _) => Task.FromResult(-1);
            await vm.ExportCommentsCommand.ExecuteAsync(null);
            dialogs.Verify(d => d.SaveFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);

            vm.ChooseAsync = (_, _) => Task.FromResult(0); // format chosen, then the picker is cancelled
            await vm.ExportCommentsCommand.ExecuteAsync(null);
            Assert.Equal(["doc.pdf"], Directory.GetFiles(temp.Path).Select(Path.GetFileName));
        }
        finally { vm.Close(); }
    });

    [Theory]
    [InlineData("it", "1 di 2 commenti", "Nessun commento corrisponde ai filtri.", "Tutti gli autori")]
    [InlineData("en", "1 of 2 comments", "No comments match the filters.", "All authors")]
    public Task ThePanel_ShowsTheFilteredList_TheCountAndTheEmptyResult(string language, string count, string noMatch, string allAuthors) => ui.RunAsync(async () =>
    {
        var before = Localizer.Instance.Language;
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var window = new MainWindow(services) { Width = 1196, Height = 768 };
        window.Show();
        try
        {
            Localizer.Instance.SetLanguage(language);
            var vm = (MainViewModel)window.CurrentView!.DataContext!;
            // Comments already in the file: the window then has no unsaved changes to ask about when it closes.
            var comments = services.GetRequiredService<IPdfCommentService>();
            var pdf = TestPdf.Create(3);
            pdf = await comments.AddCommentAsync(pdf, 0, PdfRect.FromLTWH(0.2, 0.2, 0, 0), "first", "Anna");
            pdf = await comments.AddCommentAsync(pdf, 2, PdfRect.FromLTWH(0.2, 0.2, 0, 0), "third", "Bruno");
            await vm.OpenPathAsync(temp.Write("doc.pdf", pdf));
            await Ui.WaitUntilAsync(() => vm.CommentList.Count == 2 && vm.VisibleComments.Count == 2, window);
            vm.RibbonTab = RibbonTab.Comments;
            vm.IsToolPanelOpen = true;
            Ui.Settle(window);

            T Named<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
            var list = Named<ListBox>("CommentListBox");
            var authors = Named<ComboBox>("CommentAuthorFilter");
            Assert.Equal(2, list.ItemCount);
            Assert.Equal(allAuthors, authors.SelectedItem?.ToString());
            Assert.False(Named<TextBlock>("CommentNoMatchLabel").IsVisible);

            Named<TextBox>("CommentPageFilterBox").Text = "3";
            Ui.Settle(window);
            Assert.Equal("3", vm.CommentPageFilter);
            Assert.Equal(1, list.ItemCount);
            Assert.Equal(count, Named<TextBlock>("CommentCountLabel").Text);

            Named<ComboBox>("CommentSortBox").SelectedIndex = 2;
            Ui.Settle(window);
            Assert.Equal(CommentSort.Author, vm.CommentSort);

            vm.CommentPageFilter = "2";
            Ui.Settle(window);
            Assert.Equal(0, list.ItemCount);
            var empty = Named<TextBlock>("CommentNoMatchLabel");
            Assert.True(empty.IsVisible);
            Assert.Equal(noMatch, empty.Text);

            vm.ClearCommentFiltersCommand.Execute(null);
            Ui.Settle(window);
            Assert.Equal(2, list.ItemCount);
            Assert.Equal("", Named<TextBox>("CommentPageFilterBox").Text ?? "");
            Assert.Equal(allAuthors, authors.SelectedItem?.ToString());
        }
        finally
        {
            Localizer.Instance.SetLanguage(before);
            window.Close();
            Ui.Settle(window);
        }
    });
}


/// <summary>The real comment service, with its reads passed through a function that may delay them.</summary>
public class HoldingComments : System.Reflection.DispatchProxy
{
    private IPdfCommentService _inner = null!;
    private Func<Task<IReadOnlyList<PdfComment>>, Task<IReadOnlyList<PdfComment>>> _onRead = null!;

    public void Set(IPdfCommentService inner, Func<Task<IReadOnlyList<PdfComment>>, Task<IReadOnlyList<PdfComment>>> onRead) =>
        (_inner, _onRead) = (inner, onRead);

    protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
    {
        var result = method!.Invoke(_inner, args);
        return method.Name == nameof(IPdfCommentService.ReadCommentsAsync)
            ? _onRead((Task<IReadOnlyList<PdfComment>>)result!)
            : result;
    }
}
