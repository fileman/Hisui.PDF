using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Imaging;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PdfSharp.Pdf.IO;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>
/// "Acquire from scanner", end to end against <see cref="FakeScanner"/> (no hardware): the dialog lists the devices,
/// scans from the flatbed or the feeder, previews and removes pages, and the pages become a new unsaved PDF or are
/// appended to the open document, optionally through the OCR; a platform with no scanner access disables the command and
/// says why.
/// </summary>
public class ScanTests(UiSession ui)
{
    private sealed record Host(ServiceProvider Services, Window Window, DocumentView View, MainViewModel Vm, FakeScanner Scanner, Opened Opened) : IDisposable
    {
        public void Dispose()
        {
            Window.Close();
            Ui.Settle(Window);
            Services.Dispose();
        }
    }

    /// <summary>What the window service was asked to open as a new unsaved document.</summary>
    private sealed class Opened
    {
        public byte[]? Pdf { get; set; }
        public string? Title { get; set; }
    }

    private static Host Show(Action<IServiceCollection>? configure = null)
    {
        var scanner = new FakeScanner();
        var opened = new Opened();
        var windows = new Mock<IWindowService>();
        windows.Setup(w => w.OpenUnsaved(It.IsAny<byte[]>(), It.IsAny<string>()))
            .Callback<byte[], string>((pdf, title) => { opened.Pdf = pdf; opened.Title = title; });
        var services = TestHost.Build(s =>
        {
            s.AddSingleton<IScannerService>(scanner);
            s.AddSingleton(Mock.Of<IOcrLanguageStore>(o => o.List() == Array.Empty<Hisui.Pdf.Core.Services.OcrLanguage>())); // the OCR here is a double: no language needed
            s.AddSingleton(windows.Object);
            configure?.Invoke(s);
        });
        var view = services.GetRequiredService<DocumentView>();
        var window = new Window { Width = 1200, Height = 800, Content = view };
        window.Show();
        Ui.Settle(window);
        return new Host(services, window, view, (MainViewModel)view.DataContext!, scanner, opened);
    }

    private static T Named<T>(Window dialog, string name) where T : Control =>
        dialog.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    /// <summary>A control of the Tools panel (a template, built when the panel opens), by name.</summary>
    private static async Task<T> InToolsPanelAsync<T>(Window window, MainViewModel vm, string name) where T : Control
    {
        if (!vm.IsToolPanelOpen || vm.RibbonTab != RibbonTab.Home) vm.ToggleToolPanelCommand.Execute(RibbonTab.Home);
        await Ui.WaitUntilAsync(() => window.GetVisualDescendants().OfType<T>().Any(c => c.Name == name), window);
        return window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);
    }

    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled, $"{button.Name} is disabled");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    /// <summary>Runs the command and returns its dialog once the devices are listed.</summary>
    private static async Task<(Task Command, Window Dialog)> OpenDialogAsync(Host host)
    {
        Assert.True(host.Vm.AcquireFromScannerCommand.CanExecute(null));
        var command = host.Vm.AcquireFromScannerCommand.ExecuteAsync(null);
        await Ui.WaitUntilAsync(() => host.Window.OwnedWindows.Count == 1, host.Window);
        var dialog = host.Window.OwnedWindows[0];
        await Ui.WaitUntilAsync(() => Named<Button>(dialog, "ScanStart").IsEnabled, dialog);
        return (command, dialog);
    }

    private static int PageTiles(Window dialog) => Named<StackPanel>(dialog, "ScanPages").Children.Count;

    /// <summary>Presses Scan and waits for the pass to end with <paramref name="total"/> pages in the preview.</summary>
    private static async Task ScanAsync(Window dialog, int total)
    {
        Click(Named<Button>(dialog, "ScanStart"));
        await Ui.WaitUntilAsync(() => PageTiles(dialog) == total && Named<Button>(dialog, "ScanStart").IsEnabled, dialog);
    }

    private static (int Count, double Width, double Height) Pages(byte[] pdf)
    {
        using var document = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        return (document.PageCount, document.Pages[0].Width.Point, document.Pages[0].Height.Point);
    }

    [Fact]
    public Task Flatbed_TwoScans_BecomeANewUnsavedPdfOfTheSheetSize() => ui.RunAsync(async () =>
    {
        using var host = Show();
        var (command, dialog) = await OpenDialogAsync(host);

        Assert.Equal(["Scanner di prova", "Secondo scanner"], Named<ComboBox>(dialog, "ScanDevice").ItemsSource!.Cast<string>());
        Assert.False(Named<Button>(dialog, "ScanOk").IsEnabled); // nothing scanned yet
        Assert.False(Named<RadioButton>(dialog, "ScanAppend").IsEnabled); // no document open
        Named<ComboBox>(dialog, "ScanDevice").SelectedIndex = 1;
        Named<ComboBox>(dialog, "ScanDpi").SelectedIndex = ScanSettings.Resolutions.ToList().IndexOf(150);

        await ScanAsync(dialog, 1); // one sheet on the glass
        await ScanAsync(dialog, 2); // and the next
        Assert.Equal(Localizer.Instance.Format("Scan.Count", 2), Named<TextBlock>(dialog, "ScanCount").Text);
        // Each page is previewed.
        Assert.Equal(2, Named<StackPanel>(dialog, "ScanPages").GetVisualDescendants().OfType<Image>().Count(i => i.Source is not null));

        Click(Named<Button>(dialog, "ScanOk"));
        await command;

        Assert.NotNull(host.Opened.Pdf);
        Assert.EndsWith(".pdf", host.Opened.Title);
        var (count, width, height) = Pages(host.Opened.Pdf);
        Assert.Equal(2, count);
        Assert.Equal(FakeScanner.SheetInches.Width * 72, width, 0.5); // the sheet, whatever the resolution
        Assert.Equal(FakeScanner.SheetInches.Height * 72, height, 0.5);

        Assert.All(host.Scanner.Scans, s => Assert.Equal(("fake:flatbed-2", new ScanSettings(ScanSource.Flatbed, ScanColorMode.Color, 150)), (s.Device.Id, s.Settings)));
        // Remembered for the next scan.
        var settings = host.Services.GetRequiredService<ISettingsService>().Settings;
        Assert.Equal(("fake:flatbed-2", "Flatbed", "Color", 150), (settings.ScanDeviceId, settings.ScanSource, settings.ScanColor, settings.ScanDpi));
    });

    [Fact]
    public Task Feeder_PagesWithOneRemoved_AreAppendedToTheOpenDocument() => ui.RunAsync(async () =>
    {
        using var host = Show();
        using var temp = new TempFolder();
        await host.Vm.OpenPathAsync(temp.Write("open.pdf", TestPdf.Create(2)));
        await Ui.WaitUntilAsync(() => host.Vm.Pages.Count == 2 && !host.Vm.IsBusy, host.Window);
        var (command, dialog) = await OpenDialogAsync(host);

        Named<ComboBox>(dialog, "ScanSource").SelectedIndex = 1; // feeder
        Named<ComboBox>(dialog, "ScanColor").SelectedIndex = (int)ScanColorMode.BlackAndWhite;
        await ScanAsync(dialog, 3); // every sheet loaded, in one pass

        // The second page is removed in the preview.
        var remove = Named<StackPanel>(dialog, "ScanPages").GetVisualDescendants().OfType<Button>().ElementAt(1);
        Click(remove);
        Ui.Settle(dialog);
        Assert.Equal(2, PageTiles(dialog));

        var append = Named<RadioButton>(dialog, "ScanAppend");
        Assert.True(append.IsEnabled);
        append.IsChecked = true;
        Click(Named<Button>(dialog, "ScanOk"));
        await command;
        await Ui.WaitUntilAsync(() => !host.Vm.IsBusy, host.Window);

        Assert.Null(host.Opened.Pdf); // no new document
        Assert.Equal(4, host.Vm.Pages.Count);
        Assert.Equal(Localizer.Instance.Format("Status.ScanAppended", 2), host.Vm.StatusMessage);
        Assert.True(host.Vm.HasUnsavedChanges);
        Assert.Equal(ScanSource.Feeder, host.Scanner.Scans.Single().Settings.Source);

        // One undo step takes the scanned pages away again.
        Assert.True(host.Vm.UndoCommand.CanExecute(null));
        host.Vm.UndoCommand.Execute(null);
        await Ui.WaitUntilAsync(() => host.Vm.Pages.Count == 2, host.Window);
    });

    [Fact]
    public Task Ocr_WhenTicked_TheNewDocumentIsTheSearchableOne() => ui.RunAsync(async () =>
    {
        var searchable = TestPdf.Create(1);
        byte[]? recognised = null;
        var ocr = new Mock<IPdfOcrService>();
        ocr.Setup(o => o.MakeSearchableAsync(It.IsAny<byte[]>(), It.IsAny<OcrOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<byte[], OcrOptions?, CancellationToken>((pdf, _, _) => recognised = pdf)
            .ReturnsAsync(searchable);
        using var host = Show(s => s.AddSingleton(ocr.Object));
        var (command, dialog) = await OpenDialogAsync(host);

        await ScanAsync(dialog, 1);
        Named<CheckBox>(dialog, "ScanOcr").IsChecked = true;
        Click(Named<Button>(dialog, "ScanOk"));
        await command;

        Assert.NotNull(recognised);
        Assert.Equal(1, Pages(recognised).Count); // the OCR was given the PDF made from the scan
        Assert.Same(searchable, host.Opened.Pdf);
    });

    [Fact]
    public Task Ocr_WhenUnavailable_TheScanIsKeptAndTheUserIsTold() => ui.RunAsync(async () =>
    {
        var ocr = new Mock<IPdfOcrService>();
        ocr.Setup(o => o.MakeSearchableAsync(It.IsAny<byte[]>(), It.IsAny<OcrOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OcrUnavailableException("manca il motore"));
        using var host = Show(s => s.AddSingleton(ocr.Object));
        var (command, dialog) = await OpenDialogAsync(host);

        await ScanAsync(dialog, 1);
        Named<CheckBox>(dialog, "ScanOcr").IsChecked = true;
        Click(Named<Button>(dialog, "ScanOk"));

        // A message says the text was not recognised, before the document opens.
        await Ui.WaitUntilAsync(() => host.Window.OwnedWindows.Any(w => !ReferenceEquals(w, dialog)), host.Window);
        var notice = host.Window.OwnedWindows.Single(w => !ReferenceEquals(w, dialog));
        Ui.Settle(notice);
        Assert.Contains(notice.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("manca il motore") == true);
        Assert.Null(host.Opened.Pdf);
        notice.Close(0);
        await command;

        Assert.NotNull(host.Opened.Pdf);
        Assert.Equal(1, Pages(host.Opened.Pdf).Count);
    });

    [Fact]
    public Task EmptyFeeder_SaysSo_AndCancelMakesNothing() => ui.RunAsync(async () =>
    {
        using var host = Show();
        host.Scanner.FeederSheets = 0;
        var (command, dialog) = await OpenDialogAsync(host);

        Named<ComboBox>(dialog, "ScanSource").SelectedIndex = 1;
        Click(Named<Button>(dialog, "ScanStart"));
        var status = Named<TextBlock>(dialog, "ScanStatus");
        await Ui.WaitUntilAsync(() => status.Text == Localizer.Instance["Scan.Error.NoPaper"], dialog);
        Assert.Equal(0, PageTiles(dialog));
        Assert.False(Named<Button>(dialog, "ScanOk").IsEnabled);
        Assert.True(Named<Button>(dialog, "ScanStart").IsEnabled); // load paper and try again

        Click(Named<Button>(dialog, "ScanCancel"));
        await command;
        Assert.Null(host.Opened.Pdf);
        Assert.Null(host.Services.GetRequiredService<ISettingsService>().Settings.ScanDeviceId); // nothing remembered of a cancelled dialog
    });

    [Fact]
    public Task FailureMidStack_KeepsThePagesAlreadyScanned() => ui.RunAsync(async () =>
    {
        using var host = Show();
        host.Scanner.FeederSheets = 5;
        host.Scanner.Failure = (2, new ScanException(ScanError.PaperJam, "jam"));
        var (command, dialog) = await OpenDialogAsync(host);

        Named<ComboBox>(dialog, "ScanSource").SelectedIndex = 1;
        Click(Named<Button>(dialog, "ScanStart"));
        var status = Named<TextBlock>(dialog, "ScanStatus");
        await Ui.WaitUntilAsync(() => status.Text == Localizer.Instance["Scan.Error.PaperJam"], dialog);
        Assert.Equal(2, PageTiles(dialog));

        Click(Named<Button>(dialog, "ScanOk"));
        await command;
        Assert.Equal(2, Pages(host.Opened.Pdf!).Count);
    });

    [Fact]
    public Task NoScannerAccess_DisablesTheCommandAndSaysWhy() => ui.RunAsync(async () =>
    {
        // The test host's default is the service of a platform with no implementation.
        using var services = TestHost.Build();
        var view = services.GetRequiredService<DocumentView>();
        var window = new Window { Width = 1200, Height = 800, Content = view };
        window.Show();
        try
        {
            Ui.Settle(window);
            var vm = (MainViewModel)view.DataContext!;
            Assert.False(vm.IsScannerSupported);
            Assert.False(vm.AcquireFromScannerCommand.CanExecute(null));
            var hint = await InToolsPanelAsync<TextBlock>(window, vm, "ScanUnsupportedHint");
            Assert.True(hint.IsEffectivelyVisible);
            Assert.Equal(Localizer.Instance["Scan.Unsupported"], hint.Text);
            Assert.False((await InToolsPanelAsync<Button>(window, vm, "ScanButton")).IsEffectivelyEnabled);
        }
        finally
        {
            window.Close();
            Ui.Settle(window);
        }
    });

    [Fact]
    public Task WithScannerAccess_TheButtonIsEnabledAndTheHintHidden() => ui.RunAsync(async () =>
    {
        using var host = Show();
        Assert.True(host.Vm.IsScannerSupported);
        var button = await InToolsPanelAsync<Button>(host.Window, host.Vm, "ScanButton");
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        Assert.False((await InToolsPanelAsync<TextBlock>(host.Window, host.Vm, "ScanUnsupportedHint")).IsVisible);
    });

    // ── The image kept for a page ────────────────────────────────────────────

    [Theory]
    [InlineData(ScanColorMode.Color, true)]
    [InlineData(ScanColorMode.Color, false)] // a driver that writes no resolution in its bitmap
    [InlineData(ScanColorMode.Grayscale, false)]
    [InlineData(ScanColorMode.BlackAndWhite, false)]
    public async Task ScannedBitmap_IsStoredCompactly_AndKeepsTheSheetSize(ScanColorMode mode, bool driverResolution)
    {
        var settings = new ScanSettings(ScanSource.Flatbed, mode, 300);
        var bmp = FakeScanner.Sheet(settings, withResolution: driverResolution);

        var page = ScanImageEncoder.FromBitmap(bmp, mode, settings.Dpi);

        if (mode == ScanColorMode.BlackAndWhite)
        {
            Assert.Equal("BM"u8.ToArray(), page.Image[..2]); // 1-bit pages stay lossless bitmaps
            Assert.True(page.Image.Length < 100_000);
        }
        else
        {
            Assert.Equal(new byte[] { 0xFF, 0xD8 }, page.Image[..2]); // JPEG
            Assert.True(page.Image.Length < bmp.Length / 4, $"{page.Image.Length} of {bmp.Length} bytes");
        }

        using var services = TestHost.Build();
        var result = await services.GetRequiredService<IPdfImageImporter>()
            .CreatePdfAsync([new ImageInput("scan", () => page.Image)], new ImageImportOptions(ImagePageSize.ImageSize));
        var (count, width, height) = Pages(result.Pdf);
        Assert.Equal(1, count);
        Assert.Equal(FakeScanner.SheetInches.Width * 72, width, 0.5);
        Assert.Equal(FakeScanner.SheetInches.Height * 72, height, 0.5);
    }
}
