using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Platform;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.IO;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>
/// Delete (then save), extract and split keep a page whole when it reaches content of a page left out in a way that
/// can't be checked (here: Illustrator private data, the /PieceInfo of a form page 1 draws, holding page 2's content;
/// a page's own /PieceInfo is not copied at all). The page shows as before,
/// but the file may hold parts of the page left out: the status says so. A document without such sharing gets no notice.
/// </summary>
public class LeftOutContentNoticeTests(UiSession ui)
{
    private const string Notice = "Output.LeftOutContentMayRemain";

    /// <summary>Two pages; page 1 draws a form whose /PieceInfo, with <paramref name="privateData"/>, references page 2's
    /// content. <paramref name="cleanFirst"/>: a page sharing nothing with page 2 comes before them. <paramref name="group"/>
    ///The form reaches page 2's content as its /Group instead (a dictionary key a viewer reads, holding a stream).</summary>
    private static byte[] TwoPages(bool privateData, bool cleanFirst = false, bool group = false)
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        void Obj(string body) { offsets.Add(sb.Length); sb.Append($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        const string kept = "BT /F1 12 Tf 20 200 Td (Kept page) Tj ET /Fm1 Do";
        const string form = "BT /F1 12 Tf 20 100 Td (Form) Tj ET";
        const string left = "BT /F1 12 Tf 20 200 Td (Page left out) Tj ET";
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj(cleanFirst ? "<< /Type /Pages /Kids [9 0 R 3 0 R 4 0 R] /Count 3 >>" : "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>");
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R /Resources << /Font << /F1 7 0 R >> /XObject << /Fm1 8 0 R >> >> >>");
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R /Resources << /Font << /F1 7 0 R >> >> >>");
        Obj($"<< /Length {kept.Length} >>\nstream\n{kept}\nendstream");
        Obj($"<< /Length {left.Length} >>\nstream\n{left}\nendstream");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        Obj($"<< /Type /XObject /Subtype /Form /BBox [0 0 300 300] /Length {form.Length}" +
            (!privateData ? "" : group ? " /Group 6 0 R" : " /PieceInfo << /Illustrator << /LastModified (D:20240101) /Private << /AIPrivateData1 6 0 R >> >> >>") +
            $" >>\nstream\n{form}\nendstream");
        if (cleanFirst)
        {
            const string clean = "BT /F1 12 Tf 20 200 Td (Clean page) Tj ET";
            Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 10 0 R /Resources << /Font << /F1 7 0 R >> >> >>");
            Obj($"<< /Length {clean.Length} >>\nstream\n{clean}\nendstream");
        }
        var xref = sb.Length;
        sb.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:0000000000} 00000 n \n");
        sb.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    private async Task<string?> RunAsync(bool privateData, string operation, bool cleanFirst = false, int extract = 0)
    {
        using var temp = new TempFolder();
        var dialogs = new Mock<IFileDialogService>();
        dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(Path.Combine(temp.Path, "out.pdf"));
        var folder = Path.Combine(temp.Path, "parts");
        Directory.CreateDirectory(folder);
        dialogs.Setup(d => d.PickFolderAsync()).ReturnsAsync(folder);
        // OCR: the page counts as scanned, and the text layer adds nothing (the engine is not what is tested here).
        var ocr = new Mock<IPdfOcrService>();
        ocr.Setup(o => o.DetectScannedPagesAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync([0]);
        ocr.Setup(o => o.MakeSearchableAsync(It.IsAny<byte[]>(), It.IsAny<OcrOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[] pdf, OcrOptions? _, CancellationToken _) => pdf);
        // Print: the system's print handler takes the temporary copy (not launched here).
        var print = new Mock<IPrintService>();
        print.Setup(p => p.PrintViaShellAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var services = TestHost.Build(s =>
        {
            s.AddSingleton(dialogs.Object);
            s.AddSingleton<ILocalizer>(new KeyLocalizer());
            s.AddSingleton(print.Object);
            s.AddSingleton(ocr.Object);
            s.AddSingleton(Mock.Of<IOcrLanguageStore>(l => l.List() == Array.Empty<OcrLanguage>()));
        });
        var vm = services.GetRequiredService<MainViewModel>();
        vm.PromptProtectAsync = () => Task.FromResult<PdfEncryptionOptions?>(new PdfEncryptionOptions { UserPassword = "open", OwnerPassword = "owner" });
        vm.PromptSanitizeAsync = (_, _) => Task.FromResult<SanitizeOptions?>(new SanitizeOptions());
        vm.PromptProfileAsync = (_, _, _) => Task.FromResult<(PdfProfile, ConversionOptions)?>((PdfProfile.PdfA2b, new ConversionOptions()));
        await vm.OpenPathAsync(temp.Write("two.pdf", TwoPages(privateData, cleanFirst)));
        var left = vm.Pages.Count - 1; // the page left out
        try
        {
            vm.SelectedPage = vm.Pages[0];
            switch (operation)
            {
                case "extract":
                    await vm.ExtractSelectedCommand.ExecuteAsync(null);
                    break;
                case "split":
                    vm.PromptSplitAsync = _ => Task.FromResult<SplitChoice?>(new SplitChoice(SplitMode.SinglePages));
                    await vm.SplitCommand.ExecuteAsync(null);
                    break;
                case "delete and save":
                    vm.SelectedPage = vm.Pages[left];
                    vm.DeleteSelectedCommand.Execute(null);
                    await vm.SaveAsCommand.ExecuteAsync(null);
                    break;
                default:
                    // The other outputs written from the document, after the page was deleted.
                    vm.SelectedPage = vm.Pages[left];
                    vm.DeleteSelectedCommand.Execute(null);
                    vm.SelectedPage = vm.Pages[extract];
                    switch (operation)
                    {
                        case "delete and extract": await vm.ExtractSelectedCommand.ExecuteAsync(null); break;
                        case "delete and ocr": await vm.MakeSearchableCommand.ExecuteAsync(null); break;
                        case "delete and compress": await vm.CompressCommand.ExecuteAsync(null); break;
                        case "delete and protect": await vm.ProtectCommand.ExecuteAsync(null); break;
                        case "delete and remove hidden information": await vm.RemoveHiddenInformationCommand.ExecuteAsync(null); break;
                        case "delete and edit metadata": await vm.ApplyMetadataAsync(new PdfMetadata { Title = "T" }); break;
                        case "delete and remove password":
                            // As if opened from an encrypted file (internal to the app).
                            typeof(MainViewModel).GetMethod("SetOpenedFromEncrypted", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                                .Invoke(vm, [true]);
                            await vm.RemovePasswordCommand.ExecuteAsync(null);
                            break;
                        case "delete and save as PDF/A": await vm.SaveAsProfileCommand.ExecuteAsync(null); break;
                        case "delete and print": await vm.PrintCommand.ExecuteAsync(null); break;
                        default: throw new ArgumentOutOfRangeException(nameof(operation));
                    }
                    break;
            }
            return vm.StatusMessage;
        }
        finally { vm.Close(); }
    }

    [Theory]
    [InlineData("extract", "Status.PageExtracted(out.pdf)")]
    [InlineData("split", "Status.Split(2|")]
    [InlineData("delete and save", "Status.Saved(out.pdf)")]
    [InlineData("delete and extract", "Status.PageExtracted(out.pdf)")]
    [InlineData("delete and ocr", "Status.OcrSaved(1|out.pdf)")]
    [InlineData("delete and compress", "Status.Compress")]
    [InlineData("delete and protect", "Status.Protected(out.pdf)")]
    [InlineData("delete and remove hidden information", "Status.Sanitized(out.pdf)")]
    [InlineData("delete and edit metadata", "Status.Saved(out.pdf)")]
    [InlineData("delete and remove password", "Status.Unlocked(out.pdf)")]
    [InlineData("delete and save as PDF/A", "Conf.Saved")]
    [InlineData("delete and print", "Status.PrintSent")] // the temporary copy the system prints from
    public Task APageKeptWithContentOfAPageLeftOut_IsNoticed(string operation, string status) => ui.RunAsync(async () =>
    {
        var message = await RunAsync(privateData: true, operation);
        Assert.NotNull(message);
        Assert.StartsWith($"{Notice}({status}", message);

        var clean = await RunAsync(privateData: false, operation);
        Assert.NotNull(clean);
        Assert.StartsWith(status, clean);
        Assert.DoesNotContain(Notice, clean);
    });

    /// <summary>Extract after a delete: the document built from the session holds the deleted page's content through
    /// the page kept whole only; extracting another page leaves that one out, and nothing is told (an earlier version nit: one
    /// report covered both steps).</summary>
    [Fact]
    public Task ExtractingAPageThatDoesNotHoldContentOfTheDeletedOne_IsNotNoticed() => ui.RunAsync(async () =>
    {
        var other = await RunAsync(privateData: true, "delete and extract", cleanFirst: true, extract: 0);
        Assert.NotNull(other);
        Assert.StartsWith("Status.PageExtracted(out.pdf)", other);
        var holder = await RunAsync(privateData: true, "delete and extract", cleanFirst: true, extract: 1);
        Assert.NotNull(holder);
        Assert.StartsWith($"{Notice}(Status.PageExtracted(out.pdf)", holder);
    });

    /// <summary>The file's bytes as they are and every stream that inflates, as one Latin-1 text.</summary>
    private static string AllText(byte[] pdf)
    {
        var all = new StringBuilder(Encoding.Latin1.GetString(pdf));
        var text = all.ToString();
        for (var at = text.IndexOf("stream", StringComparison.Ordinal); at >= 0; at = text.IndexOf("stream", at + 6, StringComparison.Ordinal))
        {
            var start = at + 6;
            if (start < text.Length && text[start] == '\r') start++;
            if (start < text.Length && text[start] == '\n') start++;
            var end = text.IndexOf("endstream", start, StringComparison.Ordinal);
            if (end < 0) break;
            try
            {
                using var z = new ZLibStream(new MemoryStream(pdf, start, end - start), CompressionMode.Decompress);
                using var ms = new MemoryStream();
                z.CopyTo(ms);
                all.Append(Encoding.Latin1.GetString(ms.ToArray()));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { }
        }
        return all.ToString();
    }

    /// <summary>
    /// Page 0 is copied while it carries page 1's content
    /// (its form's /PieceInfo), which can't be checked. The copy is made as an image of page 0, and the status says so:
    /// a copy holding page 1's content as a source of its own would keep it through a redaction that finds the pattern on
    /// page 1 only (the copy has no hit), through deleting page 1, and through a save and reopen or a recovery restore
    /// (where nothing records what the copy came from). A copy of a page that shares nothing stays a page as it was.
    /// Also when the form reaches page 1's content as its /Group (a stream where a viewer reads a dictionary).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ADuplicateOfAPageKeptWithContentOfAnother_IsAnImage_SoARedactionOfTheOtherLeavesNothing(bool group) => ui.RunAsync(async () =>
    {
        foreach (var privateData in new[] { true, false })
        {
            using var temp = new TempFolder();
            var saved = Path.Combine(temp.Path, "out.pdf");
            var dialogs = new Mock<IFileDialogService>();
            dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(saved);
            using var services = TestHost.Build(s =>
            {
                s.AddSingleton(dialogs.Object);
                s.AddSingleton<ILocalizer>(new KeyLocalizer());
            });
            var vm = services.GetRequiredService<MainViewModel>();
            await vm.OpenPathAsync(temp.Write("two.pdf", TwoPages(privateData, group: group)));
            try
            {
                vm.SelectedPage = vm.Pages[0];
                await vm.DuplicatePagesCommand.ExecuteAsync(null);
                Assert.Equal(3, vm.Pages.Count); // page 0, its copy, page 1
                if (privateData) Assert.Equal("Status.DuplicatedAsImages(1)", vm.StatusMessage);
                else Assert.NotEqual("Status.DuplicatedAsImages(1)", vm.StatusMessage);

                vm.PromptRedactionPatternsAsync = () => Task.FromResult<IReadOnlyList<Regex>?>([new Regex("left out")]);
                vm.ChooseAsync = (_, _) => Task.FromResult(1);
                await vm.RedactPatternsCommand.ExecuteAsync(null);
                Assert.Equal("Redact.Done(1)", vm.StatusMessage); // found on page 1 only
                await vm.SaveAsCommand.ExecuteAsync(null);
                Assert.StartsWith("Status.Saved(out.pdf)", vm.StatusMessage);
                var text = AllText(await File.ReadAllBytesAsync(saved));
                Assert.False(text.Contains("Page left out", StringComparison.Ordinal), $"privateData {privateData}: page 1's text is in the saved file");
                // The copy of a page sharing nothing is a page with its text, not an image: "Kept page" is shown twice.
                // With /Group, the redaction makes page 0 itself an image too (its form reaches page 1's content by a key
                // a viewer reads, holding what it does not read there); /PieceInfo it cuts instead.
                Assert.Equal(!privateData ? 2 : group ? 0 : 1, Regex.Matches(text, "\\(Kept page\\) Tj").Count);
            }
            finally { vm.Close(); }
        }
    });

    /// <summary>
    /// A page kept whole with content of a deleted page, then a recovery
    /// copy. The copy is built as a save is and holds that content too; its entry records it, and once restored the
    /// document says so on its outputs (a save here), as the save before the crash would have. Without such content the
    /// entry records nothing and the save says nothing.
    /// </summary>
    [Fact]
    public Task ARecoveryCopyHoldingContentOfADeletedPage_IsNoticedOnceRestored() => ui.RunAsync(async () =>
    {
        const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var vmType = typeof(MainViewModel);
        foreach (var privateData in new[] { true, false })
        {
            using var temp = new TempFolder();
            var store = new RecoveryStore(Path.Combine(temp.Path, "recovery")); // the test's folder, never %LOCALAPPDATA%
            vmType.GetMethod("StartRecovery", Static)!.Invoke(null, [store, 5, NullLogger.Instance]);
            try
            {
                var dialogs = new Mock<IFileDialogService>();
                dialogs.Setup(d => d.SavePdfAsync(It.IsAny<string>())).ReturnsAsync(Path.Combine(temp.Path, "out.pdf"));
                using var services = TestHost.Build(s =>
                {
                    s.AddSingleton(dialogs.Object);
                    s.AddSingleton<ILocalizer>(new KeyLocalizer());
                });
                var vm = services.GetRequiredService<MainViewModel>();
                await vm.OpenPathAsync(temp.Write("two.pdf", TwoPages(privateData)));
                vm.SelectedPage = vm.Pages[1];
                vm.DeleteSelectedCommand.Execute(null);
                await (Task)vmType.GetMethod("SnapshotForRecoveryAsync", Instance)!.Invoke(vm, [])!;
                vmType.GetMethod("FlushRecovery", Static)!.Invoke(null, [TimeSpan.FromSeconds(30)]);
                var entry = Assert.Single(store.List());
                Assert.Equal(privateData, entry.Info.MayHoldLeftOutContent);

                var restored = services.GetRequiredService<MainViewModel>();
                try
                {
                    await (Task)vmType.GetMethod("RestoreRecoveredAsync", Instance)!.Invoke(restored, [entry])!;
                    Assert.Single(restored.Pages);
                    await restored.SaveAsCommand.ExecuteAsync(null);
                    Assert.NotNull(restored.StatusMessage);
                    if (privateData) Assert.StartsWith($"{Notice}(Status.Saved(out.pdf)", restored.StatusMessage);
                    else Assert.StartsWith("Status.Saved(out.pdf)", restored.StatusMessage);
                }
                finally
                {
                    restored.Close();
                    vm.Close();
                }
            }
            finally
            {
                vmType.GetMethod("SetRecoveryInterval", Static)!.Invoke(null, [0]); // stops the timer, deletes the copies
                vmType.GetMethod("FlushRecovery", Static)!.Invoke(null, [TimeSpan.FromSeconds(30)]);
                vmType.GetProperty("Recovery", Static)!.SetValue(null, null); // as the test host has it: never started
            }
        }
    });

    /// <summary>The notice is in both shipped dictionaries, and the redaction intro no longer claims that nothing of a
    /// redacted page stays: the shapes of letters of a font shared with a kept page do.</summary>
    [Fact]
    public Task TheTexts_AreInTheShippedDictionaries() => ui.RunAsync(() =>
    {
        foreach (var language in new[] { "en", "it" })
        {
            using var stream = AssetLoader.Open(new Uri($"avares://Hisui.Pdf.App/Assets/i18n/{language}.json"));
            var dictionary = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
            Assert.True(dictionary.TryGetValue(Notice, out var notice), $"{Notice} missing from {language}.json");
            Assert.Contains("{0}", notice);
            Assert.Contains("font", dictionary["Redact.Intro"], StringComparison.OrdinalIgnoreCase);
            // A Type 3 font's glyphs stay whole, with the images they draw (even those drawn only for a redacted page).
            Assert.Contains(language == "en" ? "letters are drawings" : "lettere sono disegni", dictionary["Redact.Intro"], StringComparison.Ordinal);
        }
        return Task.CompletedTask;
    });
}
