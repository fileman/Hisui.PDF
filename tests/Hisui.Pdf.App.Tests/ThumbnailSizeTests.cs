using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>
/// The adjustable thumbnail size of the Pages panel: the minus/plus buttons in its header and Ctrl+wheel over the list
/// step it, the columns and the panel's width follow it, the thumbnails are rendered again for a larger box, and the
/// choice is kept in the settings, the same for every tab.
/// </summary>
public class ThumbnailSizeTests(UiSession ui)
{
    private static async Task<(Window Window, DocumentView View, MainViewModel Vm, ListBox Thumbs)> ShowDocumentAsync(
        IServiceProvider services, string path)
    {
        var view = services.GetRequiredService<DocumentView>();
        var window = new Window { Width = 1200, Height = 800, Content = view };
        window.Show();
        Ui.Settle(window);
        var vm = (MainViewModel)view.DataContext!;
        await vm.OpenPathAsync(path);
        var thumbs = view.FindControl<ListBox>("ThumbList")!;
        await Ui.WaitUntilAsync(() => vm.Pages.Count > 0 && vm.Pages.All(p => p.Thumbnail is not null) && thumbs.ItemsPanelRoot is VirtualizingWrapPanel, window, 30_000);
        return (window, view, vm, thumbs);
    }

    private static int Columns(ListBox thumbs)
    {
        var wrap = (VirtualizingWrapPanel)thumbs.ItemsPanelRoot!;
        return (int)Math.Round(thumbs.Bounds.Width / wrap.ItemWidth);
    }

    /// <summary>No realized thumbnail is wider than its column or sticks out of the list.</summary>
    private static void AssertItemsInsideTheirColumns(ListBox thumbs, string step)
    {
        var wrap = (VirtualizingWrapPanel)thumbs.ItemsPanelRoot!;
        var realized = thumbs.GetRealizedContainers().Where(c => c.IsVisible).ToList();
        Assert.True(realized.Count > 0, $"{step}: nothing realized");
        Assert.All(realized, c =>
        {
            Assert.True(c.Bounds.Width <= wrap.ItemWidth + 0.5, $"{step}: an item {c.Bounds.Width:F0} wide in a column of {wrap.ItemWidth:F0}");
            Assert.True(c.Bounds.Left >= -0.5 && c.Bounds.Right <= thumbs.Bounds.Width + 0.5, $"{step}: an item at {c.Bounds.Left:F0}..{c.Bounds.Right:F0} leaves the list ({thumbs.Bounds.Width:F0})");
        });
    }

    [Fact]
    public void Sizes_SnapToTheirSteps_AndTheStandardSizeKeepsTheKnownGeometry()
    {
        Assert.Equal(1, ThumbnailSizes.Snap(1.1));
        Assert.Equal(1.25, ThumbnailSizes.Snap(1.2));
        Assert.Equal(ThumbnailSizes.Min, ThumbnailSizes.Snap(0));
        Assert.Equal(ThumbnailSizes.Max, ThumbnailSizes.Snap(99));
        Assert.Equal(ThumbnailSizes.Default, ThumbnailSizes.Snap(double.NaN));

        // The standard size is the one-column panel as it was: a 96×130 box, a 112 px column, a 152 px panel.
        Assert.Equal(96, ThumbnailSizes.SlotWidth(1) + ThumbnailSizes.Border);
        Assert.Equal(130, ThumbnailSizes.SlotHeight(1) + ThumbnailSizes.Border);
        Assert.Equal(112, ThumbnailSizes.ColumnWidth(1));
        Assert.Equal(166, ThumbnailSizes.ItemHeight(1));
        Assert.Equal(152, ThumbnailSizes.PanelWidth(1));
        Assert.Equal(140, ThumbnailSizes.PanelMinWidth(1));
        Assert.Equal(32, ThumbnailSizes.DpiFor(1));

        // A small size never makes the panel narrower than the standard one; a large one gets a whole column.
        Assert.Equal(152, ThumbnailSizes.PanelWidth(ThumbnailSizes.Min));
        Assert.True(ThumbnailSizes.PanelMinWidth(ThumbnailSizes.Max) >= ThumbnailSizes.ColumnWidth(ThumbnailSizes.Max) + 28);
        // At least two image pixels per slot pixel at every size (A4: 8.27 in wide).
        for (var size = ThumbnailSizes.Min; size <= ThumbnailSizes.Max; size += ThumbnailSizes.Step)
            Assert.True(8.27 * ThumbnailSizes.DpiFor(size) >= 2 * ThumbnailSizes.SlotWidth(size), $"size {size}");
    }

    [Fact]
    public Task Layout_FollowsTheSize_OneColumnAtThePanelsWidth_MoreWhenTheSplitterMakesRoom() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, view, vm, thumbs) = await ShowDocumentAsync(services, temp.Write("doc.pdf", TestPdf.Create(40)));
        try
        {
            var column = view.FindControl<Grid>("BodyGrid")!.ColumnDefinitions[2];

            // Standard size: the panel as it was, one column.
            Assert.Equal(1, vm.ThumbnailSize);
            Assert.Equal(152, column.Width.Value);
            Assert.Equal(1, Columns(thumbs));
            Assert.All(vm.Pages, p => Assert.True(p.ThumbWidth <= 96 && p.ThumbHeight <= 130));
            AssertItemsInsideTheirColumns(thumbs, "standard");

            // The splitter makes room for two columns of the standard size.
            column.Width = new GridLength(300);
            Ui.Settle(window);
            Assert.Equal(2, Columns(thumbs));
            AssertItemsInsideTheirColumns(thumbs, "standard, wide");

            // The largest size in the same panel: one column again, the boxes twice as large, the panel left alone.
            vm.ThumbnailSize = ThumbnailSizes.Max;
            Ui.Settle(window);
            Assert.Equal(300, column.Width.Value);
            Assert.Equal(1, Columns(thumbs));
            Assert.All(vm.Pages, p => Assert.True(p.ThumbHeight > 250 && p.ThumbHeight <= 258, $"box height {p.ThumbHeight}"));
            AssertItemsInsideTheirColumns(thumbs, "large");

            // ... and two columns once the splitter gives them room.
            column.Width = new GridLength(2 * ThumbnailSizes.ColumnWidth(ThumbnailSizes.Max) + 40);
            Ui.Settle(window);
            Assert.Equal(2, Columns(thumbs));
            AssertItemsInsideTheirColumns(thumbs, "large, wide");

            // The smallest size in that panel: more columns still.
            vm.ThumbnailSize = ThumbnailSizes.Min;
            Ui.Settle(window);
            Assert.True(Columns(thumbs) >= 4, $"{Columns(thumbs)} columns");
            Assert.All(vm.Pages, p => Assert.True(p.ThumbHeight <= 98, $"box height {p.ThumbHeight}"));
            AssertItemsInsideTheirColumns(thumbs, "small, wide");
        }
        finally
        {
            window.Close();
            vm.Close();
        }
    });

    [Fact]
    public Task APanelAtItsOwnWidth_GrowsAndShrinksWithTheSize_AndNeverCutsAColumn() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, view, vm, thumbs) = await ShowDocumentAsync(services, temp.Write("doc.pdf", TestPdf.Create(40)));
        try
        {
            var column = view.FindControl<Grid>("BodyGrid")!.ColumnDefinitions[2];

            vm.ThumbnailSize = ThumbnailSizes.Max;
            Ui.Settle(window);
            Assert.Equal(ThumbnailSizes.PanelWidth(ThumbnailSizes.Max), column.Width.Value);
            Assert.Equal(ThumbnailSizes.PanelMinWidth(ThumbnailSizes.Max), column.MinWidth);
            Assert.True(thumbs.Bounds.Width >= ThumbnailSizes.ColumnWidth(ThumbnailSizes.Max), $"the list is {thumbs.Bounds.Width:F0} wide");
            Assert.Equal(1, Columns(thumbs));
            AssertItemsInsideTheirColumns(thumbs, "large");

            vm.ThumbnailSize = 1;
            Ui.Settle(window);
            Assert.Equal(152, column.Width.Value);
            Assert.Equal(1, Columns(thumbs));

            // The current page stays in sight when the rows move under the viewport.
            vm.SelectedPage = vm.Pages[30];
            Ui.Settle(window);
            vm.ThumbnailSize = 1.5;
            Ui.Settle(window);
            var scroll = thumbs.GetVisualDescendants().OfType<ScrollViewer>().First();
            var selected = thumbs.ContainerFromIndex(30);
            Assert.NotNull(selected);
            Assert.True(selected.Bounds.Bottom > scroll.Offset.Y && selected.Bounds.Top < scroll.Offset.Y + scroll.Viewport.Height, "the selected page is in view");
        }
        finally
        {
            window.Close();
            vm.Close();
        }
    });

    [Fact]
    public Task ALargerSize_RendersTheThumbnailsAgain_SharpForTheNewBox() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, _, vm, _) = await ShowDocumentAsync(services, temp.Write("doc.pdf", TestPdf.Create(6)));
        try
        {
            var before = vm.Pages.Select(p => p.Thumbnail!).ToList();
            var width = before[0].Size.Width; // A4 at 32 DPI

            // Up to the size the standard bitmap is sharp for, nothing is rendered again.
            vm.ThumbnailSize = 1.25;
            Ui.Settle(window);
            await Task.Delay(100);
            Ui.Settle(window);
            Assert.Equal(before, vm.Pages.Select(p => p.Thumbnail!));

            vm.ThumbnailSize = ThumbnailSizes.Max;
            // The pages keep the thumbnail they have (never blank) until the sharper one arrives.
            Assert.All(vm.Pages, p => Assert.NotNull(p.Thumbnail));
            await Ui.WaitUntilAsync(() => vm.Pages.All(p => p.Thumbnail is { } t && t.Size.Width > width), window, 30_000);
            Assert.All(vm.Pages, p =>
            {
                Assert.Equal(1.5, p.Thumbnail!.Size.Width / width, 0.02); // 48 DPI instead of 32
                Assert.True(p.Thumbnail.Size.Width >= 2 * p.ImageWidth, $"{p.Thumbnail.Size.Width:F0} image pixels for a box of {p.ImageWidth:F0}");
                Assert.True(p.ImageWidth > 150, $"the image is shown {p.ImageWidth:F0} wide");
            });

            // Back to a small size: the box shrinks at once; the bitmaps are rendered for it again (never stretched up).
            vm.ThumbnailSize = ThumbnailSizes.Min;
            Assert.All(vm.Pages, p => Assert.True(p.ImageWidth < 80));
            await Ui.WaitUntilAsync(() => vm.Pages.All(p => p.Thumbnail is { } t && Math.Abs(t.Size.Width - width) < 1), window, 30_000);
        }
        finally
        {
            window.Close();
            vm.Close();
        }
    });

    [Fact]
    public Task TheSize_IsSaved_SharedByEveryTab_AndReadAgainAtTheNextStart() => ui.RunAsync(() =>
    {
        using var services = TestHost.Build();
        var settings = services.GetRequiredService<ISettingsService>().Settings;
        var first = services.GetRequiredService<MainViewModel>();
        var second = services.GetRequiredService<MainViewModel>(); // another tab
        // A tab of another process's settings (another test host) is not touched.
        using var otherServices = TestHost.Build();
        var stranger = otherServices.GetRequiredService<MainViewModel>();
        try
        {
            Assert.Equal(1, settings.ThumbnailSize);
            Assert.Equal(1, first.ThumbnailSize);

            first.LargerThumbnailsCommand.Execute(null);
            Assert.Equal(1.25, first.ThumbnailSize);
            Assert.Equal(1.25, settings.ThumbnailSize);
            Assert.Equal(1.25, second.ThumbnailSize);
            Assert.Equal(1, stranger.ThumbnailSize);

            second.ThumbnailSize = 1.8; // not a step: snapped
            Assert.Equal(1.75, second.ThumbnailSize);
            Assert.Equal(1.75, first.ThumbnailSize);
            Assert.Equal(1.75, settings.ThumbnailSize);

            // The limits: the commands stop there.
            first.ThumbnailSize = ThumbnailSizes.Max;
            Assert.False(first.LargerThumbnailsCommand.CanExecute(null));
            Assert.True(first.SmallerThumbnailsCommand.CanExecute(null));
            first.ThumbnailSize = ThumbnailSizes.Min;
            Assert.True(first.LargerThumbnailsCommand.CanExecute(null));
            Assert.False(first.SmallerThumbnailsCommand.CanExecute(null));
            Assert.Equal(ThumbnailSizes.Min, settings.ThumbnailSize);

            // A new tab, and the next start (the settings file read again), open at the saved size.
            first.ThumbnailSize = 1.5;
            var third = services.GetRequiredService<MainViewModel>();
            Assert.Equal(1.5, third.ThumbnailSize);
            third.Close();

            var reread = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
            Assert.Equal(1.5, reread.ThumbnailSize);
            using var restarted = TestHost.Build(s => s.AddSingleton<ISettingsService>(new FixedSettings(reread)));
            var afterRestart = restarted.GetRequiredService<MainViewModel>();
            Assert.Equal(1.5, afterRestart.ThumbnailSize);
            afterRestart.Close();

            // Settings written before the size existed, or damaged: the standard size.
            Assert.Equal(1, JsonSerializer.Deserialize<AppSettings>("{}")!.ThumbnailSize);
            using var damaged = TestHost.Build(s => s.AddSingleton<ISettingsService>(new FixedSettings(new AppSettings { ThumbnailSize = -3 })));
            var clamped = damaged.GetRequiredService<MainViewModel>();
            Assert.Equal(ThumbnailSizes.Min, clamped.ThumbnailSize);
            clamped.Close();
        }
        finally
        {
            first.Close();
            second.Close();
            stranger.Close();
        }
        return Task.CompletedTask;
    });

    private sealed class FixedSettings(AppSettings settings) : ISettingsService
    {
        public AppSettings Settings { get; } = settings;
        public void AddRecentFile(string path) { }
        public void RemoveRecentFile(string path) { }
        public void SetPinned(string path, bool pinned) { }
        public void ClearRecentFiles() { }
        public void Save() { }
    }

    [Fact]
    public Task TheHeaderButtons_AndCtrlWheelOverTheList_StepTheSize() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, view, vm, thumbs) = await ShowDocumentAsync(services, temp.Write("doc.pdf", TestPdf.Create(40)));
        try
        {
            var larger = view.FindControl<Button>("ThumbLargerButton")!;
            var smaller = view.FindControl<Button>("ThumbSmallerButton")!;
            Assert.True(larger.IsEffectivelyVisible && smaller.IsEffectivelyVisible);
            Assert.True(larger.Bounds.Width > 0 && smaller.Bounds.Width > 0);
            // Both fit in the header of the panel at its own width, beside the page count.
            var panel = (Visual)thumbs.Parent!.Parent!;
            Assert.True(larger.TranslatePoint(new Point(larger.Bounds.Width, 0), panel)!.Value.X <= panel.Bounds.Width + 4.5);
            foreach (var language in new[] { "it", "en" })
            {
                Assert.False(string.IsNullOrWhiteSpace(LocalizedText(language, "Thumbs.Larger")), language);
                Assert.False(string.IsNullOrWhiteSpace(LocalizedText(language, "Thumbs.Smaller")), language);
            }
            Assert.NotEqual(LocalizedText("it", "Thumbs.Larger"), LocalizedText("en", "Thumbs.Larger"));

            Click(window, larger);
            Assert.Equal(1.25, vm.ThumbnailSize);
            Click(window, smaller);
            Click(window, smaller);
            Assert.Equal(0.75, vm.ThumbnailSize);
            Assert.False(smaller.IsEffectivelyEnabled);

            // Ctrl+wheel over the list: up enlarges, down reduces, and the list does not scroll meanwhile.
            var scroll = thumbs.GetVisualDescendants().OfType<ScrollViewer>().First();
            var over = thumbs.TranslatePoint(new Point(thumbs.Bounds.Width / 2, 200), window)!.Value;
            window.MouseMove(over);
            window.MouseWheel(over, new Vector(0, 1), RawInputModifiers.Control);
            Ui.Settle(window);
            Assert.Equal(1, vm.ThumbnailSize);
            var offset = scroll.Offset.Y;
            window.MouseWheel(over, new Vector(0, -1), RawInputModifiers.Control);
            window.MouseWheel(over, new Vector(0, -1), RawInputModifiers.Control); // at the limit: nothing, no scroll either
            Ui.Settle(window);
            Assert.Equal(0.75, vm.ThumbnailSize);
            Assert.Equal(offset, scroll.Offset.Y);

            // A plain wheel still scrolls the list and leaves the size alone.
            window.MouseWheel(over, new Vector(0, -1), RawInputModifiers.None);
            Ui.Settle(window);
            Assert.Equal(0.75, vm.ThumbnailSize);
            Assert.True(scroll.Offset.Y > offset, "the list scrolled");
        }
        finally
        {
            window.Close();
            vm.Close();
        }
    });

    private static void Click(Window window, Button button)
    {
        var centre = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
        Ui.Settle(window);
    }

    private static string LocalizedText(string language, string key)
    {
        using var stream = Avalonia.Platform.AssetLoader.Open(new Uri($"avares://Hisui.Pdf.App/Assets/i18n/{language}.json"));
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.GetProperty(key).GetString()!;
    }
}
