using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>How MainWindow hosts its tabs' document views (the real window, on the headless platform).</summary>
public class MainWindowTabTests(UiSession ui)
{
    // Two tabs: a document with a few pages (its thumbnails realized) and an empty one, the document's tab selected.
    private static async Task<(MainWindow Window, TabControl Tabs, TabItem DocTab, TabItem OtherTab, DocumentView View)> TwoTabsAsync(
        IServiceProvider services, TempFolder temp)
    {
        var window = new MainWindow(services) { Width = 1200, Height = 800 };
        window.Show();
        var tabs = window.FindControl<TabControl>("Tabs")!;
        var docTab = (TabItem)tabs.SelectedItem!;
        var view = (DocumentView)docTab.Tag!;
        var vm = (MainViewModel)view.DataContext!;
        window.OpenInTab(); // a second, empty tab; it comes forward
        var otherTab = (TabItem)tabs.SelectedItem!;
        Assert.NotSame(docTab, otherTab);
        tabs.SelectedItem = docTab;
        Ui.Settle(window);

        try
        {
            await vm.OpenPathAsync(temp.Write("doc.pdf", TestPdf.Create(4)));
            await Ui.WaitUntilAsync(() => vm.Pages.Count == 4 && view.FindControl<ListBox>("ThumbList")!.ContainerFromIndex(0) is not null, window);
        }
        catch
        {
            await CloseAsync(window);
            throw;
        }
        return (window, tabs, docTab, otherTab, view);
    }

    /// <summary>Closes the window and checks it is gone: MainWindow cancels the first close and closes again after an
    /// async confirmation (OnClosing), and a window left open would stay in its static window list for later tests.</summary>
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
        Assert.False(window.IsVisible);
        Assert.Null(MainWindow.Active); // MainWindow's static window list is empty again
    }

    /// <summary>
    /// Regression (2fd8f99): the pane hosted the view as a Border's child, so every tab switch took the whole view out of
    /// the logical tree and back. On the way back Avalonia re-applied every style and rebuilt every item template: each
    /// page's thumbnail, O(pages), about 0.4 s for 500 pages. The window must stay the view's logical parent while the
    /// tab lives; a switch only moves the view visually, and the thumbnails' templates survive.
    /// </summary>
    [Fact]
    public Task TabSwitch_KeepsTheViewLogicallyParented_AndDoesNotRebuildThumbnails() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, tabs, docTab, otherTab, view) = await TwoTabsAsync(services, temp);
        try
        {
            var thumbs = view.FindControl<ListBox>("ThumbList")!;
            var container = (ListBoxItem)thumbs.ContainerFromIndex(0)!;
            var thumbnail = container.Presenter!.Child;
            Assert.NotNull(thumbnail);
            var parentAtOpen = view.GetLogicalParent();

            var logicalDetaches = 0;
            view.DetachedFromLogicalTree += (_, _) => logicalDetaches++;
            var visualDetaches = 0;
            view.DetachedFromVisualTree += (_, _) => visualDetaches++;
            var parentsWhileHidden = new List<ILogical?>();

            for (var round = 0; round < 3; round++)
            {
                tabs.SelectedItem = otherTab;
                Ui.Settle(window);
                parentsWhileHidden.Add(view.GetLogicalParent());
                tabs.SelectedItem = docTab;
                Ui.Settle(window);
            }

            Assert.Equal(3, visualDetaches); // the switches did happen: the view left the pane each time
            Assert.True(view.IsInWindow());
            // The cost the fix removed: the thumbnail's item template is not built again.
            Assert.Same(container, thumbs.ContainerFromIndex(0));
            Assert.Same(thumbnail, container.Presenter!.Child);
            // Its cause: the view never leaves the logical tree, the window stays its parent, shown or not.
            Assert.Equal(0, logicalDetaches);
            Assert.Same(window, parentAtOpen);
            Assert.All(parentsWhileHidden, parent => Assert.Same(window, parent));
            Assert.Same(window, view.GetLogicalParent());
        }
        finally
        {
            await CloseAsync(window);
        }
    });

    /// <summary>
    /// Regression: SelectionChanged is a bubbling routed event, so a ListBox inside the shown document (the thumbnail
    /// strip selecting a page) reached MainWindow's Tabs.SelectionChanged handler, which re-hosted the panes: the view
    /// was detached and attached again on every page selection. The handler must ignore events that are not the tab
    /// control's own (the guard <c>if (!ReferenceEquals(e.Source, Tabs)) return;</c>).
    /// </summary>
    [Fact]
    public Task SelectionChangedFromAListInsideTheDocument_DoesNotRehostTheView() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, tabs, docTab, _, view) = await TwoTabsAsync(services, temp);
        try
        {
            var vm = (MainViewModel)view.DataContext!;
            var thumbs = view.FindControl<ListBox>("ThumbList")!;
            var bubbled = 0;
            tabs.AddHandler(SelectingItemsControl.SelectionChangedEvent, (_, e) =>
            {
                if (ReferenceEquals(e.Source, thumbs)) bubbled++;
            });
            var detaches = 0;
            view.DetachedFromVisualTree += (_, _) => detaches++;

            vm.SelectedPage = vm.Pages[2];
            Ui.Settle(window);
            vm.SelectedPage = vm.Pages[1];
            Ui.Settle(window);

            Assert.True(bubbled >= 2, $"the thumbnail strip's selection changes must reach the tab control ({bubbled})");
            Assert.Same(docTab, tabs.SelectedItem);
            Assert.Equal(0, detaches);
            Assert.True(view.IsInWindow());
            Assert.Same(vm.Pages[1], thumbs.SelectedItem);
        }
        finally
        {
            await CloseAsync(window);
        }
    });
}

internal static class VisualExtensions
{
    public static bool IsInWindow(this Visual visual) => TopLevel.GetTopLevel(visual) is not null;
}
