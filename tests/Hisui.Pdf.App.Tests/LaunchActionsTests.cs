using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>
/// What the Explorer menu's actions do once parsed (MainViewModel.Launch.cs, MainWindow.RunLaunch), on the real PDF
/// engine: --merge makes one unsaved document of every file in order, --compress / --ocr / --pdfa write beside the
/// source and never over a file, --batch lists the files in its dialog. Texts are resource keys (<see cref="KeyLocalizer"/>).
/// </summary>
public class LaunchActionsTests(UiSession ui)
{
    private static ServiceProvider Services() => TestHost.Build(s => s.AddSingleton<ILocalizer>(new KeyLocalizer()));

    [Fact]
    public Task Merge_ShowsEveryFilesPages_InOrder_AsOneUnsavedDocument() => ui.RunAsync(async () =>
    {
        using var services = Services();
        using var temp = new TempFolder();
        var a = temp.Write("a.pdf", TestPdf.Create(2));
        var b = temp.Write("b.pdf", TestPdf.Create(3, openPassword: "pw"));
        var c = temp.Write("c.pdf", TestPdf.Create(1));
        var vm = services.GetRequiredService<MainViewModel>();
        var asked = 0;
        vm.RequestPasswordAsync = () => { asked++; return Task.FromResult<string?>("pw"); };
        try
        {
            await vm.MergeFilesAsync([b, a, c]);

            Assert.Equal(1, asked); // read as by Open: the protected file asks its password
            Assert.Equal(6, vm.Pages.Count);
            var sources = vm.Pages.Select(p => p.SourceDocumentId).ToList();
            Assert.Equal(3, sources.Distinct().Count());
            Assert.Equal(sources.Take(3).Distinct().Single(), sources[0]); // b's three pages first, then a's two, then c's
            Assert.Equal(sources.Skip(3).Take(2).Distinct().Single(), sources[3]);
            Assert.NotEqual(sources[0], sources[3]);
            Assert.NotEqual(sources[3], sources[5]);
            Assert.Equal([0, 1, 2, 0, 1, 0], vm.Pages.Select(p => p.SourcePageIndex));
            Assert.True(vm.HasUnsavedChanges);
            Assert.Null(vm.CurrentPath); // Save asks a name: no source file is written over
            Assert.Equal("Launch.Merged(3|6)", vm.StatusMessage);
        }
        finally
        {
            vm.Close();
        }
    });

    [Fact]
    public Task Merge_LeavesOutWhatCantBeRead_AndNamesIt() => ui.RunAsync(async () =>
    {
        using var services = Services();
        using var temp = new TempFolder();
        var a = temp.Write("a.pdf", TestPdf.Create(2));
        var locked = temp.Write("locked.pdf", TestPdf.Create(1, openPassword: "pw"));
        var broken = temp.Write("broken.pdf", "not a pdf"u8.ToArray());
        var vm = services.GetRequiredService<MainViewModel>();
        vm.RequestPasswordAsync = () => Task.FromResult<string?>(null); // password prompt cancelled
        try
        {
            await vm.MergeFilesAsync([a, locked, broken, Path.Combine(temp.Path, "missing.pdf")]);

            Assert.Equal(2, vm.Pages.Count);
            Assert.True(vm.HasUnsavedChanges);
            Assert.Equal("Launch.Merged(1|2) Launch.MergeSkipped(locked.pdf, broken.pdf, missing.pdf)", vm.StatusMessage);
        }
        finally
        {
            vm.Close();
        }
    });

    [Fact]
    public Task PdfA_WritesBesideTheSource_NeverOverAnExistingFile() => ui.RunAsync(async () =>
    {
        using var services = Services();
        using var temp = new TempFolder();
        var source = TestPdf.Create(1);
        var file = temp.Write("doc.pdf", source);
        var taken = temp.Write("docLaunch.Suffix.PdfA.pdf", [42]); // the name the result would take
        var vm = services.GetRequiredService<MainViewModel>();
        try
        {
            await vm.ProcessBesideAsync([file], BatchAction.PdfA);

            var written = Path.Combine(temp.Path, "docLaunch.Suffix.PdfA (2).pdf");
            Assert.True(File.Exists(written), vm.StatusMessage);
            Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(written), 0, 4));
            Assert.Equal([42], File.ReadAllBytes(taken));
            Assert.Equal(source, File.ReadAllBytes(file)); // the source is only read
            Assert.StartsWith("✔ doc.pdf → docLaunch.Suffix.PdfA (2).pdf", vm.StatusMessage);
            Assert.Equal(3, Directory.GetFiles(temp.Path).Length); // no temporary file left
        }
        finally
        {
            vm.Close();
        }
    });

    [Fact]
    public Task PasswordProtectedFiles_AreSkipped_NothingWritten_AndReported() => ui.RunAsync(async () =>
    {
        using var services = Services();
        using var temp = new TempFolder();
        var file = temp.Write("locked.pdf", TestPdf.Create(1, openPassword: "pw"));
        var vm = services.GetRequiredService<MainViewModel>();
        var asked = false;
        vm.RequestPasswordAsync = () => { asked = true; return Task.FromResult<string?>("pw"); };
        string? report = null;
        vm.ShowReportAsync = (_, text) => { report = text; return Task.CompletedTask; };
        try
        {
            await vm.ProcessBesideAsync([file], BatchAction.Compress);

            Assert.False(asked); // as in a batch: never prompted
            Assert.Single(Directory.GetFiles(temp.Path));
            Assert.Equal("✖ locked.pdf: Batch.Encrypted", report);
            Assert.Equal("Batch.Done(0|1)", vm.StatusMessage);
        }
        finally
        {
            vm.Close();
        }
    });

    /// <summary>Nothing to gain (OCR on a file without scanned pages): no copy of the source is written beside it.</summary>
    [Fact]
    public Task Ocr_OnAFileWithoutScans_WritesNoCopy() => ui.RunAsync(async () =>
    {
        using var services = Services();
        using var temp = new TempFolder();
        var file = temp.Write("doc.pdf", TestPdf.Create(2)); // vector pages only
        var vm = services.GetRequiredService<MainViewModel>();
        try
        {
            await vm.ProcessBesideAsync([file], BatchAction.Ocr);

            Assert.Equal([file], Directory.GetFiles(temp.Path));
            Assert.Equal("– doc.pdf: Launch.NoScans", vm.StatusMessage);
        }
        finally
        {
            vm.Close();
        }
    });

    /// <summary>A file with permission restrictions only (owner password) is skipped by the Explorer actions: their copy
    /// would have none of its restrictions. The status points to Batch processing; a batch run still writes it.</summary>
    [Theory]
    [InlineData(BatchAction.Compress)]
    [InlineData(BatchAction.Ocr)]
    [InlineData(BatchAction.PdfA)]
    public Task RestrictedFiles_AreSkipped_PointingToBatch(BatchAction action) => ui.RunAsync(async () =>
    {
        using var services = Services();
        using var temp = new TempFolder();
        var file = temp.Write("restricted.pdf", TestPdf.CreateRestricted(1));
        var vm = services.GetRequiredService<MainViewModel>();
        var asked = false;
        vm.RequestPasswordAsync = () => { asked = true; return Task.FromResult<string?>(null); };
        try
        {
            await vm.ProcessBesideAsync([file], action);

            Assert.False(asked);
            Assert.Equal([file], Directory.GetFiles(temp.Path));
            Assert.Equal("– restricted.pdf: Launch.Restricted", vm.StatusMessage);
        }
        finally
        {
            vm.Close();
        }
    });

    /// <summary>Encrypted with every permission granted: nothing to lift, so not skipped as restricted.</summary>
    [Fact]
    public Task AnEncryptedFileWithEveryPermission_IsNotSkippedAsRestricted() => ui.RunAsync(async () =>
    {
        using var services = Services();
        using var temp = new TempFolder();
        var bytes = TestPdf.CreateEncryptedUnrestricted(1);
        var info = await services.GetRequiredService<Hisui.Pdf.Core.Abstractions.IPdfSecurityService>().ReadSecurityInfoAsync(bytes);
        Assert.True(info.IsEncrypted);
        Assert.Equal(Hisui.Pdf.Core.Model.PdfPermissions.All, info.Permissions);
        var file = temp.Write("doc.pdf", bytes);
        var vm = services.GetRequiredService<MainViewModel>();
        try
        {
            await vm.ProcessBesideAsync([file], BatchAction.Ocr);

            Assert.Equal("– doc.pdf: Launch.NoScans", vm.StatusMessage); // run like any file (vector pages only)
        }
        finally
        {
            vm.Close();
        }
    });

    /// <summary>Batch processing handles a file with permission restrictions only (owner password, which PDFsharp reads
    /// but opens for changes only with that password): each action writes its result, the PDF ones from the decrypted
    /// copy, without the restrictions, and say so.</summary>
    [Theory]
    [InlineData(BatchAction.Compress)]
    [InlineData(BatchAction.Ocr)]
    [InlineData(BatchAction.PdfA)]
    [InlineData(BatchAction.Text)]
    public Task Batch_HandlesARestrictedFile(BatchAction action) => ui.RunAsync(async () =>
    {
        using var services = Services();
        using var temp = new TempFolder();
        var file = temp.Write("restricted.pdf", TestPdf.CreateRestricted(2));
        var output = Directory.CreateDirectory(Path.Combine(temp.Path, "out")).FullName;
        var vm = services.GetRequiredService<MainViewModel>();
        vm.PromptBatchAsync = _ => Task.FromResult<BatchRequest?>(new BatchRequest([file], action, output));
        string? report = null;
        vm.ShowReportAsync = (_, text) => { report = text; return Task.CompletedTask; };
        try
        {
            await vm.BatchFilesAsync([]);

            Assert.NotNull(report);
            Assert.StartsWith("✔ restricted.pdf", report);
            Assert.DoesNotContain("Launch.Restricted", report);
            Assert.DoesNotContain("owner password", report, StringComparison.OrdinalIgnoreCase);
            var written = Assert.Single(Directory.GetFiles(output));
            if (action is BatchAction.Text) return;
            Assert.Contains("Batch.RestrictionsRemoved", report);
            var security = services.GetRequiredService<Hisui.Pdf.Core.Abstractions.IPdfSecurityService>();
            var result = await File.ReadAllBytesAsync(written, TestContext.Current.CancellationToken);
            Assert.False((await security.ReadSecurityInfoAsync(result)).IsEncrypted);
            using var doc = PdfSharp.Pdf.IO.PdfReader.Open(new MemoryStream(result), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify);
            Assert.Equal(2, doc.PageCount);
        }
        finally
        {
            vm.Close();
        }
    });

    /// <summary>A file that needs an open password is still skipped by Batch processing, never prompted for.</summary>
    [Theory]
    [InlineData(BatchAction.Compress)]
    [InlineData(BatchAction.PdfA)]
    public Task Batch_SkipsAFileThatNeedsAnOpenPassword(BatchAction action) => ui.RunAsync(async () =>
    {
        using var services = Services();
        using var temp = new TempFolder();
        var file = temp.Write("locked.pdf", TestPdf.Create(1, openPassword: "pw"));
        var output = Directory.CreateDirectory(Path.Combine(temp.Path, "out")).FullName;
        var vm = services.GetRequiredService<MainViewModel>();
        var asked = false;
        vm.RequestPasswordAsync = () => { asked = true; return Task.FromResult<string?>("pw"); };
        vm.PromptBatchAsync = _ => Task.FromResult<BatchRequest?>(new BatchRequest([file], action, output));
        string? report = null;
        vm.ShowReportAsync = (_, text) => { report = text; return Task.CompletedTask; };
        try
        {
            await vm.BatchFilesAsync([]);

            Assert.False(asked);
            Assert.Equal("✖ locked.pdf: Batch.Encrypted", report?.Trim());
            Assert.Empty(Directory.GetFiles(output));
        }
        finally
        {
            vm.Close();
        }
    });

    [Theory]
    [InlineData(BatchAction.Word)]
    [InlineData(BatchAction.Excel)]
    [InlineData(BatchAction.PowerPoint)]
    [InlineData(BatchAction.Text)]
    public Task ProcessBeside_RefusesExports(BatchAction action) => ui.RunAsync(async () =>
    {
        using var services = Services();
        var vm = services.GetRequiredService<MainViewModel>();
        try { await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => vm.ProcessBesideAsync(["a.pdf"], action)); }
        finally { vm.Close(); }
    });

    [Fact]
    public Task Batch_OpensItsDialog_WithTheFilesListed() => ui.RunAsync(async () =>
    {
        using var services = Services();
        var vm = services.GetRequiredService<MainViewModel>();
        IReadOnlyList<string>? listed = null;
        vm.PromptBatchAsync = files => { listed = files; return Task.FromResult<BatchRequest?>(null); };
        try
        {
            await vm.BatchFilesAsync([@"C:\a.pdf", @"C:\b.pdf"]);
            Assert.Equal([@"C:\a.pdf", @"C:\b.pdf"], listed);

            await vm.BatchCommand.ExecuteAsync(null); // the ribbon's button: an empty list
            Assert.Empty(listed!);
        }
        finally
        {
            vm.Close();
        }
    });

    /// <summary>Per-file launches arrive back to back (the classic menu): each job waits for the one before instead of
    /// finding the tab busy and being dropped, and they run in the startup tab without opening others.</summary>
    [Fact]
    public Task RunLaunch_BackToBackJobs_AllRun_InTheIdleTab() => ui.RunAsync(async () =>
    {
        using var services = Services();
        using var temp = new TempFolder();
        var a = temp.Write("a.pdf", TestPdf.Create(1));
        var b = temp.Write("b.pdf", TestPdf.Create(1));
        var window = new MainWindow(services) { Width = 1000, Height = 700 };
        window.Show();
        var tabs = window.FindControl<TabControl>("Tabs")!;
        try
        {
            window.RunLaunch(new LaunchAction(LaunchActionKind.PdfA, [a]));
            window.RunLaunch(new LaunchAction(LaunchActionKind.PdfA, [b]));
            var outA = Path.Combine(temp.Path, "aLaunch.Suffix.PdfA.pdf");
            var outB = Path.Combine(temp.Path, "bLaunch.Suffix.PdfA.pdf");
            await Ui.WaitUntilAsync(() => File.Exists(outA) && File.Exists(outB), window, timeoutMs: 60_000);
            Assert.Equal(1, tabs.ItemCount);
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    /// <summary>The classic menu's Merge can't be hidden below two files: a merge of one file opens it as itself, not
    /// as a one-file unsaved document.</summary>
    [Fact]
    public Task RunLaunch_MergeOfOneFile_OpensItNormally() => ui.RunAsync(async () =>
    {
        using var services = Services();
        using var temp = new TempFolder();
        var a = temp.Write("a.pdf", TestPdf.Create(2));
        var window = new MainWindow(services) { Width = 1000, Height = 700 };
        window.Show();
        var tabs = window.FindControl<TabControl>("Tabs")!;
        try
        {
            window.RunLaunch(new LaunchAction(LaunchActionKind.Merge, [a]));
            var vm = (MainViewModel)((DocumentView)((TabItem)tabs.SelectedItem!).Tag!).DataContext!;
            await Ui.WaitUntilAsync(() => vm.Pages.Count == 2 && !vm.IsBusy, window);
            Assert.Equal(a, vm.CurrentPath);
            Assert.False(vm.HasUnsavedChanges);
            Assert.Equal(1, tabs.ItemCount);
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    private static async Task CloseAsync(MainWindow window)
    {
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!closed && watch.ElapsedMilliseconds < 10_000)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(closed, "MainWindow did not close");
    }

    [Fact]
    public Task EveryLaunchKey_IsInBothDictionaries() => ui.RunAsync(() =>
    {
        string[] keys =
        [
            "Launch.Suffix.Compress", "Launch.Suffix.Ocr", "Launch.Suffix.PdfA", "Launch.NoGain", "Launch.NoScans", "Launch.Restricted",
            "Launch.MergedTitle", "Launch.Merged", "Launch.MergeSkipped",
            "Batch.Action.Compress", "Batch.Action.Ocr", "Batch.Action.PdfA", "Batch.Encrypted", "Batch.Done", "Batch.Progress",
        ];
        foreach (var language in new[] { "en", "it" })
        {
            using var stream = AssetLoader.Open(new Uri($"avares://Hisui.Pdf.App/Assets/i18n/{language}.json"));
            var dictionary = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
            Assert.All(keys, key => Assert.True(dictionary.ContainsKey(key), $"{key} missing from {language}.json"));
            // A suffix becomes part of a file name: nothing a file name can't hold.
            Assert.All(keys.Where(k => k.StartsWith("Launch.Suffix.")), key =>
                Assert.True(dictionary[key].IndexOfAny(Path.GetInvalidFileNameChars()) < 0, $"{key} in {language}.json"));
        }
        return Task.CompletedTask;
    });
}
