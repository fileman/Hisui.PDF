using System.Text;
using System.Text.RegularExpressions;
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

/// <summary>
/// A document whose page tree PDFsharp and PDFium read apart (page 1 is a /Page with /Kids: PDFium shows its
/// kid, PDFsharp would cut the node itself, which draws page 2's content). Delete and extract are refused with the
/// localised status, and no file is written. So are a delete and save that kept the page tree PDFsharp reads
/// in place (root /Count 3, the first kid a /Page with /Kids: PDFium shows three pages, PDFsharp two), and an extract
/// after a rotation, which cut that in-place build (a page listed under a node other than its /Parent).
/// </summary>
public class IrregularPageTreeTests(UiSession ui)
{
    private static byte[] PageWithKids() => Pdf(
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /Font << /F1 8 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /Kids [5 0 R] /Count 1 /Contents 7 0 R >>",
        "<< /Type /Page /Parent 2 0 R /Contents 7 0 R >>",
        "<< /Type /Page /Parent 3 0 R /Contents 6 0 R >>",
        Stream("", Shown),
        Stream("", Secret),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");

    /// <summary>Root /Count 3, kids X (a /Page with /Kids [U V]) and B (the secret).</summary>
    private static byte[] PageWithKidsCountedThree() => Pdf(
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 3 /MediaBox [0 0 300 300] /Resources << /Font << /F1 9 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /Kids [5 0 R 6 0 R] /Count 2 /Contents 7 0 R >>",
        "<< /Type /Page /Parent 2 0 R /Contents 8 0 R >>",
        "<< /Type /Page /Parent 3 0 R /Contents 7 0 R >>",
        "<< /Type /Page /Parent 3 0 R /Contents 7 0 R >>",
        Stream("", Shown),
        Stream("", Secret),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");

    /// <summary>Both pages listed under node 3, whose /X0 is the secret form; page 1's /Parent is node 4, whose
    /// /X0 is a public one (what PDFium shows on it).</summary>
    private static byte[] WrongParent() => Pdf(
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 2 /MediaBox [0 0 300 300] >>",
        "<< /Type /Pages /Parent 2 0 R /Kids [5 0 R 6 0 R] /Count 2 /Resources << /Font << /F1 9 0 R >> /XObject << /X0 7 0 R >> >> >>",
        "<< /Type /Pages /Parent 2 0 R /Kids [] /Count 0 /Resources << /Font << /F1 9 0 R >> /XObject << /X0 8 0 R >> >> >>",
        "<< /Type /Page /Parent 4 0 R /Contents 10 0 R >>",
        "<< /Type /Page /Parent 3 0 R /Contents 10 0 R >>",
        Stream(Form, Secret),
        Stream(Form, Shown),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        Stream("", "/X0 Do"));

    private const string Shown = "BT /F1 12 Tf 20 200 Td (Page one) Tj ET";
    private const string Secret = "BT /F1 12 Tf 20 200 Td (Page two) Tj ET";
    private const string Form = "/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 9 0 R >> >> ";

    private static string Stream(string dict, string data) => $"<< {dict}/Length {data.Length} >>\nstream\n{data}\nendstream";

    /// <summary>A classic file of <paramref name="objects"/>, numbered from 1.</summary>
    private static byte[] Pdf(params string[] objects)
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        foreach (var body in objects) { offsets.Add(sb.Length); sb.Append($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        var xref = sb.Length;
        sb.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:0000000000} 00000 n \n");
        sb.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    [Theory]
    [InlineData("delete and save")]
    [InlineData("extract")]
    [InlineData("delete the third page and save")]
    [InlineData("rotate and extract")]
    public Task AnOperationOnAPageTreeReadApart_IsRefusedWithTheLocalisedStatus(string operation) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("irregular.pdf", operation switch
        {
            "delete the third page and save" => PageWithKidsCountedThree(),
            "rotate and extract" => WrongParent(),
            _ => PageWithKids(),
        }));
        try
        {
            Assert.Equal(operation == "delete the third page and save" ? 3 : 2, vm.Pages.Count);
            if (operation == "extract")
            {
                vm.SelectedPage = vm.Pages[0];
                await vm.ExtractSelectedCommand.ExecuteAsync(null);
            }
            else if (operation == "rotate and extract")
            {
                vm.SelectedPage = vm.Pages[0];
                vm.RotateRightCommand.Execute(null);
                vm.SelectedPage = vm.Pages[0];
                await vm.ExtractSelectedCommand.ExecuteAsync(null);
            }
            else if (operation == "delete the third page and save")
            {
                vm.SelectedPage = vm.Pages[2];
                vm.DeleteSelectedCommand.Execute(null);
                await vm.SaveAsCommand.ExecuteAsync(null);
            }
            else
            {
                vm.SelectedPage = vm.Pages[1];
                vm.DeleteSelectedCommand.Execute(null);
                await vm.SaveAsCommand.ExecuteAsync(null);
            }
            Assert.Equal("Status.IrregularPageTree", vm.StatusMessage);
            Assert.False(File.Exists(output));
        }
        finally { vm.Close(); }
    });

    /// <summary>Two pages, the second the secret, read alike by PDFsharp and PDFium.</summary>
    private static byte[] Regular() => Pdf(
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /Font << /F1 7 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /Contents 5 0 R >>",
        "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>",
        Stream("", Shown),
        Stream("", Secret),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");

    /// <summary>An attachment added opened the source raw, and PDFsharp's flattening wrote the
    /// secret form onto page 1 as its own; deleting page 2 and saving then saved it. The edit is refused on a page tree read
    /// apart (nothing changed, the save refused as before); on a regular one it is made and the save is clean.</summary>
    [Theory]
    [InlineData("wrongParent")]
    [InlineData("regular")]
    public Task AddAttachment_DeletePageTwo_Save_IsRefusedOrClean(string kind) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var attachment = temp.Write("note.txt", "attached"u8.ToArray());
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        dialogs.Setup(d => d.OpenFileAsync(It.IsAny<string>(), It.IsAny<string[]>())).ReturnsAsync(attachment);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", kind == "regular" ? Regular() : WrongParent()));
        try
        {
            Assert.Equal(2, vm.Pages.Count);
            await vm.AddAttachmentCommand.ExecuteAsync(null);
            if (kind == "regular") Assert.StartsWith("Status.AttachmentAdded", vm.StatusMessage);
            else
            {
                Assert.Equal("Status.IrregularPageTreeEdit", vm.StatusMessage); // an edit's words
                Assert.False(vm.UndoCommand.CanExecute(null)); // nothing edited
            }

            vm.SelectedPage = vm.Pages[1];
            vm.DeleteSelectedCommand.Execute(null);
            await vm.SaveAsCommand.ExecuteAsync(null);

            if (kind == "regular")
            {
                var saved = await services.GetRequiredService<IPdfTextExtractor>().ExtractTextAsync(File.ReadAllBytes(output));
                Assert.Contains("Page one", saved);
                Assert.DoesNotContain("Page two", saved);
            }
            else
            {
                Assert.Equal("Status.IrregularPageTree", vm.StatusMessage);
                Assert.False(File.Exists(output));
            }
        }
        finally { vm.Close(); }
    });

    /// <summary>An edit replaces the whole source, and may change pages other than the one it was made on
    /// (an attachment edits none of them): every thumbnail of the source is drawn again from the stored bytes.</summary>
    [Fact]
    public Task AnEditOfASource_DrawsEveryThumbnailOfItAgain() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var attachment = temp.Write("note.txt", "attached"u8.ToArray());
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.OpenFileAsync(It.IsAny<string>(), It.IsAny<string[]>())).ReturnsAsync(attachment);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var view = services.GetRequiredService<DocumentView>();
        var window = new Window { Width = 1200, Height = 800, Content = view };
        window.Show();
        var vm = (MainViewModel)view.DataContext!;
        try
        {
            await vm.OpenPathAsync(temp.Write("in.pdf", Regular()));
            await Ui.WaitUntilAsync(() => vm.Pages.Count == 2 && vm.Pages.All(p => p.Thumbnail is not null), window, 30_000);
            var before = vm.Pages.Select(p => p.Thumbnail).ToList();

            await vm.AddAttachmentCommand.ExecuteAsync(null);

            Assert.StartsWith("Status.AttachmentAdded", vm.StatusMessage);
            await Ui.WaitUntilAsync(() => vm.Pages.All(p => p.Thumbnail is { } t && !before.Contains(t)), window, 30_000);
        }
        finally
        {
            window.Close();
            vm.Close();
        }
    });

    /// <summary>An edit whose own catch reports errors (comments, outline, fields) shows the refusal with the
    /// localised status too, not as an error, and records nothing.</summary>
    [Fact]
    public Task ACommentOnAPageTreeReadApart_IsRefusedWithTheLocalisedStatus() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", WrongParent()));
        try
        {
            await vm.AddCommentAsync(vm.Pages[0], new Hisui.Pdf.Core.Model.PdfRect(0.1, 0.1, 0.2, 0.2), "c");

            Assert.Equal("Status.IrregularPageTreeEdit", vm.StatusMessage); // an edit's words
            Assert.False(vm.UndoCommand.CanExecute(null));
        }
        finally { vm.Close(); }
    });
    /// <summary>Page 1's own /Resources lack the root's /XObject (mergedCategory: PDFsharp's flattening would
    /// merge it, so every edit is refused), with a bookmark and a text field holding <see cref="SecretValue"/>.</summary>
    private static byte[] MergedCategoryWithOutlineAndField() => Pdf(
        "<< /Type /Catalog /Pages 2 0 R /Outlines 9 0 R /AcroForm << /Fields [11 0 R] >> >>",
        "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /Font << /F1 8 0 R >> /XObject << /X0 7 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /Resources << /Font << /F1 8 0 R >> >> /Contents 5 0 R /Annots [11 0 R] >>",
        "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>",
        Stream("", Shown),
        Stream("", "/X0 Do"),
        Stream("/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 8 0 R >> >> ", Secret),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        "<< /Type /Outlines /First 10 0 R /Last 10 0 R /Count 1 >>",
        "<< /Title (Secret chapter) /Parent 9 0 R /Dest [3 0 R /Fit] >>",
        $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V ({SecretValue}) /Rect [20 20 200 40] /P 3 0 R >>");

    private const string SecretValue = "Secret value";

    private static IReadOnlyList<Regex> PageText() => [new Regex("Page (one|two)")];

    /// <summary>A redaction refused (the source read apart) was then told done ("Redact.Done"),
    /// and a preview refused after a page delete was told "no matches": the user shared the unredacted file. The status
    /// stays the refusal; a regular file is still told done.</summary>
    [Theory]
    [InlineData("wrongParent", false, "Status.IrregularPageTreeEdit")]
    [InlineData("wrongParent", true, "Status.IrregularPageTree")]
    [InlineData("regular", false, "Redact.Done")]
    public Task ARedactionRefused_IsNeverToldDoneOrNoneFound(string kind, bool deleteFirst, string status) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", kind == "regular" ? Regular() : WrongParent()));
        try
        {
            Assert.Equal(2, vm.Pages.Count);
            if (deleteFirst)
            {
                vm.SelectedPage = vm.Pages[1];
                vm.DeleteSelectedCommand.Execute(null);
            }
            vm.PromptRedactionPatternsAsync = () => Task.FromResult<IReadOnlyList<Regex>?>(PageText());
            vm.ChooseAsync = (_, _) => Task.FromResult(1);

            await vm.RedactPatternsCommand.ExecuteAsync(null);

            Assert.StartsWith(status, vm.StatusMessage);
            if (kind != "regular") Assert.Equal(deleteFirst, vm.UndoCommand.CanExecute(null)); // only the delete
        }
        finally { vm.Close(); }
    });

    /// <summary>A bookmark deleted on a source whose edits are refused stayed deleted in the
    /// panel (the re-read was blocked) while a save kept it. The panel reads the outline again.</summary>
    [Fact]
    public Task ABookmarkDeleteRefused_ShowsTheBookmarkAgain() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", MergedCategoryWithOutlineAndField()));
        try
        {
            vm.ToggleToolPanelCommand.Execute(RibbonTab.Bookmarks);
            await WaitAsync(() => vm.BookmarkRows.Count == 1);
            vm.SelectedBookmark = vm.BookmarkRows[0];

            await vm.DeleteBookmarkCommand.ExecuteAsync(null);

            Assert.Equal("Status.IrregularPageTreeEdit", vm.StatusMessage);
            Assert.Equal("Secret chapter", Assert.Single(vm.BookmarkRows).Title);
            Assert.False(vm.UndoCommand.CanExecute(null));
        }
        finally { vm.Close(); }
    });

    /// <summary>A field cleared on a source whose edits are refused kept showing the cleared
    /// editor while a save kept the value. The page's editors are rebuilt from the source.</summary>
    [Fact]
    public Task AFieldEditRefused_RebuildsTheEditorsFromTheSource() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        var pdf = MergedCategoryWithOutlineAndField();
        await vm.OpenPathAsync(temp.Write("in.pdf", pdf));
        try
        {
            var page = vm.Pages[0];
            var field = Assert.Single((await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(pdf))[0]);
            Assert.Equal(SecretValue, field.Value);
            await WaitAsync(() => page.Fields.Count == 1); // the page's own load, done before the edit
            var rebuilt = 0;
            page.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PageItemViewModel.Fields)) rebuilt++; };

            await vm.SetFieldValueAsync(page, field, "");

            Assert.Equal("Status.IrregularPageTreeEdit", vm.StatusMessage);
            Assert.True(rebuilt > 0);
            Assert.Equal(SecretValue, Assert.Single(page.Fields).Value);
            Assert.False(vm.UndoCommand.CanExecute(null));
        }
        finally { vm.Close(); }
    });

    /// <summary>A field edit (not busy) that read the source before a redaction committed
    /// replaced it afterwards with its own result, undoing the redaction. It is now dropped; the redaction stays. A busy operation waits for a field write already running, so the field edit starts while the redaction is under
    /// way.</summary>
    [Fact]
    public Task AFieldEditOvertakenByARedaction_DoesNotUndoIt() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        var fill = new TaskCompletionSource<FormCalculationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var real = TestHost.Build();
        var held = Held<IPdfRedactionService>(real, nameof(IPdfRedactionService.RedactAsync), out var redacting, out var redact);
        var forms = new Mock<IPdfFormService>();
        forms.Setup(f => f.ReadAllWidgetsAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IReadOnlyList<PdfFormWidget>>());
        forms.Setup(f => f.FillAndCalculateAsync(It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns(fill.Task);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton(forms.Object);
            held(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        var input = Regular();
        await vm.OpenPathAsync(temp.Write("in.pdf", input));
        try
        {
            var field = new PdfFormWidget { Name = "name", Type = PdfFormFieldType.Text, PageIndex = 0, AnnotIndex = 0, Rect = new PdfRect(0.1, 0.1, 0.5, 0.2) };
            vm.PromptRedactionPatternsAsync = () => Task.FromResult<IReadOnlyList<Regex>?>([new Regex("Page two")]);
            vm.ChooseAsync = (_, _) => Task.FromResult(1);
            var redaction = vm.RedactPatternsCommand.ExecuteAsync(null);
            await redacting.Task.WaitAsync(TimeSpan.FromSeconds(60)); // the redaction read the source

            var edit = vm.SetFieldValueAsync(vm.Pages[0], field, "typed"); // read the source, waits for the fill
            redact.SetResult();
            await redaction;
            Assert.StartsWith("Redact.Done", vm.StatusMessage);

            fill.SetResult(new FormCalculationResult(input)); // the field edit's result: the source as it read it
            // A field edit started while the redaction (busy) runs is refused at once
            // (Status.FieldBusy, since overwritten by the redaction's own status), before it reads the source: it never
            // gets to replace the redacted source (the stale-source check behind it stays for non-busy edits).
            Assert.False(await edit);
            forms.Verify(f => f.FillAndCalculateAsync(It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);

            await vm.SaveAsCommand.ExecuteAsync(null);
            var saved = await services.GetRequiredService<IPdfTextExtractor>().ExtractTextAsync(File.ReadAllBytes(output));
            Assert.Contains("Page one", saved);
            Assert.DoesNotContain("Page two", saved);
        }
        finally { vm.Close(); }
    });

    /// <summary>A redaction (busy) that read the source before a comment
    /// edit (not busy) committed would replace it afterwards, dropping the comment. Nothing of it is kept, it is not told
    /// done, and the comment stays.</summary>
    [Fact]
    public Task ARedactionOvertakenByACommentEdit_IsNotKept() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var redaction = new Mock<IPdfRedactionService>();
        redaction.Setup(r => r.RedactAsync(It.IsAny<byte[]>(), It.IsAny<IReadOnlyList<(int, PdfRect)>>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>(), It.IsAny<ISet<int>?>()))
            .Returns(() => { started.TrySetResult(); return release.Task; });
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton(redaction.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        var input = Regular();
        await vm.OpenPathAsync(temp.Write("in.pdf", input));
        try
        {
            vm.PromptRedactionPatternsAsync = () => Task.FromResult<IReadOnlyList<Regex>?>([new Regex("Page two")]);
            vm.ChooseAsync = (_, _) => Task.FromResult(1);
            var redact = vm.RedactPatternsCommand.ExecuteAsync(null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60)); // the redaction read the source

            await vm.AddCommentAsync(vm.Pages[0], new PdfRect(0.1, 0.1, 0.2, 0.2), "Kept note");
            release.SetResult((byte[])input.Clone()); // the redaction's result, from the source it read
            await redact;

            Assert.Equal("Status.EditStale", vm.StatusMessage);
            await vm.SaveAsCommand.ExecuteAsync(null);
            var comments = await services.GetRequiredService<IPdfCommentService>().ReadCommentsAsync(File.ReadAllBytes(output));
            Assert.Contains(comments, c => c.Text == "Kept note");
        }
        finally { vm.Close(); }
    });

    /// <summary>An edit of every source (a header) refused on one source leaves every source as
    /// it was, the ones edited before the refusal too.</summary>
    [Fact]
    public Task AnEditOfEverySourceRefusedOnOne_LeavesEverySourceUnchanged() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.DropFilesAsync([temp.Write("regular.pdf", Regular()), temp.Write("irregular.pdf", WrongParent())]);
        try
        {
            Assert.Equal(4, vm.Pages.Count);
            vm.PromptHeaderFooterAsync = () => Task.FromResult<HeaderFooterOptions?>(new HeaderFooterOptions { BottomCenter = "Stamped" });

            await vm.AddHeaderFooterCommand.ExecuteAsync(null);
            Assert.Equal("Status.IrregularPageTreeEdit", vm.StatusMessage);

            // Only the regular source left, as it was: no header on it.
            for (var i = 0; i < 2; i++)
            {
                vm.SelectedPage = vm.Pages[2];
                vm.DeleteSelectedCommand.Execute(null);
            }
            await vm.SaveAsCommand.ExecuteAsync(null);
            var saved = await services.GetRequiredService<IPdfTextExtractor>().ExtractTextAsync(File.ReadAllBytes(output));
            Assert.Contains("Page one", saved);
            Assert.DoesNotContain("Stamped", saved);
        }
        finally { vm.Close(); }
    });

    /// <summary>Page 1 shows a text widget holding <see cref="SecretValue"/> that the form's /Fields tree does
    /// not reach: no /AcroForm ("noForm"), an empty /Fields ("notInFields"), or a field of the same name that no page
    /// shows ("sameName", which the fill does write).</summary>
    private static byte[] WidgetOutsideTheFormTree(string kind) => Pdf(
        "<< /Type /Catalog /Pages 2 0 R" + kind switch
        {
            "noForm" => "",
            "notInFields" => " /AcroForm << /Fields [] >>",
            _ => " /AcroForm << /Fields [7 0 R] >>",
        } + " >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] /Resources << /Font << /F1 5 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [6 0 R] >>",
        Stream("", Shown),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V ({SecretValue}) /Rect [20 20 200 40] /P 3 0 R >>",
        "<< /FT /Tx /T (name) /V () >>");

    /// <summary>A regular page with two text fields of the form.</summary>
    private static byte[] TwoFields() => Pdf(
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R 7 0 R] >> >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] /Resources << /Font << /F1 5 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [6 0 R 7 0 R] >>",
        Stream("", Shown),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        "<< /Type /Annot /Subtype /Widget /FT /Tx /T (alpha) /V (Alpha) /Rect [20 20 200 40] /P 3 0 R >>",
        "<< /Type /Annot /Subtype /Widget /FT /Tx /T (beta) /V (Beta) /Rect [20 60 200 80] /P 3 0 R >>");

    /// <summary>A page that draws a form XObject (an object a delete removes).</summary>
    private static byte[] WithFormObject() => Pdf(
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] /Resources << /Font << /F1 5 0 R >> /XObject << /X0 6 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>",
        Stream("", "/X0 Do"),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        Stream("/Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 5 0 R >> >> ", Shown));

    /// <summary><see cref="Regular"/> with a bookmark.</summary>
    private static byte[] RegularWithOutline() => Pdf(
        "<< /Type /Catalog /Pages 2 0 R /Outlines 8 0 R >>",
        "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /Font << /F1 7 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /Contents 5 0 R >>",
        "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>",
        Stream("", Shown),
        Stream("", Secret),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        "<< /Type /Outlines /First 9 0 R /Last 9 0 R /Count 1 >>",
        "<< /Title (Chapter) /Parent 8 0 R /Dest [3 0 R /Fit] >>");

    /// <summary>A field value being typed is written before a save, an extract or
    /// a close; when that is refused, the save went on ("Saving", then "Saved" over the refusal, the file keeping the
    /// value the user cleared) and a close found nothing unsaved. Now nothing starts, the refusal stays shown, and closing
    /// asks (Save in that prompt keeps the tab open).</summary>
    [Theory]
    [InlineData("save")]
    [InlineData("extract")]
    [InlineData("close")]
    public Task AFieldValueNotWritten_StopsTheSaveExtractOrClose(string operation) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", MergedCategoryWithOutlineAndField()));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 1);
            Assert.False(await vm.NeedsClosePromptAsync()); // nothing changed yet
            vm.SetPendingFieldEdit(page, page.Fields[0], ""); // the secret cleared, still being typed

            switch (operation)
            {
                case "save":
                    await vm.SaveAsCommand.ExecuteAsync(null);
                    break;
                case "extract":
                    vm.SelectedPage = page;
                    await vm.ExtractSelectedCommand.ExecuteAsync(null);
                    break;
                default:
                    Assert.True(await vm.NeedsClosePromptAsync());
                    Assert.Equal("Status.IrregularPageTreeEdit", vm.StatusMessage);
                    vm.StatusMessage = "elsewhere";
                    Assert.False(await vm.SaveBeforeCloseAsync()); // "Save" in the prompt: the tab stays
                    break;
            }

            Assert.Equal("Status.IrregularPageTreeEdit", vm.StatusMessage);
            Assert.False(File.Exists(output));
            Assert.True(vm.HasUnsavedChanges);
            Assert.Equal(SecretValue, Assert.Single(page.Fields).Value); // the editor shows what the file holds
        }
        finally { vm.Close(); }
    });

    /// <summary>A widget the panel lists from /Annots that the form's /Fields tree does not
    /// reach was "filled" without anything written: the source unchanged, the editor left cleared, no status, and a save
    /// wrote the secret back. Now the edit is not applied, told (Status.FieldNotWritten), the editor shows the value the
    /// file holds; a Ctrl+S over it is refused, a second one saves what is shown.</summary>
    [Theory]
    [InlineData("noForm")]
    [InlineData("notInFields")]
    [InlineData("sameName")]
    public Task AWidgetOutsideTheFormTree_ClearedIsNotTakenAsWritten(string kind) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", WidgetOutsideTheFormTree(kind)));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 1);
            Assert.Equal(SecretValue, page.Fields[0].Value);

            Assert.False(await vm.SetFieldValueAsync(page, page.Fields[0], ""));
            Assert.Equal("Status.FieldNotWritten", vm.StatusMessage);
            Assert.Equal(SecretValue, Assert.Single(page.Fields).Value);
            Assert.False(vm.UndoCommand.CanExecute(null));

            vm.SetPendingFieldEdit(page, page.Fields[0], "");
            await vm.SaveAsCommand.ExecuteAsync(null);
            Assert.Equal("Status.FieldNotWritten", vm.StatusMessage);
            Assert.False(File.Exists(output));
            Assert.True(vm.HasUnsavedChanges);

            await vm.SaveAsCommand.ExecuteAsync(null); // seen: saved as shown
            Assert.StartsWith("Status.Saved", vm.StatusMessage);
            Assert.False(vm.HasUnsavedChanges);
            var saved = await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(File.ReadAllBytes(output));
            Assert.Equal(SecretValue, Assert.Single(saved[0]).Value);
            Assert.Equal(SecretValue, Assert.Single(page.Fields).Value); // what the editor shows is what the file holds
        }
        finally { vm.Close(); }
    });

    /// <summary>Signing flushed the value being typed and went on when it was refused,
    /// signing the file that still holds the value the user cleared, its refusal replaced by the signing statuses. Now a
    /// refused flush stops signing before any question, and the refusal stays shown.</summary>
    [Fact]
    public Task ARefusedFieldValue_IsNotSignedOver() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        var prompted = false;
        vm.PromptSignatureAsync = (_, _) => { prompted = true; return Task.FromResult<SignRequest?>(null); };
        await vm.OpenPathAsync(temp.Write("in.pdf", WidgetOutsideTheFormTree("noForm")));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 1);
            vm.SelectedPage = page;

            vm.SetPendingFieldEdit(page, page.Fields[0], "");
            await vm.SignInvisibleCommand.ExecuteAsync(null);

            Assert.False(prompted);
            Assert.Equal("Status.FieldNotWritten", vm.StatusMessage);
            Assert.True(vm.HasUnsavedChanges);
        }
        finally { vm.Close(); }
    });

    /// <summary>The written-value check does not refuse a value of a regular form field that is
    /// written (non-Latin characters, a line break, an empty value).</summary>
    [Theory]
    [InlineData("Città € 東京")]
    [InlineData("riga 1\r\nriga 2")]
    [InlineData("")]
    public Task AFieldOfTheForm_IsStillWritten(string value) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", TwoFields()));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 2);

            Assert.True(await vm.SetFieldValueAsync(page, page.Fields[0], value));

            Assert.NotEqual("Status.FieldNotWritten", vm.StatusMessage);
            Assert.Equal(value, page.Fields[0].Value);
            Assert.True(vm.UndoCommand.CanExecute(null));
        }
        finally { vm.Close(); }
    });

    /// <summary>"Redact.Done N" counted the preview's matches even when the sources' own
    /// search found fewer or none (nothing, or only part, redacted). It counts the matches redacted.
    /// The document is searched again after the redaction; done only when no match is left
    /// (the counts agreeing is not enough: <c>leftHits</c>, the matches the search after it finds).</summary>
    [Theory]
    [InlineData(1, 0, 1, "Redact.NothingRedacted")]
    [InlineData(2, 1, 1, "Redact.Partial(1|2)")]
    [InlineData(1, 1, 0, "Redact.Done(1)")]
    [InlineData(1, 1, 1, "Redact.NothingRedacted")]
    [InlineData(2, 2, 1, "Redact.Partial(1|2)")]
    public Task ARedaction_IsToldAsManyMatchesAsItRedacted(int previewHits, int sourceHits, int leftHits, string status) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        var search = new ScriptedSearch(real.GetRequiredService<IPdfTextExtractor>(), previewHits, sourceHits, leftHits);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton<IPdfTextExtractor>(search);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", Regular()));
        try
        {
            vm.PromptRedactionPatternsAsync = () => Task.FromResult<IReadOnlyList<Regex>?>([new Regex("Page one")]);
            vm.ChooseAsync = (_, _) => Task.FromResult(1);

            await vm.RedactPatternsCommand.ExecuteAsync(null);

            Assert.Equal(status, vm.StatusMessage);
        }
        finally { vm.Close(); }
    });

    /// <summary>The preview's search (the first) finds <c>previewHits</c> matches on page 1, the source's (the second)
    /// <c>sourceHits</c>, every later one (the search after the redaction) <c>leftHits</c>.</summary>
    private sealed class ScriptedSearch(IPdfTextExtractor inner, int previewHits, int sourceHits, int leftHits) : IPdfTextExtractor
    {
        private int _calls;
        public Task<string> ExtractTextAsync(byte[] pdf, int? pageIndex = null, CancellationToken ct = default) => inner.ExtractTextAsync(pdf, pageIndex, ct);
        public Task<IReadOnlyList<TextWord>> ExtractWordsAsync(byte[] pdf, int pageIndex, CancellationToken ct = default) => inner.ExtractWordsAsync(pdf, pageIndex, ct);
        public Task<IReadOnlyList<IReadOnlyList<TextWord>>> ExtractAllWordsAsync(byte[] pdf, CancellationToken ct = default) => inner.ExtractAllWordsAsync(pdf, ct);
        public Task<IReadOnlyList<TextSearchResult>> SearchAsync(byte[] pdf, string query, TextSearchOptions? options = null, CancellationToken ct = default) =>
            inner.SearchAsync(pdf, query, options, ct);
        public Task<IReadOnlyList<TextReplacement>> PlanReplacementsAsync(byte[] pdf, int pageIndex, string query, string replacement,
            TextSearchOptions? options = null, int? matchOrdinal = null, CancellationToken ct = default) =>
            inner.PlanReplacementsAsync(pdf, pageIndex, query, replacement, options, matchOrdinal, ct);
        public Task<IReadOnlyList<TextSearchResult>> SearchPatternAsync(byte[] pdf, Regex pattern, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TextSearchResult>>(Enumerable.Range(0, Interlocked.Increment(ref _calls) switch { 1 => previewHits, 2 => sourceHits, _ => leftHits })
                .Select(i => new TextSearchResult { MatchedText = "Page one", PageIndex = 0, Boxes = [new PdfRect(0.1, 0.1 + i * 0.2, 0.3, 0.2 + i * 0.2)] })
                .ToList());
    }

    /// <summary>A comment of a list read before another edit replaced the source was deleted
    /// by its old index on the new source. Refused as stale; the comment stays.</summary>
    [Fact]
    public Task ACommentListedBeforeAnEdit_IsNotDeletedByItsOldIndex() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", Regular()));
        try
        {
            await vm.AddCommentAsync(vm.Pages[0], new PdfRect(0.1, 0.1, 0.2, 0.2), "Kept note");
            vm.ToggleToolPanelCommand.Execute(RibbonTab.Comments);
            await WaitAsync(() => vm.CommentList.Count == 1);
            var listed = vm.CommentList[0];
            vm.PromptHeaderFooterAsync = () => Task.FromResult<HeaderFooterOptions?>(new HeaderFooterOptions { BottomCenter = "Stamped" });
            await vm.AddHeaderFooterCommand.ExecuteAsync(null); // the source replaced

            vm.SelectedComment = listed;
            await vm.DeleteCommentCommand.ExecuteAsync(null);

            Assert.Equal("Status.EditStale", vm.StatusMessage);
            await vm.SaveAsCommand.ExecuteAsync(null);
            var comments = await services.GetRequiredService<IPdfCommentService>().ReadCommentsAsync(File.ReadAllBytes(output));
            Assert.Contains(comments, c => c.Text == "Kept note");
        }
        finally { vm.Close(); }
    });

    /// <summary>Fields selected before another edit replaced the source (a header: the
    /// editors are read again meanwhile) were deleted by their old indices on the new source. Refused as stale.</summary>
    [Fact]
    public Task FieldsSelectedBeforeAnEdit_AreNotDeletedByTheirOldIndices() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", TwoFields()));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 2);
            vm.SelectField(page, page.Fields[0].AnnotIndex, toggle: false);
            vm.PromptHeaderFooterAsync = () => Task.FromResult<HeaderFooterOptions?>(new HeaderFooterOptions { BottomCenter = "Stamped" });
            await vm.AddHeaderFooterCommand.ExecuteAsync(null);
            await WaitAsync(() => page.Fields.Count == 2); // read again from the new source

            await vm.DeleteSelectedFieldsCommand.ExecuteAsync(null);

            Assert.Equal("Status.EditStale", vm.StatusMessage);
            await WaitAsync(() => page.Fields.Count == 2);
            Assert.Equal(["alpha", "beta"], page.Fields.Select(f => f.Name));
        }
        finally { vm.Close(); }
    });

    /// <summary>An edit that read a source before another edit replaced it is
    /// not kept and says so (Status.EditStale), at every commit site: the object edit (was "Ready"), comments, the outline,
    /// annotations, text edit and field detection. Busy edits are overtaken by a comment (not busy); comment and outline
    /// edits by a header (busy).</summary>
    [Theory]
    [InlineData("objectEdit")]
    [InlineData("comment")]
    [InlineData("outline")]
    [InlineData("annotation")]
    [InlineData("textEdit")]
    [InlineData("detection")]
    public Task AnEditOvertakenByAnother_IsNotKeptAndSaysSo(string site) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        TaskCompletionSource started, release;
        Action<IServiceCollection> hold;
        switch (site)
        {
            case "objectEdit": hold = Held<IPdfObjectEditService>(real, nameof(IPdfObjectEditService.DeleteAsync), out started, out release); break;
            case "comment": hold = Held<IPdfCommentService>(real, nameof(IPdfCommentService.AddCommentAsync), out started, out release); break;
            case "outline": hold = Held<IPdfNavigationService>(real, nameof(IPdfNavigationService.WriteOutlineAsync), out started, out release); break;
            case "annotation": hold = Held<IPdfAnnotationService>(real, nameof(IPdfAnnotationService.AddRectangleAsync), out started, out release); break;
            case "textEdit": hold = Held<IPdfTextEditService>(real, nameof(IPdfTextEditService.ReplaceWordAsync), out started, out release); break;
            default:
                var detected = new TaskCompletionSource<IReadOnlyList<FormFieldSpec>>(TaskCreationOptions.RunContinuationsAsynchronously);
                var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                release = go;
                var s0 = started;
                var detector = new Mock<IPdfFormDetector>();
                detector.Setup(d => d.DetectFieldsAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).Returns(async () =>
                {
                    s0.TrySetResult();
                    await go.Task;
                    return (IReadOnlyList<FormFieldSpec>)[new FormFieldSpec { PageIndex = 0, Rect = new PdfRect(0.1, 0.1, 0.4, 0.2), Type = PdfFormFieldType.Text }];
                });
                hold = s => s.AddSingleton(detector.Object);
                break;
        }
        using var services = TestHost.Build(s =>
        {
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", site switch { "outline" => RegularWithOutline(), "objectEdit" => WithFormObject(), _ => Regular() }));
        try
        {
            var page = vm.Pages[0];
            vm.SelectedPage = page;
            Task edit;
            switch (site)
            {
                case "objectEdit":
                    vm.IsObjectEditMode = true;
                    await WaitAsync(() => vm.ObjectListing is { } l && l.Objects.Any(o => o.Kind == PdfPageObjectKind.Form && o.Edits.HasFlag(PdfObjectEdits.Delete)));
                    vm.SelectObject(vm.ObjectListing!.Objects.First(o => o.Kind == PdfPageObjectKind.Form && o.Edits.HasFlag(PdfObjectEdits.Delete)));
                    edit = vm.DeleteSelectedObjectCommand.ExecuteAsync(null);
                    break;
                case "comment":
                    edit = vm.AddCommentAsync(page, new PdfRect(0.1, 0.1, 0.2, 0.2), "Late note");
                    break;
                case "outline":
                    vm.ToggleToolPanelCommand.Execute(RibbonTab.Bookmarks);
                    await WaitAsync(() => vm.BookmarkRows.Count == 1);
                    vm.SelectedBookmark = vm.BookmarkRows[0];
                    edit = vm.DeleteBookmarkCommand.ExecuteAsync(null);
                    break;
                case "annotation":
                    edit = vm.CommitPendingAsync(new AnnotationInputModel { Tool = AnnotationTool.Rectangle, Rect = new PdfRect(0.1, 0.1, 0.3, 0.3) });
                    break;
                case "textEdit":
                    var word = (await real.GetRequiredService<IPdfTextExtractor>().ExtractWordsAsync(Regular(), 0))[0];
                    var box = word.BoundingBox;
                    edit = vm.OnTextEditClickAsync(new Avalonia.Point((box.Left + box.Right) * 50, (box.Top + box.Bottom) * 50),
                        new Avalonia.Size(100, 100), _ => Task.FromResult<string?>("Changed"));
                    break;
                default:
                    edit = vm.DetectFormFieldsCommand.ExecuteAsync(null);
                    break;
            }
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60)); // the edit read the source

            if (site is "comment" or "outline")
            {
                vm.PromptHeaderFooterAsync = () => Task.FromResult<HeaderFooterOptions?>(new HeaderFooterOptions { BottomCenter = "Stamped" });
                await vm.AddHeaderFooterCommand.ExecuteAsync(null);
                Assert.True(vm.UndoCommand.CanExecute(null));
            }
            else await vm.AddCommentAsync(page, new PdfRect(0.5, 0.5, 0.6, 0.6), "Kept note");
            release.SetResult();
            await edit;

            Assert.Equal("Status.EditStale", vm.StatusMessage);
        }
        finally { vm.Close(); }
    });

    /// <summary>A text field "alpha" (Alpha), a combo box "pick" (Alpha of Alpha, Beta) and a check box "tick"
    /// (off) on a regular page.</summary>
    private static byte[] FieldKinds() => Pdf(
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R 7 0 R 8 0 R] >> >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] /Resources << /Font << /F1 5 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [6 0 R 7 0 R 8 0 R] >>",
        Stream("", Shown),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        "<< /Type /Annot /Subtype /Widget /FT /Tx /T (alpha) /V (Alpha) /Rect [20 20 200 40] /P 3 0 R >>",
        "<< /Type /Annot /Subtype /Widget /FT /Ch /Ff 131072 /T (pick) /Opt [(Alpha) (Beta)] /V (Alpha) /Rect [20 60 200 80] /P 3 0 R >>",
        "<< /Type /Annot /Subtype /Widget /FT /Btn /T (tick) /V /Off /AS /Off /Rect [20 100 40 120] /P 3 0 R /AP << /N << /Yes 9 0 R /Off 10 0 R >> >> >>",
        Stream("/Type /XObject /Subtype /Form /BBox [0 0 20 20] ", "0 0 m 20 20 l S"),
        Stream("/Type /XObject /Subtype /Form /BBox [0 0 20 20] ", ""));

    /// <summary>A kept layout edit of the selection (align, nudge, properties) moved
    /// the page's list to the new bytes but not the selection's, so the next command on the same selection was refused as
    /// stale (and Delete lost the selection). The selection follows an edit that keeps every index.</summary>
    [Theory]
    [InlineData("align twice")]
    [InlineData("nudge then delete")]
    [InlineData("properties then align")]
    public Task ASelectionEditedAndKept_TakesTheNextCommand(string steps) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", TwoFields()));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 2);
            vm.SelectAllFields(page);
            var beta = page.Fields[1].AnnotIndex;

            switch (steps)
            {
                case "align twice":
                    await vm.AlignFieldsCommand.ExecuteAsync("width");
                    Assert.NotEqual("Status.EditStale", vm.StatusMessage);
                    await vm.AlignFieldsCommand.ExecuteAsync("top");
                    Assert.NotEqual("Status.EditStale", vm.StatusMessage);
                    Assert.Equal(page.Fields[0].Rect.Top, page.Fields[1].Rect.Top, 3);
                    break;
                case "nudge then delete":
                    var r = page.Fields[1].Rect;
                    await vm.MoveFieldsAsync(page, new Dictionary<int, PdfRect> { [beta] = new PdfRect(r.Left + 0.01, r.Top, r.Right + 0.01, r.Bottom) });
                    Assert.True(vm.HasMultiFieldSelection);
                    await vm.DeleteSelectedFieldsCommand.ExecuteAsync(null);
                    Assert.NotEqual("Status.EditStale", vm.StatusMessage);
                    await WaitAsync(() => page.Fields.Count == 0);
                    break;
                default:
                    vm.ShowFieldPropertiesDialog = (props, _, _) => Task.FromResult<FormFieldProperties?>(props with { Tooltip = "Tip" });
                    await vm.EditFieldPropertiesCommand.ExecuteAsync(null);
                    Assert.NotEqual("Status.EditStale", vm.StatusMessage);
                    Assert.Equal("Tip", page.Fields[1].Tooltip);
                    await vm.AlignFieldsCommand.ExecuteAsync("top");
                    Assert.NotEqual("Status.EditStale", vm.StatusMessage);
                    Assert.Equal(page.Fields[0].Rect.Top, page.Fields[1].Rect.Top, 3);
                    break;
            }
        }
        finally { vm.Close(); }
    });

    /// <summary>"the value is unchanged" compared with the value the editor was built with, not
    /// the file's: type a secret, leave the field (written), clear it back, leave it again: nothing written, the editor
    /// shown as it was, the file saved holding the secret. A combo box switched and switched back, likewise.</summary>
    [Theory]
    [InlineData("text")]
    [InlineData("combo")]
    public Task AValueWrittenThenChangedBack_IsWrittenBack(string kind) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", FieldKinds()));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 3);
            var field = page.Fields[kind == "text" ? 0 : 1]; // what the editor holds: built once, not rebuilt after a write
            var changed = kind == "text" ? SecretValue : "Beta";

            if (kind == "text")
            {
                vm.SetPendingFieldEdit(page, field, changed);
                Assert.True(await vm.FlushFieldEditAsync());
                vm.SetPendingFieldEdit(page, field, "Alpha");
                Assert.True(await vm.FlushFieldEditAsync());
            }
            else
            {
                Assert.True(await vm.SetFieldValueAsync(page, field, changed));
                Assert.True(await vm.SetFieldValueAsync(page, field, "Alpha"));
            }
            await vm.SaveAsCommand.ExecuteAsync(null);

            Assert.StartsWith("Status.Saved", vm.StatusMessage);
            var bytes = File.ReadAllBytes(output);
            var saved = await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(bytes);
            Assert.Equal("Alpha", saved[0][kind == "text" ? 0 : 1].Value);
            if (kind == "text") Assert.DoesNotContain(changed, Encoding.Latin1.GetString(bytes)); // "Beta" is an option
        }
        finally { vm.Close(); }
    });

    /// <summary>Leaving the field for a ribbon button started the field's flush (focus lost)
    /// before the button's command ran; the command's own flush then found nothing pending and the save built the source
    /// before the write, over its refusal ("Saved", the value the user cleared written to the file). The command waits for
    /// the flush running and stops on its refusal. Through the view: the editor, focus moved to the Save button.</summary>
    [Fact]
    public Task AFlushStartedByFocusLeavingTheField_IsAwaitedBySave() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        var hold = Held<IPdfFormService>(real, nameof(IPdfFormService.FillAndCalculateAsync), out var started, out var release);
        using var services = TestHost.Build(s =>
        {
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var original = MergedCategoryWithOutlineAndField();
        var path = temp.Write("in.pdf", original);
        var view = services.GetRequiredService<DocumentView>();
        var window = new Window { Width = 1200, Height = 900, Content = view };
        window.Show();
        var vm = (MainViewModel)view.DataContext!;
        try
        {
            await vm.OpenPathAsync(path);
            TextBox? editor = null;
            await Ui.WaitUntilAsync(() => (editor = view.GetVisualDescendants().OfType<FieldLayer>()
                .SelectMany(l => l.Children.OfType<TextBox>()).FirstOrDefault()) is not null, window, 30_000);
            Assert.True(editor!.Focus());
            Ui.Settle(window);
            editor.Text = ""; // the secret cleared, typed
            Ui.Settle(window); // TextChanged is raised from the dispatcher
            Assert.True(vm.HasUnsavedChanges);
            var save = view.GetVisualDescendants().OfType<Button>().First(b => ReferenceEquals(b.Command, vm.SaveCommand));
            save.Focusable = true;
            Assert.True(save.Focus()); // the press on the button: the editor loses focus, its flush starts
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60));

            var saving = vm.SaveCommand.ExecuteAsync(null); // the click
            release.SetResult();
            await saving;

            Assert.Equal("Status.IrregularPageTreeEdit", vm.StatusMessage);
            Assert.Equal(original, File.ReadAllBytes(path)); // not saved over
            Assert.True(vm.HasUnsavedChanges);
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>The same race without the view: a flush already running when the save starts.</summary>
    [Fact]
    public Task AFlushRunningWhenTheSaveStarts_IsAwaitedBySave() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var real = TestHost.Build();
        var hold = Held<IPdfFormService>(real, nameof(IPdfFormService.FillAndCalculateAsync), out var started, out var release);
        using var services = TestHost.Build(s =>
        {
            hold(s);
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", MergedCategoryWithOutlineAndField()));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 1);
            vm.SetPendingFieldEdit(page, page.Fields[0], "");
            var lostFocus = vm.FlushFieldEditAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60));

            var saving = vm.SaveAsCommand.ExecuteAsync(null);
            release.SetResult();
            await saving;

            Assert.False(await lostFocus);
            Assert.Equal("Status.IrregularPageTreeEdit", vm.StatusMessage);
            Assert.False(File.Exists(output));
            Assert.True(vm.HasUnappliedFieldEdit);
        }
        finally { vm.Close(); }
    });

    /// <summary>A check box or list choice not written counts as unsaved intent, as typed
    /// text does; a value of that widget written later clears it.</summary>
    [Theory]
    [InlineData("text")]
    [InlineData("combo")]
    [InlineData("checkbox")]
    public Task AValueNotWritten_IsUnsavedUntilThatFieldIsWritten(string kind) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        var hold = Held<IPdfFormService>(real, nameof(IPdfFormService.FillAndCalculateAsync), out var started, out var release);
        using var services = TestHost.Build(s =>
        {
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", FieldKinds()));
        try
        {
            await vm.AddCommentAsync(vm.Pages[0], new PdfRect(0.5, 0.5, 0.6, 0.6), "Kept note"); // something to undo
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 3);
            var (index, value) = kind switch { "text" => (0, "Other"), "combo" => (1, "Beta"), _ => (2, "true") };
            var write = vm.SetFieldValueAsync(page, page.Fields[index], value);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await vm.UndoCommand.ExecuteAsync(null); // replaces the source the write read
            release.SetResult();

            Assert.False(await write);
            Assert.Equal("Status.EditStale", vm.StatusMessage);
            Assert.True(vm.HasUnappliedFieldEdit);
            Assert.True(vm.HasUnsavedChanges);

            page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 3);
            Assert.True(await vm.SetFieldValueAsync(page, page.Fields[index], value));
            Assert.False(vm.HasUnappliedFieldEdit);
        }
        finally { vm.Close(); }
    });

    /// <summary>A text or choice field cleared or changed leaves no copy of the old
    /// value in its widget (appearance, rich value): the file saved does not hold it.</summary>
    [Theory]
    [InlineData("text")]
    [InlineData("combo")]
    public Task AFieldWithAnAppearance_ClearedIsSavedWithoutTheOldValue(string kind) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", Pdf(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
            "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [6 0 R] /Resources << /Font << /F1 5 0 R >> >> >>",
            Stream("", Shown),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Annot /Subtype /Widget " + (kind == "text" ? "/FT /Tx /T (name)" : "/FT /Ch /Ff 393216 /T (name) /Opt [(Alpha) (Beta)]") +
                $" /V ({SecretValue}) /RV (<p>{SecretValue}</p>) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R /AP << /N 7 0 R >> >>",
            Stream("/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ",
                $"BT /Helv 12 Tf 4 14 Td ({SecretValue}) Tj ET"))));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 1);
            Assert.True(page.Fields[0].HoldsValueCopies);

            Assert.True(await vm.SetFieldValueAsync(page, page.Fields[0], kind == "text" ? "" : "Alpha"));
            await vm.SaveAsCommand.ExecuteAsync(null);

            Assert.StartsWith("Status.Saved", vm.StatusMessage);
            var bytes = File.ReadAllBytes(output);
            Assert.DoesNotContain(SecretValue, Encoding.Latin1.GetString(bytes));
            Assert.False(Assert.Single((await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(bytes))[0]).HoldsValueCopies);
        }
        finally { vm.Close(); }
    });

    /// <summary>A link was deleted by its /Annots index on whatever the source was by then. Only
    /// on the bytes the page's links were listed from: listed before another edit (the list not read again yet), or not
    /// a link of the list, it is refused as stale.</summary>
    [Theory]
    [InlineData("listed before an edit")]
    [InlineData("not listed")]
    public Task ALinkListedFromOtherBytes_IsNotDeletedByItsIndex(string kind) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        // The page's links read again after the edit: held, so the list stays the one read before it.
        var hold = Held<IPdfNavigationService>(real, nameof(IPdfNavigationService.ReadLinksAsync), out var rereading, out var release, call: 2);
        using var services = TestHost.Build(s =>
        {
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 300 300] /Resources << /Font << /F1 7 0 R >> >> >>",
            "<< /Type /Page /Parent 2 0 R /Contents 5 0 R /Annots [8 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /Contents 6 0 R >>",
            Stream("", Shown),
            Stream("", Secret),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Annot /Subtype /Link /Rect [10 10 100 30] /Border [0 0 0] /Dest [4 0 R /Fit] >>")));
        try
        {
            var page = vm.Pages[0];
            vm.SelectedPage = page;
            await WaitAsync(() => page.Links.Count == 1);
            var link = page.Links[0];
            Task? stamping = null;
            if (kind == "not listed") link = link with { AnnotIndex = 5 };
            else
            {
                vm.PromptHeaderFooterAsync = () => Task.FromResult<HeaderFooterOptions?>(new HeaderFooterOptions { BottomCenter = "Stamped" });
                stamping = vm.AddHeaderFooterCommand.ExecuteAsync(null);
                await rereading.Task.WaitAsync(TimeSpan.FromSeconds(60)); // the source replaced, its links being read
            }

            await vm.DeleteLinkAsync(page, link);

            Assert.Equal("Status.EditStale", vm.StatusMessage);
            release.TrySetResult();
            if (stamping is not null) await stamping;
        }
        finally
        {
            release.TrySetResult();
            vm.Close();
        }
    });

    /// <summary>A busy command checked IsBusy before waiting for the field
    /// writes running, not after: Save and Reset form, both started during a field write, both ran once it was done (the
    /// reset replacing the sources while the save built them, the window then showing values the file does not hold, and
    /// "no unsaved changes"). Only one runs; the file, the window and HasUnsavedChanges agree.</summary>
    [Fact]
    public Task TwoBusyCommandsWaitingForAFieldWrite_DoNotRunTogether() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var after = Path.Combine(temp.Path, "after.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.SetupSequence(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output).ReturnsAsync(after);
        using var real = TestHost.Build();
        var hold = Held<IPdfFormService>(real, nameof(IPdfFormService.FillAndCalculateAsync), out var started, out var release);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", FieldKinds()));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 3);
            vm.ChooseAsync = (_, _) => Task.FromResult(1); // the reset confirmed
            var write = vm.SetFieldValueAsync(page, page.Fields[0], SecretValue);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60));

            var saving = vm.SaveAsCommand.ExecuteAsync(null); // waits for the write
            var resetting = vm.ResetFormCommand.ExecuteAsync(null); // waits for it too
            release.SetResult();
            Assert.True(await write);
            await saving;
            await resetting;

            var forms = services.GetRequiredService<IPdfFormService>();
            var saved = File.Exists(output);
            var unsaved = vm.HasUnsavedChanges;
            await vm.SaveAsCommand.ExecuteAsync(null); // the document as the window holds it now
            var shown = (await forms.ReadAllWidgetsAsync(File.ReadAllBytes(after)))[0][0].Value;
            var reset = shown is null;
            Assert.True(saved != reset, $"saved: {saved}, reset: {reset}"); // one ran, not both, not none
            if (saved)
            {
                Assert.Equal(SecretValue, (await forms.ReadAllWidgetsAsync(File.ReadAllBytes(output)))[0][0].Value);
                Assert.False(unsaved);
            }
            else Assert.True(unsaved);
        }
        finally
        {
            release.TrySetResult();
            vm.Close();
        }
    });

    /// <summary>The save recorded the session's version after writing, not the one it built:
    /// a field written while the save was building was taken for saved (no unsaved changes, the close not asking) though
    /// the file does not hold it. A field write while the save runs is refused; the file,
    /// the window and "unsaved" agree. The save no longer forgets that refusal (it forgot every
    /// value not written, those refused while it ran too: the value typed was lost, the close not asking). It stays
    /// unsaved, and told.</summary>
    [Fact]
    public Task AFieldWrittenWhileSaving_IsRefusedNotTakenForSaved() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var real = TestHost.Build();
        var hold = Held<IPdfPageService>(real, nameof(IPdfPageService.BuildFromSessionAsync), out var built, out var release, settled: true);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", FieldKinds()));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 3);
            var saving = vm.SaveAsCommand.ExecuteAsync(null);
            await built.Task.WaitAsync(TimeSpan.FromSeconds(60)); // the bytes to write are built

            // A field write while the save runs is refused (it was written beside the build).
            Assert.False(await vm.SetFieldValueAsync(page, page.Fields[0], SecretValue));
            Assert.Equal("Status.FieldBusy", vm.StatusMessage);
            release.SetResult();
            await saving;

            Assert.StartsWith("Status.Saved", vm.StatusMessage);
            Assert.Contains("Status.FieldBusy", vm.StatusMessage); // the refusal still told
            Assert.Equal("Alpha", (await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(File.ReadAllBytes(output)))[0][0].Value);
            // The window shows the source's value again (Alpha), which the file holds; the value typed while saving was
            // not written, so it is still unsaved: the close asks, and Save in that prompt does not close over it.
            Assert.Equal("Alpha", page.Fields[0].Value);
            Assert.True(vm.HasUnsavedChanges);
            Assert.True(vm.HasUnappliedFieldEdit);
            Assert.True(await vm.NeedsClosePromptAsync());
            Assert.False(await vm.SaveBeforeCloseAsync());
            Assert.Equal("Status.FieldBusy", vm.StatusMessage);
        }
        finally
        {
            release.TrySetResult();
            vm.Close();
        }
    });

    /// <summary>A field "cleared" by an older release (/V empty, its appearance still
    /// drawing the old value), cleared again, was "unchanged" and not written; a widget of the field that the field's
    /// /Kids do not list kept its appearance, unseen by the check after the write. Both are written: the file saved holds
    /// no old value.</summary>
    [Theory]
    [InlineData("cleared by an older release")]
    [InlineData("a widget the field does not list")]
    public Task AFieldStillHoldingACopy_IsWrittenEvenWhenUnchanged(string kind) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        var appearance = Stream("/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ",
            $"BT /Helv 12 Tf 4 14 Td ({SecretValue}) Tj ET");
        await vm.OpenPathAsync(temp.Write("in.pdf", kind == "cleared by an older release"
            ? Pdf(
                "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /NeedAppearances true /DR << /Font << /Helv 5 0 R >> >> >> >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
                "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [6 0 R] /Resources << /Font << /F1 5 0 R >> >> >>",
                Stream("", Shown),
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
                "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V () /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R /AP << /N 7 0 R >> >>",
                appearance)
            : Pdf(
                "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
                "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [8 0 R 9 0 R] /Resources << /Font << /F1 5 0 R >> >> >>",
                Stream("", Shown),
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
                $"<< /FT /Tx /T (name) /V ({SecretValue}) /DA (/Helv 12 Tf 0 g) /Kids [8 0 R] >>",
                appearance,
                "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 100 280 140] /P 3 0 R /AP << /N 7 0 R >> >>",
                "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 160 280 200] /P 3 0 R /AP << /N 7 0 R >> >>")));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count > 0);
            Assert.All(page.Fields, f => Assert.True(f.HoldsValueCopies));

            Assert.True(await vm.SetFieldValueAsync(page, page.Fields[0], ""));
            await vm.SaveAsCommand.ExecuteAsync(null);

            Assert.StartsWith("Status.Saved", vm.StatusMessage);
            var bytes = File.ReadAllBytes(output);
            Assert.DoesNotContain(SecretValue, Encoding.Latin1.GetString(bytes));
            Assert.All((await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(bytes))[0], w => Assert.False(w.HoldsValueCopies));
        }
        finally { vm.Close(); }
    });

    /// <summary>An editor built from the file raises TextChanged for the text it is built with. Now that a value
    /// equal to the file's is written when the field holds a copy (an appearance, as most filled forms have), that was a
    /// write of an untouched field: closing a document just opened asked to save it. It is no edit.</summary>
    [Fact]
    public Task AnEditorBuiltFromTheFile_IsNoEdit() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var view = services.GetRequiredService<DocumentView>();
        var window = new Window { Width = 1200, Height = 900, Content = view };
        window.Show();
        var vm = (MainViewModel)view.DataContext!;
        try
        {
            await vm.OpenPathAsync(temp.Write("in.pdf", Pdf(
                "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
                "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [6 0 R] /Resources << /Font << /F1 5 0 R >> >> >>",
                Stream("", Shown),
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
                "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V (Alpha) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R /AP << /N 7 0 R >> >>",
                Stream("/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ", "BT /Helv 12 Tf 4 14 Td (Alpha) Tj ET"))));
            TextBox? editor = null;
            await Ui.WaitUntilAsync(() => (editor = view.GetVisualDescendants().OfType<FieldLayer>()
                .SelectMany(l => l.Children.OfType<TextBox>()).FirstOrDefault()) is not null, window, 30_000);
            Assert.True(vm.Pages[0].Fields[0].HoldsValueCopies);
            Ui.Settle(window); // TextChanged is raised from the dispatcher
            Assert.Equal("Alpha", editor!.Text);

            Assert.False(await vm.NeedsClosePromptAsync());
            Assert.False(vm.HasUnsavedChanges);

            editor.Text = "Beta"; // typed: an edit
            Ui.Settle(window);
            Assert.True(vm.HasUnsavedChanges);
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A page with one widget (<paramref name="widget"/>, object 6, its appearance object 7 drawing
    /// <paramref name="drawn"/>), Helvetica as /Helv (object 5), and whatever <paramref name="extra"/> objects follow (8
    /// on).</summary>
    private static byte[] OneWidget(string widget, string drawn, params string[] extra) => OneWidgetWith("", widget, drawn, extra);

    /// <summary><see cref="OneWidget"/>, <paramref name="catalogExtra"/> written into the catalog.</summary>
    private static byte[] OneWidgetWith(string catalogExtra, string widget, string drawn, params string[] extra) => Pdf([
        $"<< /Type /Catalog /Pages 2 0 R{catalogExtra} /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
        "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [6 0 R] /Resources << /Font << /F1 5 0 R >> >> >>",
        Stream("", Shown),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        widget,
        Stream("/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ", $"BT /Helv 12 Tf 4 14 Td ({drawn}) Tj ET"),
        .. extra]);

    /// <summary>The document view in a window with <paramref name="pdf"/> open, once its field editor is built.</summary>
    private static async Task<(Window Window, DocumentView View, MainViewModel Vm)> ShowAsync(ServiceProvider services, TempFolder temp, byte[] pdf)
    {
        var view = services.GetRequiredService<DocumentView>();
        var window = new Window { Width = 1200, Height = 900, Content = view };
        window.Show();
        var vm = (MainViewModel)view.DataContext!;
        await vm.OpenPathAsync(temp.Write("in.pdf", pdf));
        await Ui.WaitUntilAsync(() => Editors<Control>(view).Any(c => c is TextBox or ComboBox), window, 30_000);
        Ui.Settle(window); // TextChanged and SelectionChanged are raised from the dispatcher
        return (window, view, vm);
    }

    private static IEnumerable<T> Editors<T>(DocumentView view) where T : Control =>
        view.GetVisualDescendants().OfType<FieldLayer>().SelectMany(l => l.Children.OfType<T>());

    /// <summary>Focus moved from the field to the Save button (a press on it), and every write it started done.</summary>
    private static async Task LeaveAsync(DocumentView view, Window window, MainViewModel vm)
    {
        var save = view.GetVisualDescendants().OfType<Button>().First(b => ReferenceEquals(b.Command, vm.SaveCommand));
        save.Focusable = true;
        Assert.True(save.Focus());
        Ui.Settle(window);
        Assert.True(await vm.FlushFieldEditAsync());
        Ui.Settle(window);
    }

    private static byte[] Source(MainViewModel vm) =>
        ((PdfDocumentSession)typeof(MainViewModel).GetField("_session", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(vm)!).GetSource(vm.Pages[0].SourceDocumentId);

    /// <summary>A currency or percent field shows its formatted value and, on
    /// focus, the raw one ("1.234,50" for "EUR 1.234,50"). TextChanged for that arrives from the dispatcher after the
    /// editor's guard is reset, so the r28 "touched" guard took it for typed: the value equal to the file's was written
    /// because the field has an appearance, which went; an undo step, and the close asked to save. Focusing and leaving
    /// the field is no edit.</summary>
    [Theory]
    [InlineData("AFNumber_Format(2, 0, 0, 0, \"EUR \", true);", "1234.5")]
    [InlineData("AFNumber_Format(2, 0, 0, 0, \"EUR \", true);", "1234.567")] // shown rounded: not rewritten rounded
    [InlineData("AFPercent_Format(2, 0);", "0.25")]
    [InlineData("AFPercent_Format(2, 0);", "TBD %")] // not a number; focused as "TBD"
    public Task FocusingAndLeavingAFormattedField_IsNoEdit(string format, string value) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var original = OneWidget($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (amount) /V ({value}) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] " +
                                 $"/P 3 0 R /AP << /N 7 0 R >> /AA << /F << /S /JavaScript /JS ({format}) >> >> >>", value);
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            var editor = Editors<TextBox>(view).Single();
            Assert.True(vm.Pages[0].Fields[0].HoldsValueCopies);
            Assert.NotEqual(FieldFormat.None, vm.Pages[0].Fields[0].Format);
            var shown = editor.Text;

            Assert.True(editor.Focus());
            Ui.Settle(window);
            Assert.NotEqual(shown, editor.Text); // the raw value, for editing
            await LeaveAsync(view, window, vm);

            Assert.Equal(shown, editor.Text);
            Assert.False(vm.HasUnsavedChanges);
            Assert.False(await vm.NeedsClosePromptAsync());
            Assert.False(vm.UndoCommand.CanExecute(null));
            Assert.Equal(original, Source(vm)); // the appearance kept: the source as opened
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A combo box with an appearance and a list box with selected indices, as
    /// built from the file: no SelectionChanged write for the choice they are built with (r28 now writes a value equal to
    /// the file's when the field holds a copy).</summary>
    [Theory]
    [InlineData("/Ff 131072 /V (Beta) /AP << /N 7 0 R >>")] // combo box, appearance
    [InlineData("/V (Beta) /I [1]")] // list box, selected indices
    [InlineData("/Ff 131072 /V (Beta) /I [1] /AP << /N 7 0 R >>")] // both
    public Task AChoiceBuiltFromTheFile_IsNoEdit(string entries) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var original = OneWidget($"<< /Type /Annot /Subtype /Widget /FT /Ch /T (pick) /Opt [(Alpha) (Beta)] {entries} /DA (/Helv 12 Tf 0 g) " +
                                 "/Rect [20 100 280 140] /P 3 0 R >>", "Beta");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            var combo = Editors<ComboBox>(view).Single();
            Assert.True(vm.Pages[0].Fields[0].HoldsValueCopies);
            Assert.Equal("Beta", combo.SelectedItem);
            Assert.True(await vm.FlushFieldEditAsync());
            Ui.Settle(window);

            Assert.False(vm.HasUnsavedChanges);
            Assert.False(vm.UndoCommand.CanExecute(null));
            Assert.Equal(original, Source(vm));

            Assert.True(combo.Focus()); // focused and left with its choice: no edit either
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);
            Assert.False(vm.HasUnsavedChanges);
            Assert.Equal(original, Source(vm));

            combo.SelectedItem = "Alpha"; // chosen: an edit
            Ui.Settle(window);
            Assert.True(await vm.FlushFieldEditAsync());
            Assert.True(vm.HasUnsavedChanges);
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A field shown empty that still holds a copy of a value (an appearance an
    /// older release's clear left, a value in a stream that cannot be read, a list box's selected indices with no /V):
    /// the user's clear raises no change, so tabbing out, Enter or leaving the list wrote nothing and the saved file kept
    /// the old value. Leaving it, or Enter, writes it as shown: the copy goes.</summary>
    [Theory]
    [InlineData("cleared by an older release", "leave")]
    [InlineData("cleared by an older release", "enter")]
    [InlineData("an unreadable stream value", "leave")]
    [InlineData("selected indices only", "leave")]
    public Task AFieldShownEmptyHoldingACopy_IsWrittenWhenLeft(string kind, string how) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var hex = Convert.ToHexString(Encoding.Latin1.GetBytes(SecretValue)) + ">";
        var original = kind switch
        {
            "cleared by an older release" => OneWidget("<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V () /DA (/Helv 12 Tf 0 g) " +
                                                       "/Rect [20 100 280 140] /P 3 0 R /AP << /N 7 0 R >> >>", SecretValue),
            "an unreadable stream value" => OneWidget("<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V 8 0 R /DA (/Helv 12 Tf 0 g) " +
                                                      "/Rect [20 100 280 140] /P 3 0 R >>", "unused",
                                                      Stream("/Filter /ASCIIHexDecode ", hex)),
            _ => OneWidget("<< /Type /Annot /Subtype /Widget /FT /Ch /T (name) /Opt [(Alpha) (Beta)] /I [1] /DA (/Helv 12 Tf 0 g) " +
                           "/Rect [20 100 280 140] /P 3 0 R >>", "unused"),
        };
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            var field = vm.Pages[0].Fields[0];
            Assert.True(field.HoldsValueCopies);
            Assert.True(string.IsNullOrEmpty(field.Value)); // shown empty
            Assert.False(vm.HasUnsavedChanges); // built: no edit

            if (kind == "selected indices only")
                Assert.True(Editors<ComboBox>(view).Single().Focus());
            else
            {
                var editor = Editors<TextBox>(view).Single();
                Assert.True(editor.Focus());
                Ui.Settle(window);
                if (how == "enter")
                {
                    editor.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
                    Ui.Settle(window);
                }
            }
            Ui.Settle(window);
            if (how == "enter") Assert.True(await vm.FlushFieldEditAsync()); // the focus stays in the field
            else await LeaveAsync(view, window, vm);

            Assert.True(vm.HasUnsavedChanges); // written: the copy dropped
            await vm.SaveAsCommand.ExecuteAsync(null);
            Assert.StartsWith("Status.Saved", vm.StatusMessage);
            var bytes = File.ReadAllBytes(output);
            Assert.DoesNotContain(SecretValue, Encoding.Latin1.GetString(bytes));
            Assert.DoesNotContain(hex, Encoding.Latin1.GetString(bytes));
            Assert.DoesNotMatch(@"/I\s*\[", Encoding.Latin1.GetString(bytes)); // no selected indices
            Assert.All((await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(bytes))[0], w => Assert.False(w.HoldsValueCopies));
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>The save took the version on the UI thread, but the build read the session
    /// later on the thread pool, and undo is not busy-gated: an undo while the save was building, then a redo, left a
    /// file holding the undone state with the version taken for saved (no unsaved changes). The save builds a copy of the
    /// document as it is when it starts.</summary>
    [Fact]
    public Task UndoWhileSaving_ThenRedo_TheFileHoldsWhatIsTakenForSaved() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var real = TestHost.Build();
        var hold = Held<IPdfPageService>(real, nameof(IPdfPageService.BuildFromSessionAsync), out var started, out var release, deferred: true);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", FieldKinds()));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 3);
            Assert.True(await vm.SetFieldValueAsync(page, page.Fields[0], SecretValue)); // the edit to save

            var saving = vm.SaveAsCommand.ExecuteAsync(null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60)); // the build called, not run yet
            await vm.UndoCommand.ExecuteAsync(null); // undo is not busy-gated
            release.SetResult();
            await saving;
            await vm.RedoCommand.ExecuteAsync(null);

            Assert.StartsWith("Status.Saved", vm.StatusMessage);
            var saved = (await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(File.ReadAllBytes(output)))[0][0].Value;
            Assert.Equal(SecretValue, saved); // the document as it was when the save started
            Assert.False(vm.HasUnsavedChanges); // and that is what the window shows again
        }
        finally
        {
            release.TrySetResult();
            vm.Close();
        }
    });

    /// <summary>Field writes are not busy operations (no overlay while typing), so Enter in a
    /// field under the overlay of an extract wrote while the extract built the sources: the output could hold the value
    /// before the edit while the window showed it made. A field write is refused while a busy operation runs, and said
    /// so; the extract holds the document as it was.</summary>
    [Fact]
    public Task EnterInAFieldDuringAnExtract_IsRefused() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var real = TestHost.Build();
        var hold = Held<IPdfPageService>(real, nameof(IPdfPageService.BuildFromSessionAsync), out var started, out var release, deferred: true);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var (window, view, vm) = await ShowAsync(services, temp, FieldKinds());
        try
        {
            var editor = Editors<TextBox>(view).First();
            Assert.Equal("Alpha", editor.Text);
            vm.SelectedPage = vm.Pages[0];
            var extracting = vm.ExtractSelectedCommand.ExecuteAsync(null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(vm.IsBusy);

            Assert.True(editor.Focus());
            Ui.Settle(window);
            editor.Text = SecretValue; // typed under the overlay
            Ui.Settle(window);
            editor.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
            Ui.Settle(window);
            await vm.FlushFieldEditAsync(); // the write Enter started, refused
            Ui.Settle(window);
            Assert.Equal("Status.FieldBusy", vm.StatusMessage);
            await Ui.WaitUntilAsync(() => Editors<TextBox>(view).FirstOrDefault()?.Text == "Alpha", window); // shows what the file holds

            release.SetResult();
            await extracting;
            var forms = services.GetRequiredService<IPdfFormService>();
            Assert.Equal("Alpha", (await forms.ReadAllWidgetsAsync(File.ReadAllBytes(output)))[0][0].Value);
            Assert.Equal("Alpha", (await forms.ReadAllWidgetsAsync(Source(vm)))[0][0].Value); // nothing written
            Assert.True(vm.HasUnsavedChanges); // the value typed, not written: closing asks
        }
        finally
        {
            release.TrySetResult();
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A field write that drops an appearance another part of the document still
    /// refers to (here a catalog entry) is kept, and the status bar says the file may still hold the old value.</summary>
    [Fact]
    public Task AFieldWriteLeavingTheOldAppearanceReferred_IsTold() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        var widget = $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V ({SecretValue}) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R /AP << /N 7 0 R >> >>";
        await vm.OpenPathAsync(temp.Write("in.pdf", OneWidget(widget, SecretValue)));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 1);
            Assert.True(await vm.SetFieldValueAsync(page, page.Fields[0], ""));
            Assert.NotEqual("Status.FieldCopyMayRemain", vm.StatusMessage); // dropped and gone
        }
        finally { vm.Close(); }

        vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("referred.pdf", OneWidgetWith(" /Extra 7 0 R", widget, SecretValue)));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 1);
            Assert.True(await vm.SetFieldValueAsync(page, page.Fields[0], ""));
            Assert.Equal("Status.FieldCopyMayRemain", vm.StatusMessage);
            Assert.Equal("", page.Fields[0].Value); // written all the same
        }
        finally { vm.Close(); }
    });

    /// <summary>A page with one widget (<paramref name="widget"/>, object 6), Helvetica as /Helv (object 5), the
    /// AcroForm with <paramref name="acroExtra"/> and the catalog with <paramref name="catalogExtra"/>, and whatever
    /// <paramref name="extra"/> objects follow (7 on).</summary>
    private static byte[] OneWidgetIn(string acroExtra, string catalogExtra, string widget, params string[] extra) => Pdf([
        $"<< /Type /Catalog /Pages 2 0 R{catalogExtra} /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >>{acroExtra} >> >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
        "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [6 0 R] /Resources << /Font << /F1 5 0 R >> >> >>",
        Stream("", Shown),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        widget,
        .. extra]);

    /// <summary>A date or number field holding a value that is not one ("TBD"),
    /// another such value typed: the r29 guard took it for the file's value (both unparseable: null == null), so nothing
    /// was written or flagged, and leaving showed the field empty while the file kept "TBD". It is written and flagged
    /// invalid, as before r29, and the window shows what was typed.</summary>
    [Theory]
    [InlineData("AFDate_FormatEx(\"dd/mm/yyyy\");")]
    [InlineData("AFNumber_Format(2, 0, 0, 0, \"\", true);")]
    public Task AnotherUnparseableValueTyped_IsWrittenAndFlagged(string format) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var original = OneWidgetIn("", "", "<< /Type /Annot /Subtype /Widget /FT /Tx /T (when) /V (TBD) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] " +
                                           $"/P 3 0 R /AA << /F << /S /JavaScript /JS ({format}) >> >> >>");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            var editor = Editors<TextBox>(view).Single();
            Assert.NotEqual(FieldFormat.None, vm.Pages[0].Fields[0].Format);
            Assert.Equal("TBD", editor.Text);

            Assert.True(editor.Focus());
            Ui.Settle(window);
            editor.Text = "N/A"; // typed: not a date or a number either
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);

            Assert.Equal("N/A", editor.Text); // not shown empty
            Assert.Contains("invalid", editor.Classes);
            Assert.True(vm.HasUnsavedChanges);
            Assert.Equal("N/A", (await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(Source(vm)))[0][0].Value);
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A blank field of a hybrid XFA form whose data holds no
    /// value for it, and a blank field with the empty appearance forms are made with, counted as holding a copy: leaving
    /// it wrote it (all of the XFA dropped, an undo step, the close asking). Neither is written now. A blank field the XFA
    /// data holds a value for still is, and the saved file keeps no copy of that value.</summary>
    [Theory]
    [InlineData("blank XFA form", false)]
    [InlineData("empty appearance", false)]
    [InlineData("XFA holding its value", true)]
    public Task ABlankFieldLeft_IsWrittenOnlyWhenACopyMayShowAValue(string kind, bool written) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var data = kind == "XFA holding its value" ? $"<name>{SecretValue}</name>" : "<name/>";
        var xfa = Stream("", $"<xfa:datasets xmlns:xfa=\"http://www.xfa.org/schema/xfa-data/1.0/\"><xfa:data><form>{data}</form></xfa:data></xfa:datasets>");
        var original = kind == "empty appearance"
            ? OneWidgetIn("", "", "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V () /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R /AP << /N 7 0 R >> >>",
                Stream("/Type /XObject /Subtype /Form /BBox [0 0 260 40] ", "/Tx BMC EMC"))
            : OneWidgetIn(" /XFA [(datasets) 7 0 R]", "", "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R >>", xfa);
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            var field = vm.Pages[0].Fields[0];
            Assert.True(string.IsNullOrEmpty(field.Value)); // shown empty
            Assert.Equal(written, field.HoldsValueCopies);

            Assert.True(Editors<TextBox>(view).Single().Focus());
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);

            Assert.Equal(written, vm.HasUnsavedChanges);
            Assert.Equal(written, vm.UndoCommand.CanExecute(null));
            if (!written)
            {
                Assert.Equal(original, Source(vm)); // the XFA and the appearance kept: the source as opened
                return;
            }
            await vm.SaveAsCommand.ExecuteAsync(null);
            Assert.StartsWith("Status.Saved", vm.StatusMessage);
            Assert.DoesNotContain(SecretValue, Encoding.Latin1.GetString(File.ReadAllBytes(output)));
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>Deleting a field whose form's XFA data is referred to from elsewhere is
    /// refused (r29); the refusal was told in English whatever the app's language. It is told by its key.</summary>
    [Fact]
    public Task AFieldDeleteRefusedForReferredXfa_IsToldInTheUsersLanguage() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        var xfa = Stream("", $"<xfa:datasets xmlns:xfa=\"http://www.xfa.org/schema/xfa-data/1.0/\"><xfa:data><form><name>{SecretValue}</name></form></xfa:data></xfa:datasets>");
        var original = OneWidgetIn(" /XFA [(datasets) 7 0 R]", " /Extra 7 0 R",
            $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V ({SecretValue}) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R >>", xfa);
        await vm.OpenPathAsync(temp.Write("in.pdf", original));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 1);
            vm.SelectField(page, page.Fields[0].AnnotIndex, toggle: false);

            await vm.DeleteSelectedFieldsCommand.ExecuteAsync(null);

            Assert.Equal("Status.FieldDeleteRetained", vm.StatusMessage);
            await WaitAsync(() => page.Fields.Count == 1); // not deleted
            Assert.False(vm.HasUnsavedChanges);
        }
        finally { vm.Close(); }
    });

    /// <summary>A number field holding 90000, 0 typed over it and left (0 written). The editor
    /// kept the value it was built with: focused again it showed 90000 with the field still "touched", so leaving it
    /// wrote 90000 back over the 0 (the value removed, restored with no notice). Focus shows the value written, untouched:
    /// the file keeps 0.</summary>
    [Fact]
    public Task AValueWrittenThenFocusedAgain_IsNotWrittenBackOver() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var original = OneWidgetIn("", "", "<< /Type /Annot /Subtype /Widget /FT /Tx /T (amount) /V (90000) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] " +
                                           "/P 3 0 R /AA << /F << /S /JavaScript /JS (AFNumber_Format(0, 0, 0, 0, \"\", true);) >> >> >>");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            var forms = services.GetRequiredService<IPdfFormService>();
            var editor = Editors<TextBox>(view).Single();
            Assert.Equal(FieldFormat.Number, vm.Pages[0].Fields[0].Format);

            Assert.True(editor.Focus());
            Ui.Settle(window);
            editor.Text = "0";
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);
            Assert.Equal("0", (await forms.ReadAllWidgetsAsync(Source(vm)))[0][0].Value);

            Assert.True(editor.Focus()); // focused again, nothing typed
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);

            Assert.Equal("0", (await forms.ReadAllWidgetsAsync(Source(vm)))[0][0].Value); // not 90000 again
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A parent "p" holding a value, with a named kid "a" and an unnamed widget whose
    /// appearance draws the parent's value. Writing "a" took the parent's /V away and left that appearance (the value in
    /// the file, drawn by viewers), and the app's check after the write looked only at widgets named "p.a". The write
    /// drops it, and the app keeps a write only when no widget of a field above that showed a value still holds a copy.</summary>
    [Fact]
    public Task AFieldUnderAParentsValue_IsWrittenWithNoCopyLeftInTheParentsWidgets() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var vm = services.GetRequiredService<MainViewModel>();
        var original = Pdf([
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> /DA (/Helv 12 Tf 0 g) >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
            "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [7 0 R 8 0 R] /Resources << /Font << /F1 5 0 R >> >> >>",
            Stream("", Shown),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /FT /Tx /T (p) /V ({SecretValue}) /Kids [7 0 R 8 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /T (a) /Parent 6 0 R /Rect [20 100 280 140] /P 3 0 R >>",
            "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 200 280 240] /P 3 0 R /AP << /N 9 0 R >> >>",
            Stream("/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ", $"BT /Helv 12 Tf ({SecretValue}) Tj ET")]);
        await vm.OpenPathAsync(temp.Write("in.pdf", original));
        try
        {
            var page = vm.Pages[0];
            await WaitAsync(() => page.Fields.Count == 2);
            var a = page.Fields.Single(f => f.Name == "p.a");
            Assert.Equal(SecretValue, page.Fields.Single(f => f.Name == "p").Value);

            Assert.True(await vm.SetFieldValueAsync(page, a, "new"));

            Assert.DoesNotContain(SecretValue, WithStreamsInflated(Source(vm)));
            Assert.All(page.Fields, f => Assert.False(f.HoldsValueCopies));
        }
        finally { vm.Close(); }
    });

    /// <summary>A number field holding 90000, 0 typed and left (its write held),
    /// focused again before the write lands, and left again. The editor was still "touched" and focus showed 90000 (the
    /// widget listed was not refreshed yet): TextChanged queued 90000, written back over the 0. Every focus starts
    /// untouched, from the value last handed off: the file holds 0.</summary>
    [Fact]
    public Task AValueFocusedAgainBeforeItsWriteLands_IsNotWrittenBackOver() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        var hold = Held<IPdfFormService>(real, nameof(IPdfFormService.FillAndCalculateAsync), out var started, out var release);
        using var services = TestHost.Build(s =>
        {
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var original = OneWidgetIn("", "", "<< /Type /Annot /Subtype /Widget /FT /Tx /T (amount) /V (90000) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] " +
                                           "/P 3 0 R /AA << /F << /S /JavaScript /JS (AFNumber_Format(0, 0, 0, 0, \"\", true);) >> >> >>");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            var editor = Editors<TextBox>(view).Single();
            var save = view.GetVisualDescendants().OfType<Button>().First(b => ReferenceEquals(b.Command, vm.SaveCommand));
            save.Focusable = true;

            Assert.True(editor.Focus());
            Ui.Settle(window);
            editor.Text = "0";
            Ui.Settle(window);
            Assert.True(save.Focus()); // left: the write of 0 starts, held
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60));

            Assert.True(editor.Focus()); // back before it lands, nothing typed
            Ui.Settle(window);
            Assert.Equal("0", editor.Text); // the value handed off, not the one listed
            Assert.True(save.Focus());
            Ui.Settle(window);
            release.SetResult();
            Assert.True(await vm.FlushFieldEditAsync());
            Ui.Settle(window);

            Assert.Equal("0", (await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(Source(vm)))[0][0].Value); // not 90000 again
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A number field with widgets A and B on one page. 5 typed in A
    /// and left (written), then cleared in B and left (written). A kept the 5 it handed off until a listing held 5 again:
    /// focus showed 5 while the file held nothing, and 5 typed again in A was taken for the field's value, not written.
    /// The value handed off is dropped when its write is done: A shows the file's value, and 5 typed again is written.
    /// With two decimals, leaving A showed "5,00", and that text, raised later, was handed off
    /// again after the write: A still showed 5 and kept 5 typed again from being written.</summary>
    [Theory]
    [InlineData("AFNumber_Format(0, 0, 0, 0, \"\", true);", "5")]
    [InlineData("AFNumber_Format(2, 0, 0, 0, \"\", true);", "5,00")]
    public Task AValueClearedInAnotherWidgetOfTheField_IsShownAndTypedAgainInTheFirst(string format, string left) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var original = Pdf(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
            "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [7 0 R 8 0 R] /Resources << /Font << /F1 5 0 R >> >> >>",
            Stream("", Shown),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /FT /Tx /T (amount) /DA (/Helv 12 Tf 0 g) /Kids [7 0 R 8 0 R] " +
            $"/AA << /F << /S /JavaScript /JS ({format}) >> >> >>",
            "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 100 280 140] /P 3 0 R >>",
            "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 160 280 200] /P 3 0 R >>");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            async Task<IEnumerable<string>> ValuesAsync() =>
                (await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(Source(vm)))[0].Select(w => w.Value ?? "");
            var editors = Editors<TextBox>(view).ToList();
            Assert.Equal(2, editors.Count);
            var (a, b) = (editors[0], editors[1]);

            Assert.True(a.Focus());
            Ui.Settle(window);
            a.Text = "5";
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);
            Assert.Equal(["5", "5"], await ValuesAsync());
            Assert.Equal(left, a.Text);

            Assert.True(b.Focus());
            Ui.Settle(window);
            b.Text = "";
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);
            Assert.Equal(["", ""], await ValuesAsync());
            Assert.Equal([a, b], Editors<TextBox>(view)); // the same editors: none rebuilt
            Assert.Equal("", a.Text); // shown as the write lands, before A is focused

            Assert.True(a.Focus());
            Ui.Settle(window);
            Assert.Equal("", a.Text); // what the file holds, not the 5 A handed off before
            a.Text = "5";
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);
            Assert.Equal(["5", "5"], await ValuesAsync()); // written
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>An empty field, a value typed and left (its write
    /// held), focused again before the write lands, the write landing. The editor dropped the value it handed off but
    /// kept the widget listed before the write (empty): the value cleared at once, or by Backspace, was taken for the
    /// field's value, so nothing was written and the file (and Save) kept the value. The flush lists the field: the
    /// clear is written.</summary>
    [Theory]
    [InlineData(SecretValue, "at once")]
    [InlineData("5", "backspace")]
    public Task AValueClearedAfterItsWriteLandsWhileFocusedAgain_IsWritten(string value, string how) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var real = TestHost.Build();
        var hold = Held<IPdfFormService>(real, nameof(IPdfFormService.FillAndCalculateAsync), out var started, out var release);
        using var services = TestHost.Build(s =>
        {
            hold(s);
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var original = OneWidgetIn("", "", "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V () /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R >>");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            var forms = services.GetRequiredService<IPdfFormService>();
            var editor = Editors<TextBox>(view).Single();
            var save = view.GetVisualDescendants().OfType<Button>().First(b => ReferenceEquals(b.Command, vm.SaveCommand));
            save.Focusable = true;

            Assert.True(editor.Focus());
            Ui.Settle(window);
            editor.Text = value;
            Ui.Settle(window);
            Assert.True(save.Focus()); // left: the write starts, held
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(editor.Focus()); // back before it lands
            Ui.Settle(window);
            release.SetResult();
            Assert.True(await vm.FlushFieldEditAsync());
            Ui.Settle(window);
            Assert.Equal(value, (await forms.ReadAllWidgetsAsync(Source(vm)))[0][0].Value); // landed

            if (how == "at once")
                editor.Text = ""; // select all, delete
            else
            {
                editor.CaretIndex = editor.Text!.Length;
                editor.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Back });
            }
            Ui.Settle(window);
            Assert.Equal("", editor.Text);
            await LeaveAsync(view, window, vm);

            Assert.Equal("", (await forms.ReadAllWidgetsAsync(Source(vm)))[0][0].Value ?? "");
            await vm.SaveAsCommand.ExecuteAsync(null);
            Assert.StartsWith("Status.Saved", vm.StatusMessage);
            var bytes = File.ReadAllBytes(output);
            Assert.Equal("", (await forms.ReadAllWidgetsAsync(bytes))[0][0].Value ?? "");
            if (value == SecretValue) Assert.DoesNotContain(SecretValue, WithStreamsInflated(bytes));
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A number field holding 5, cleared and left (its write held), focused again before the write lands,
    /// 5 typed (its write queued behind it). When the first flush returned, the editor took what was typed since for
    /// untouched (the flush of the first leave ended "touched"): the field cleared again was taken for the empty value
    /// focus showed, and not written. A focus since the leave owns the editor: the clear is written.</summary>
    [Fact]
    public Task AValueTypedWhenFocusedAgainDuringAWrite_IsClearedAfterIt() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        var hold = Held<IPdfFormService>(real, nameof(IPdfFormService.FillAndCalculateAsync), out var started, out var release);
        using var services = TestHost.Build(s =>
        {
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var original = OneWidgetIn("", "", "<< /Type /Annot /Subtype /Widget /FT /Tx /T (amount) /V (5) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] " +
                                           "/P 3 0 R /AA << /F << /S /JavaScript /JS (AFNumber_Format(2, 0, 0, 0, \"\", true);) >> >> >>");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            var forms = services.GetRequiredService<IPdfFormService>();
            var editor = Editors<TextBox>(view).Single();
            var save = view.GetVisualDescendants().OfType<Button>().First(b => ReferenceEquals(b.Command, vm.SaveCommand));
            save.Focusable = true;

            Assert.True(editor.Focus());
            Ui.Settle(window);
            editor.Text = "";
            Ui.Settle(window);
            Assert.True(save.Focus()); // left: the write of "" starts, held
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(editor.Focus()); // back before it lands
            Ui.Settle(window);
            editor.Text = "5";
            Ui.Settle(window);
            release.SetResult();
            Assert.True(await vm.FlushFieldEditAsync()); // "", then 5
            Ui.Settle(window);
            Assert.Equal("5", (await forms.ReadAllWidgetsAsync(Source(vm)))[0][0].Value);

            editor.Text = ""; // still focused: cleared again
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);

            Assert.Equal("", (await forms.ReadAllWidgetsAsync(Source(vm)))[0][0].Value ?? "");
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A plain (or date) field with widgets A and B on one page, a value
    /// typed in A and left, cleared in B and left. A's editor is not rebuilt, and focus reset its text only for number
    /// fields: A showed the value removed. Focus shows the file's value; the value typed again in A is written.</summary>
    [Theory]
    [InlineData("", SecretValue)]
    [InlineData(" /AA << /F << /S /JavaScript /JS (AFDate_FormatEx(\"dd/mm/yyyy\");) >> >>", "02/01/2024")]
    public Task AValueClearedInAnotherWidgetOfAnUnformattedField_IsShownInTheFirst(string format, string value) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var original = Pdf(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
            "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [7 0 R 8 0 R] /Resources << /Font << /F1 5 0 R >> >> >>",
            Stream("", Shown),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /FT /Tx /T (name) /DA (/Helv 12 Tf 0 g) /Kids [7 0 R 8 0 R]{format} >>",
            "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 100 280 140] /P 3 0 R >>",
            "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 160 280 200] /P 3 0 R >>");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            async Task<IEnumerable<string>> ValuesAsync() =>
                (await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(Source(vm)))[0].Select(w => w.Value ?? "");
            Assert.Equal(format.Length == 0 ? FieldFormat.None : FieldFormat.Date, vm.Pages[0].Fields[0].Format);
            var editors = Editors<TextBox>(view).ToList();
            Assert.Equal(2, editors.Count);
            var (a, b) = (editors[0], editors[1]);

            Assert.True(a.Focus());
            Ui.Settle(window);
            a.Text = value;
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);
            Assert.Equal([value, value], await ValuesAsync());

            Assert.True(b.Focus());
            Ui.Settle(window);
            Assert.Equal(value, b.Text); // the value written through A
            b.Text = "";
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);
            Assert.Equal(["", ""], await ValuesAsync());
            Assert.Equal([a, b], Editors<TextBox>(view)); // the same editors: none rebuilt
            Assert.Equal("", a.Text); // shown as the write lands, before A is focused

            var before = Source(vm);
            Assert.True(a.Focus());
            Ui.Settle(window);
            Assert.Equal("", a.Text); // what the file holds, not the value removed
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);
            Assert.Same(before, Source(vm)); // focus wrote nothing, not even the same value

            Assert.True(a.Focus());
            Ui.Settle(window);
            a.Text = value;
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);
            Assert.Equal([value, value], await ValuesAsync()); // written
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A formatted field holding a value, widgets A and B (one page, or
    /// one on each page). A value typed in A and left (its write held), B focused (it shows the value before) and cleared
    /// (or changed), the write released, B left, Save. A's write and then B's landed in A's flush; A then showed the text
    /// typed, formatted ("31.337,00"), and Avalonia raised TextChanged for that text later, from the dispatcher: A handed
    /// off the value typed again, and the next flush (Save) wrote it back over B's clear, with B showing it empty. An editor
    /// hands off only what the user changed, and after a flush shows the file's value: the file, and the file saved, hold
    /// what B was given, and the value typed in A is nowhere in the saved bytes.</summary>
    [Theory]
    [InlineData("AFNumber_Format(2, 0, 0, 0, \"\", true);", "9", "5", "", "", false)]
    [InlineData("AFNumber_Format(2, 0, 0, 0, \"\", true);", "9", "31337", "", "", false)]
    [InlineData("AFNumber_Format(0, 0, 0, 0, \"\", true);", "9", "31337", "", "", false)] // shown "31.337"
    [InlineData("AFNumber_Format(2, 0, 0, 0, \"EUR \", true);", "9", "31337", "", "", false)]
    [InlineData("AFNumber_Format(2, 0, 0, 0, \"\", true);", "9", "31337", "7", "7,00", false)] // changed, not cleared
    [InlineData("AFDate_FormatEx(\"dd/mm/yyyy\");", "01/01/2020", "2/1/2024", "", "", false)] // shown "02/01/2024"
    [InlineData("AFNumber_Format(2, 0, 0, 0, \"\", true);", "9", "31337", "", "", true)] // B on the second page
    public Task AValueTypedInOneWidgetAndClearedInAnotherDuringItsWrite_IsNotWrittenBack(string format, string held, string typed,
        string inB, string shownAfter, bool otherPage) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var real = TestHost.Build();
        var hold = Held<IPdfFormService>(real, nameof(IPdfFormService.FillAndCalculateAsync), out var started, out var release);
        using var services = TestHost.Build(s =>
        {
            hold(s);
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var original = Pdf(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>",
            otherPage ? "<< /Type /Pages /Kids [3 0 R 9 0 R] /Count 2 /MediaBox [0 0 300 120] >>" : "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
            $"<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [7 0 R{(otherPage ? "" : " 8 0 R")}] /Resources << /Font << /F1 5 0 R >> >> >>",
            Stream("", Shown),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /FT /Tx /T (amount) /V ({held}) /DA (/Helv 12 Tf 0 g) /Kids [7 0 R 8 0 R] /AA << /F << /S /JavaScript /JS ({format}) >> >> >>",
            "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 20 280 50] /P 3 0 R >>",
            $"<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 70 280 100] /P {(otherPage ? 9 : 3)} 0 R >>",
            "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [8 0 R] /Resources << /Font << /F1 5 0 R >> >> >>");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            var forms = services.GetRequiredService<IPdfFormService>();
            async Task<IEnumerable<string>> ValuesAsync(byte[] pdf) => (await forms.ReadAllWidgetsAsync(pdf)).SelectMany(p => p).Select(w => w.Value ?? "");
            if (otherPage) vm.IsContinuousView = true; // both pages' editors shown
            IEnumerable<TextBox> Visible() => Editors<TextBox>(view).Where(e => e.IsEffectivelyVisible);
            await Ui.WaitUntilAsync(() => Visible().Count() == 2, window, 30_000);
            Ui.Settle(window);
            var editors = Visible().ToList();
            var (a, b) = otherPage
                ? (editors.Single(e => ReferenceEquals(e.FindAncestorOfType<FieldLayer>()!.Page, vm.Pages[0])),
                   editors.Single(e => ReferenceEquals(e.FindAncestorOfType<FieldLayer>()!.Page, vm.Pages[1])))
                : (editors[0], editors[1]);
            Assert.NotEqual(FieldFormat.None, vm.Pages[0].Fields[0].Format);

            Assert.True(a.Focus());
            Ui.Settle(window);
            a.Text = typed;
            Ui.Settle(window);
            Assert.True(b.Focus()); // A left: its write starts, held
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Ui.Settle(window);
            b.Text = inB; // B showed the value before A's
            Ui.Settle(window);
            release.SetResult();
            await LeaveAsync(view, window, vm); // B's value written in A's flush, after A's
            Ui.Settle(window);

            Assert.All(await ValuesAsync(Source(vm)), v => Assert.Equal(inB, v));
            Assert.All(Editors<TextBox>(view), e => Assert.Equal(shownAfter, e.Text)); // A shows the file's value, not its own
            await vm.SaveAsCommand.ExecuteAsync(null);
            Assert.StartsWith("Status.Saved", vm.StatusMessage);
            var bytes = File.ReadAllBytes(output);
            Assert.All(await ValuesAsync(bytes), v => Assert.Equal(inB, v));
            var field = vm.Pages[0].Fields[0];
            var secret = FieldValueFormatter.ToRaw(field.Format, field.DatePattern, typed)!;
            if (typed.Length > 1) // as stored, and as an appearance draws it
                foreach (var drawn in new[] { secret, FieldValueFormatter.ToDisplay(field.Format, field.Decimals, secret).Replace("€", "").Trim() })
                    Assert.DoesNotContain(drawn, WithStreamsInflated(bytes));
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A field shown empty whose widgets A and B still draw an old value
    /// (a copy beside /V). A value typed in A and left (its write held), B focused (it lists the field as before: empty,
    /// holding a copy), the write landing while B has focus. B kept showing nothing, and leaving it untouched wrote "" (to
    /// drop the copy) over the value A wrote. A write landing is shown in every editor of the field the user is not typing
    /// in, the focused one too: B shows the value, and leaving it writes nothing. B on another page: its editor is rebuilt
    /// as the write lands, and the editor it had focus in, left so, lists the field as it is now: nothing written.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AValueWrittenThroughAnotherWidgetWhileOneIsFocused_IsShownThereAndKeptWhenItIsLeft(bool otherPage) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        var hold = Held<IPdfFormService>(real, nameof(IPdfFormService.FillAndCalculateAsync), out var started, out var release);
        using var services = TestHost.Build(s =>
        {
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var original = Pdf(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>",
            otherPage ? "<< /Type /Pages /Kids [3 0 R 10 0 R] /Count 2 /MediaBox [0 0 300 120] >>" : "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
            $"<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [7 0 R{(otherPage ? "" : " 8 0 R")}] /Resources << /Font << /F1 5 0 R >> >> >>",
            Stream("", Shown),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /FT /Tx /T (name) /V () /DA (/Helv 12 Tf 0 g) /Kids [7 0 R 8 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 20 280 50] /P 3 0 R /AP << /N 9 0 R >> >>",
            $"<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 70 280 100] /P {(otherPage ? 10 : 3)} 0 R /AP << /N 9 0 R >> >>",
            Stream("/Type /XObject /Subtype /Form /BBox [0 0 260 30] /Resources << /Font << /Helv 5 0 R >> >> ", "BT /Helv 12 Tf 4 10 Td (Old) Tj ET"),
            "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [8 0 R] /Resources << /Font << /F1 5 0 R >> >> >>");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            async Task<IEnumerable<string>> ValuesAsync() =>
                (await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(Source(vm))).SelectMany(p => p).Select(w => w.Value ?? "");
            Assert.All(vm.Pages[0].Fields, f => Assert.True(f.HoldsValueCopies));
            if (otherPage) vm.IsContinuousView = true; // both pages' editors shown
            IEnumerable<TextBox> Visible() => Editors<TextBox>(view).Where(e => e.IsEffectivelyVisible);
            await Ui.WaitUntilAsync(() => Visible().Count() == 2, window, 30_000);
            Ui.Settle(window);
            var editors = Visible().ToList();
            var (a, b) = otherPage
                ? (editors.Single(e => ReferenceEquals(e.FindAncestorOfType<FieldLayer>()!.Page, vm.Pages[0])),
                   editors.Single(e => ReferenceEquals(e.FindAncestorOfType<FieldLayer>()!.Page, vm.Pages[1])))
                : (editors[0], editors[1]);

            Assert.True(a.Focus());
            Ui.Settle(window);
            a.Text = "5";
            Ui.Settle(window);
            Assert.True(b.Focus()); // A left: its write starts, held
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Ui.Settle(window);
            Assert.Equal("", b.Text);
            release.SetResult();
            Assert.True(await vm.FlushFieldEditAsync()); // A's write lands, B focused
            Ui.Settle(window);
            Assert.Equal(["5", "5"], await ValuesAsync());

            Assert.All(Visible(), e => Assert.Equal("5", e.Text)); // the value written through A (B, or the editor rebuilt for it)
            await LeaveAsync(view, window, vm); // B left untouched

            Assert.Equal(["5", "5"], await ValuesAsync()); // not cleared
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A number field holding 9, widgets A and B on one page. 5 typed in A and left (its
    /// write held), B cleared, A focused again before the writes land: A's write, then B's clear, land in A's flush. A kept
    /// showing the 5 it handed off while the file held nothing, so 5 typed again was taken for the value shown, not
    /// written. Focused again with nothing typed, A shows the file's value when its flush ends: 5 typed again is written.</summary>
    [Fact]
    public Task AValueClearedInAnotherWidgetWhileTheFirstIsFocusedAgainDuringItsWrite_IsShownAndTypedAgain() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        var hold = Held<IPdfFormService>(real, nameof(IPdfFormService.FillAndCalculateAsync), out var started, out var release);
        using var services = TestHost.Build(s =>
        {
            hold(s);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var original = Pdf(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>",
            "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [7 0 R 8 0 R] /Resources << /Font << /F1 5 0 R >> >> >>",
            Stream("", Shown),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /FT /Tx /T (amount) /V (9) /DA (/Helv 12 Tf 0 g) /Kids [7 0 R 8 0 R] /AA << /F << /S /JavaScript /JS (AFNumber_Format(2, 0, 0, 0, \"\", true);) >> >> >>",
            "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 100 280 140] /P 3 0 R >>",
            "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [20 160 280 200] /P 3 0 R >>");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            async Task<IEnumerable<string>> ValuesAsync() =>
                (await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(Source(vm)))[0].Select(w => w.Value ?? "");
            var editors = Editors<TextBox>(view).ToList();
            Assert.Equal(2, editors.Count);
            var (a, b) = (editors[0], editors[1]);

            Assert.True(a.Focus());
            Ui.Settle(window);
            a.Text = "5";
            Ui.Settle(window);
            Assert.True(b.Focus()); // A left: its write starts, held
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Ui.Settle(window);
            b.Text = "";
            Ui.Settle(window);
            Assert.True(a.Focus()); // B left: its clear queued behind A's write; A focused again before either lands
            Ui.Settle(window);
            Assert.Equal("5,00", a.Text); // the value A handed off
            release.SetResult();
            Assert.True(await vm.FlushFieldEditAsync());
            Ui.Settle(window);
            Assert.Equal(["", ""], await ValuesAsync());

            Assert.Equal("", a.Text); // still focused, nothing typed: the file's value
            a.Text = "5";
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);
            Assert.Equal(["5", "5"], await ValuesAsync()); // written
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A value typed with more decimals than a number field
    /// shows ("1234,567", two decimals) is written as typed; leaving shows it rounded ("1.234,57"), and that text, raised
    /// later, was handed off: the next flush (Save) wrote the rounded value over the one typed. Text shown on leave is no
    /// value typed: the file, and the file saved, hold the value typed.</summary>
    [Fact]
    public Task AValueTypedWithMoreDecimalsThanShown_IsNotRewrittenRounded() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        var output = Path.Combine(temp.Path, "out.pdf");
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(output);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var original = OneWidgetIn("", "", "<< /Type /Annot /Subtype /Widget /FT /Tx /T (amount) /V (9) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] " +
                                           "/P 3 0 R /AA << /F << /S /JavaScript /JS (AFNumber_Format(2, 0, 0, 0, \"\", true);) >> >> >>");
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            var forms = services.GetRequiredService<IPdfFormService>();
            var editor = Editors<TextBox>(view).Single();

            Assert.True(editor.Focus());
            Ui.Settle(window);
            editor.Text = "1234,567";
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);
            Assert.Equal("1.234,57", editor.Text);
            Assert.Equal("1234.567", (await forms.ReadAllWidgetsAsync(Source(vm)))[0][0].Value);

            await vm.SaveAsCommand.ExecuteAsync(null);
            Assert.StartsWith("Status.Saved", vm.StatusMessage);
            Assert.Equal("1234.567", (await forms.ReadAllWidgetsAsync(File.ReadAllBytes(output)))[0][0].Value); // not 1234.57
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A blank list box whose appearance marks a line as selected (a filled area behind
    /// it, or its text in another colour) counted as holding no copy (it draws only options): leaving it kept the old
    /// choice drawn. It counts now, and leaving writes it: no copy is left. Options drawn alike are not written.</summary>
    [Theory]
    [InlineData("0.6 0.75 0.86 rg 1 3 258 14 re f BT /Helv 12 Tf 0 g 2 26 Td (Alpha) Tj 0 -14 Td (Beta) Tj ET", true)]
    [InlineData("BT /Helv 12 Tf 0 g 2 26 Td (Alpha) Tj 1 g 0 -14 Td (Beta) Tj ET", true)]
    [InlineData("BT /Helv 12 Tf 0 g 2 26 Td (Alpha) Tj 0 -14 Td (Beta) Tj ET", false)]
    public Task ABlankListBoxMarkingALine_IsWrittenWhenLeft(string content, bool written) => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var original = OneWidgetIn("", "", "<< /Type /Annot /Subtype /Widget /FT /Ch /T (choice) /Opt [(Alpha) (Beta)] /DA (/Helv 12 Tf 0 g) " +
                                           "/Rect [20 100 280 140] /P 3 0 R /AP << /N 7 0 R >> >>",
            Stream("/Type /XObject /Subtype /Form /BBox [0 0 260 40] /Resources << /Font << /Helv 5 0 R >> >> ", content));
        var (window, view, vm) = await ShowAsync(services, temp, original);
        try
        {
            Assert.Equal(written, vm.Pages[0].Fields[0].HoldsValueCopies);
            Assert.True(Editors<ComboBox>(view).Single().Focus());
            Ui.Settle(window);
            await LeaveAsync(view, window, vm);

            Assert.Equal(written, vm.HasUnsavedChanges);
            Assert.All((await services.GetRequiredService<IPdfFormService>().ReadAllWidgetsAsync(Source(vm)))[0], w => Assert.False(w.HoldsValueCopies));
        }
        finally
        {
            vm.Close();
            window.Close();
        }
    });

    /// <summary>A parent "P" with no value, its field "P.x" on page 1 and 100 000 unnamed
    /// widgets of P on page 2 sharing an appearance that draws text. The check after a write of "P.x" looked up each of
    /// P's widgets among all the page's widgets listed before it (10^10 steps on the UI thread, the field gate held). It
    /// is linear: the write is done in bounded time, and kept (none of P's widgets showed a value). Page 1 is the one
    /// shown: the preview of page 2 (100 000 annotations drawn) is no part of the write.</summary>
    [Fact]
    public Task AFieldUnderAParentWithManyUnnamedWidgets_IsWrittenInBoundedTime() => ui.RunAsync(async () =>
    {
        const int Widgets = 100_000;
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton<IPdfRenderer>(new FirstPageRenderer(real.GetRequiredService<IPdfRenderer>()));
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        var unnamed = string.Concat(Enumerable.Range(0, Widgets).Select(n => "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /Rect [0 0 1 1] /AP 8 0 R >> "));
        var original = Pdf([
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /Helv 5 0 R >> >> /DA (/Helv 12 Tf 0 g) >> >>",
            "<< /Type /Pages /Kids [3 0 R 10 0 R] /Count 2 /MediaBox [0 0 300 300] >>",
            "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [7 0 R] /Resources << /Font << /F1 5 0 R >> >> >>",
            Stream("", Shown),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /FT /Tx /T (P) /Kids [7 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /T (x) /Parent 6 0 R /Rect [20 100 280 140] /P 3 0 R >>",
            "<< /N 9 0 R >>",
            Stream("/Type /XObject /Subtype /Form /BBox [0 0 1 1] /Resources << /Font << /Helv 5 0 R >> >> ", "BT /Helv 1 Tf (Drawn) Tj ET"),
            $"<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Annots [{unnamed}] >>"]);
        var forms = services.GetRequiredService<IPdfFormService>();
        await vm.OpenPathAsync(temp.Write("in.pdf", original));
        try
        {
            var page = vm.Pages[0];
            Assert.Same(page, vm.SelectedPage);
            await WaitAsync(() => page.Fields.Count == 1);
            var x = Assert.Single(page.Fields);
            Assert.Equal("P.x", x.Name);
            var listed = await forms.ReadAllWidgetsAsync(Source(vm));
            Assert.Equal(Widgets, listed[1].Count);
            Assert.All(listed[1], w => Assert.True(w.Name == "P" && w.HoldsValueCopies)); // P's widgets draw text
            var watch = System.Diagnostics.Stopwatch.StartNew();

            Assert.True(await vm.SetFieldValueAsync(page, x, "new"));

            var elapsed = watch.Elapsed;
            TestContext.Current.TestOutputHelper?.WriteLine($"{elapsed.TotalMilliseconds:F0} ms");
            Assert.True(elapsed < TimeSpan.FromSeconds(60), $"took {elapsed}");
            Assert.Equal("new", Assert.Single((await forms.ReadAllWidgetsAsync(Source(vm)))[0]).Value);
        }
        finally { vm.Close(); }
    });

    /// <summary>A page of 50 000 text fields, one of them written (its value landing on the
    /// page, no editor rebuilt). Every editor the user is not typing in shows the file's value again, and each looked its
    /// widget up in the page's list one by one (~N²/2 steps on the UI thread per write). The list is indexed once per
    /// pass: the value is shown in bounded time, in that editor only. The editors are built over a page of widgets
    /// listed directly (no file read, no preview drawn): neither is part of what is measured.</summary>
    [Fact]
    public Task AWriteLandingOnAPageWithManyTextFields_IsShownInBoundedTime() => ui.RunAsync(async () =>
    {
        const int Widgets = 50_000;
        using var services = TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));
        var view = services.GetRequiredService<DocumentView>();
        static PdfFormWidget Widget(int i, string value) => new()
        {
            Name = "f" + i, Type = PdfFormFieldType.Text, PageIndex = 0, AnnotIndex = i, Rect = new PdfRect(0, 0, 0.001, 0.001), Value = value,
        };
        var page = new PageItemViewModel(1, 0) { Fields = Enumerable.Range(0, Widgets).Select(i => Widget(i, "")).ToList() };
        var layer = new FieldLayer { Width = 600, Height = 800, Page = page };
        // Hidden as soon as its editors are built (on its first arrange): 50 000 text boxes laid out took more than
        // the test's time and ~18 GB, and no layout is part of a refresh.
        layer.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Visual.BoundsProperty && layer.Children.Count > 0) layer.IsVisible = false;
        };
        view.Content = layer; // the layer finds its view model on the document view
        var window = new Window { Width = 800, Height = 900, Content = view };
        window.Show();
        try
        {
            await Ui.WaitUntilAsync(() => layer.Children.Count == Widgets, window, 60_000);
            Ui.Settle(window);
            var written = page.Fields.Select(f => f.AnnotIndex == Widgets - 1 ? Widget(Widgets - 1, "new") : f).ToList();
            var watch = System.Diagnostics.Stopwatch.StartNew();

            typeof(PageItemViewModel).GetMethod("SetFieldValues", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(page, [written]); // as a write landing (MainViewModel.Forms.cs)

            var elapsed = watch.Elapsed;
            TestContext.Current.TestOutputHelper?.WriteLine($"refresh: {elapsed.TotalMilliseconds:F0} ms");
            Assert.True(elapsed < TimeSpan.FromSeconds(20), $"took {elapsed}");
            var editors = layer.Children.OfType<TextBox>().ToList();
            Assert.Equal("new", editors[^1].Text);
            Assert.All(editors.Take(Widgets - 1), e => Assert.Equal("", e.Text));
        }
        finally { window.Close(); }
    });

    /// <summary>The form-field listings the app started took no cancellation token: a listing
    /// of minutes (a crafted form) ran on after its tab was closed. Each listing takes one, cancelled when the tab
    /// closes.</summary>
    [Fact]
    public Task AFieldListing_IsCancelledWhenTheTabCloses() => ui.RunAsync(async () =>
    {
        using var temp = new TempFolder();
        using var real = TestHost.Build();
        var (spy, tokens) = TokenSpy.Over(real.GetRequiredService<IPdfFormService>());
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(spy);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
        });
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("in.pdf", OneWidgetIn("", "", "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V (old) /DA (/Helv 12 Tf 0 g) /Rect [20 100 280 140] /P 3 0 R >>")));
        var page = vm.Pages[0];
        await WaitAsync(() => page.Fields.Count == 1);
        Assert.True(await vm.SetFieldValueAsync(page, page.Fields[0], "new")); // listings before and after a write too
        var listed = tokens.ToList();
        Assert.True(listed.Count >= 2);
        Assert.All(listed, t => Assert.True(t.CanBeCanceled && !t.IsCancellationRequested));

        vm.Close();

        Assert.All(listed, t => Assert.True(t.IsCancellationRequested));
    });

    /// <summary>The form service, the token of every <see cref="IPdfFormService.ReadAllWidgetsAsync"/> call noted.</summary>
    public class TokenSpy : System.Reflection.DispatchProxy
    {
        private IPdfFormService _inner = null!;
        private readonly List<CancellationToken> _tokens = [];

        public static (IPdfFormService Service, List<CancellationToken> Tokens) Over(IPdfFormService inner)
        {
            var proxy = Create<IPdfFormService, TokenSpy>();
            var spy = (TokenSpy)(object)proxy;
            spy._inner = inner;
            return (proxy, spy._tokens);
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IPdfFormService.ReadAllWidgetsAsync) && args is [_, CancellationToken ct]) _tokens.Add(ct);
            try { return targetMethod.Invoke(_inner, args); }
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException is not null) { throw e.InnerException; }
        }
    }

    /// <summary>Draws every page as the first (a page of 100 000 annotations is not drawn: its render is no part
    /// of what a test of a field write measures).</summary>
    private sealed class FirstPageRenderer(IPdfRenderer inner) : IPdfRenderer
    {
        public Task<int> GetPageCountAsync(byte[] pdf, CancellationToken cancellationToken = default) => inner.GetPageCountAsync(pdf, cancellationToken);

        public Task<byte[]> RenderPageToPngAsync(byte[] pdf, int pageIndex, int dpi = 150, CancellationToken cancellationToken = default) =>
            inner.RenderPageToPngAsync(pdf, 0, dpi, cancellationToken);

        public Task<RenderedPage> RenderPageAsync(byte[] pdf, int pageIndex, int dpi = 150, CancellationToken cancellationToken = default) =>
            inner.RenderPageAsync(pdf, 0, dpi, cancellationToken);

        public Task<RenderedPage> RenderPageAsync(byte[] pdf, int pageIndex, int dpi, PdfRenderOptions options, CancellationToken cancellationToken = default) =>
            inner.RenderPageAsync(pdf, 0, dpi, options, cancellationToken);

        public Task<IReadOnlyList<PdfPageSize>> GetPageSizesAsync(byte[] pdf, CancellationToken cancellationToken = default) => inner.GetPageSizesAsync(pdf, cancellationToken);

        public void Release(byte[] pdf) => inner.Release(pdf);
    }

    /// <summary>The file's bytes and every stream in it that inflates, as one Latin-1 text.</summary>
    private static string WithStreamsInflated(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var all = new StringBuilder(text);
        for (var at = text.IndexOf("stream", StringComparison.Ordinal); at >= 0; at = text.IndexOf("stream", at + 6, StringComparison.Ordinal))
        {
            var start = at + 6;
            if (start < text.Length && text[start] == '\r') start++;
            if (start < text.Length && text[start] == '\n') start++;
            var end = text.IndexOf("endstream", start, StringComparison.Ordinal);
            if (end < 0) break;
            try
            {
                using var z = new System.IO.Compression.ZLibStream(new MemoryStream(pdf, start, end - start), System.IO.Compression.CompressionMode.Decompress);
                using var inflated = new MemoryStream();
                z.CopyTo(inflated);
                all.Append(Encoding.Latin1.GetString(inflated.ToArray()));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { }
        }
        return all.ToString();
    }

    /// <summary>Registers <typeparamref name="T"/> from <paramref name="real"/>, its first (or <paramref name="call"/>-th)
    /// <paramref name="method"/> call held.</summary>
    private static Action<IServiceCollection> Held<T>(ServiceProvider real, string method, out TaskCompletionSource started,
        out TaskCompletionSource release, int call = 1, bool settled = false, bool deferred = false) where T : class
    {
        var (service, hold) = Hold<T>.Over(real.GetRequiredService<T>(), method, call, settled, deferred);
        started = hold.Started;
        release = hold.Release;
        return s => s.AddSingleton(service);
    }

    private static async Task WaitAsync(Func<bool> done)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (watch.ElapsedMilliseconds > 30_000) throw new TimeoutException("Condition not reached in 30 s");
            await Task.Delay(10);
        }
    }
}
