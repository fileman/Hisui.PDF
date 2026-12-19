using Avalonia.Controls;
using Avalonia.Threading;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>Session restore: the open tabs (file, page, zoom, the one in front) come back at the next start with no file.</summary>
public class SessionRestoreTests(UiSession ui)
{
    private static MainViewModel VmOf(TabItem tab) => (MainViewModel)((DocumentView)tab.Tag!).DataContext!;

    private static async Task CloseAsync(MainWindow window)
    {
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!closed && watch.ElapsedMilliseconds < 10_000)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(closed, "MainWindow did not close");
    }

    /// <summary>A window with the files open in tabs, each at the given page and zoom; the second tab in front.</summary>
    private static async Task<MainWindow> OpenSessionAsync(IServiceProvider services, string[] files, int[] pages, double[] zooms)
    {
        var window = new MainWindow(services) { Width = 1200, Height = 800 };
        window.Show();
        for (var i = 0; i < files.Length; i++)
        {
            window.OpenInTab(files[i]);
            var tabs = window.FindControl<TabControl>("Tabs")!;
            var vm = VmOf((TabItem)tabs.SelectedItem!);
            await Ui.WaitUntilAsync(() => vm.IsDocumentLoaded && !vm.IsBusy, window);
            vm.SelectedPage = vm.Pages[pages[i]];
            vm.SetZoomPercentCommand.Execute((zooms[i] * 100).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Ui.Settle(window);
        }
        return window;
    }

    private static string[] ThreeFiles(TempFolder temp) =>
        [temp.Write("a.pdf", TestPdf.Create(5)), temp.Write("b.pdf", TestPdf.Create(6)), temp.Write("c.pdf", TestPdf.Create(4))];

    [Fact]
    public Task ThreeTabs_AreSavedAndRestoredWithPageZoomAndSelection() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var files = ThreeFiles(temp);
        var settings = services.GetRequiredService<ISettingsService>().Settings;

        var first = await OpenSessionAsync(services, files, [2, 4, 1], [1.5, 0.5, 2.0]);
        var tabs1 = first.FindControl<TabControl>("Tabs")!;
        tabs1.SelectedItem = tabs1.Items.OfType<TabItem>().First(t => VmOf(t).CurrentPath == files[1]);
        Ui.Settle(first);
        first.SaveSession();
        await CloseAsync(first);

        Assert.Equal(3, settings.SessionTabs.Count);
        Assert.Equal(files, settings.SessionTabs.Select(t => t.Path));
        Assert.Equal(1, settings.SessionSelectedTab);

        var second = new MainWindow(services) { Width = 1200, Height = 800 };
        second.Show();
        try
        {
            second.RestoreSession();
            var tabs = second.FindControl<TabControl>("Tabs")!;
            await Ui.WaitUntilAsync(() => tabs.Items.OfType<TabItem>().Count(t => VmOf(t).IsDocumentLoaded && !VmOf(t).IsBusy) == 3, second);
            var vms = tabs.Items.OfType<TabItem>().Select(VmOf).ToList();
            Assert.Equal(files, vms.Select(v => v.CurrentPath));
            Assert.Equal([2, 4, 1], vms.Select(v => v.Pages.IndexOf(v.SelectedPage!)));
            Assert.Equal([1.5, 0.5, 2.0], vms.Select(v => Math.Round(v.ZoomLevel, 2)));
            Assert.Equal(files[1], VmOf((TabItem)tabs.SelectedItem!).CurrentPath);
        }
        finally { await CloseAsync(second); }
    });

    [Fact]
    public Task MissingFile_IsSkippedWithoutAnErrorOrAnEmptyTab() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var files = ThreeFiles(temp);
        var settings = services.GetRequiredService<ISettingsService>().Settings;
        settings.SessionTabs = [new(files[0], 1, 1.0), new(Path.Combine(temp.Path, "gone.pdf"), 0, 1.0), new(files[2], 3, 1.0)];
        settings.SessionSelectedTab = 2;

        var window = new MainWindow(services) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            window.RestoreSession();
            var tabs = window.FindControl<TabControl>("Tabs")!;
            await Ui.WaitUntilAsync(() => tabs.Items.OfType<TabItem>().Count(t => VmOf(t).IsDocumentLoaded && !VmOf(t).IsBusy) == 2, window);
            var vms = tabs.Items.OfType<TabItem>().Select(VmOf).ToList();
            Assert.Equal([files[0], files[2]], vms.Select(v => v.CurrentPath));
            Assert.Equal(3, vms[1].Pages.IndexOf(vms[1].SelectedPage!));
            Assert.Equal(files[2], VmOf((TabItem)tabs.SelectedItem!).CurrentPath);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task WithThePreferenceOff_NothingIsStoredOrRestored() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var files = ThreeFiles(temp);
        var settings = services.GetRequiredService<ISettingsService>().Settings;
        settings.RestoreSession = false;
        settings.SessionTabs = [new(files[0], 1, 1.0)]; // a list left from when it was on

        var window = await OpenSessionAsync(services, files, [1, 1, 1], [1, 1, 1]);
        window.SaveSession();
        Assert.Empty(settings.SessionTabs);
        await CloseAsync(window);

        settings.SessionTabs = [new(files[0], 1, 1.0)];
        var second = new MainWindow(services) { Width = 1200, Height = 800 };
        second.Show();
        try
        {
            second.RestoreSession();
            Ui.Settle(second);
            await Task.Delay(100);
            Ui.Settle(second);
            var tabs = second.FindControl<TabControl>("Tabs")!;
            Assert.Single(tabs.Items);
            Assert.False(VmOf((TabItem)tabs.SelectedItem!).IsDocumentLoaded);
        }
        finally { await CloseAsync(second); }
    });

    [Fact]
    public Task PasswordProtectedFile_IsNeverStoredNorReopened() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var plain = temp.Write("plain.pdf", TestPdf.Create(2));
        var locked = temp.Write("locked.pdf", TestPdf.Create(2, "secret"));
        var settings = services.GetRequiredService<ISettingsService>().Settings;
        settings.SessionTabs = [new(locked, 0, 1.0), new(plain, 0, 1.0)];

        var window = new MainWindow(services) { Width = 1200, Height = 800 };
        window.Show();
        var asked = 0;
        VmOf((TabItem)window.FindControl<TabControl>("Tabs")!.SelectedItem!).RequestPasswordAsync = () => { asked++; return Task.FromResult<string?>("secret"); };
        try
        {
            window.RestoreSession();
            var tabs = window.FindControl<TabControl>("Tabs")!;
            await Ui.WaitUntilAsync(() => tabs.Items.OfType<TabItem>().Any(t => VmOf(t).IsDocumentLoaded), window);
            await Task.Delay(100);
            Ui.Settle(window);
            Assert.Equal(0, asked);
            Assert.DoesNotContain(tabs.Items.OfType<TabItem>(), t => VmOf(t).CurrentPath == locked);
            window.SaveSession();
            Assert.Equal([plain], settings.SessionTabs.Select(t => t.Path));
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task RecentFile_ReopensWhereItWasLeft() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var file = temp.Write("long.pdf", TestPdf.Create(8));
        var settings = services.GetRequiredService<ISettingsService>().Settings;

        var window = new MainWindow(services) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            var tabs = window.FindControl<TabControl>("Tabs")!;
            var vm = VmOf((TabItem)tabs.SelectedItem!);
            var other = temp.Write("other.pdf", TestPdf.Create(2));
            await vm.OpenPathAsync(file);
            Assert.Equal(0, vm.Pages.IndexOf(vm.SelectedPage!)); // never opened before: the first page
            vm.SelectedPage = vm.Pages[5];
            vm.SetZoomPercentCommand.Execute("175");

            await vm.OpenPathAsync(other); // replaces it in this tab: where it was left is noted
            Assert.Equal(5, settings.RecentPositions[file].Page);
            Assert.Equal(1.75, settings.RecentPositions[file].Zoom, 2);

            await vm.OpenPathAsync(file); // opened again from the recent list: back where it was left
            Assert.Equal(5, vm.Pages.IndexOf(vm.SelectedPage!));
            Assert.Equal(1.75, vm.ZoomLevel, 2);
        }
        finally { await CloseAsync(window); }
    });
}
