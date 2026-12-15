using System.ComponentModel;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>
/// The virtualized thumbnail strip: <see cref="VirtualizingWrapPanel"/> as DocumentView's ThumbList panel, and
/// <see cref="PageList"/> (one Reset per page-list rebuild), with their MainViewModel / DocumentView wiring: regression
/// tests for a4b0a9a ("Keep long documents cheap on the UI thread").
/// </summary>
public class ThumbnailPanelTests(UiSession ui)
{
    // 20 portrait pages then 180 landscape ones: rows of two heights, the mix that once placed the realized rows
    // thousands of pixels away from the viewport after a jump (the estimate changed while the band was being placed).
    private static readonly bool[] Mixed = [.. Enumerable.Repeat(false, 20), .. Enumerable.Repeat(true, 180)];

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
        // Every thumbnail rendered: each page's box has its final height (no hint changes left while measuring).
        await Ui.WaitUntilAsync(() => vm.Pages.Count > 0 && vm.Pages.All(p => p.Thumbnail is not null) && thumbs.ItemsPanelRoot is VirtualizingWrapPanel, window, 30_000);
        return (window, view, vm, thumbs);
    }

    private static ScrollViewer ScrollOf(ListBox list) => list.GetVisualDescendants().OfType<ScrollViewer>().First();

    /// <summary>The realized containers are contiguous and span the viewport (no blank strip), and the extent and offset
    /// do not move when the panel lays out again without a scroll.</summary>
    private static void AssertViewportCoveredAndStable(Window window, ListBox thumbs, string step)
    {
        var scroll = ScrollOf(thumbs);
        var panel = (VirtualizingWrapPanel)thumbs.ItemsPanelRoot!;
        var top = scroll.Offset.Y;
        var bottom = Math.Min(top + scroll.Viewport.Height, scroll.Extent.Height);
        var realized = thumbs.GetRealizedContainers().Where(c => c.IsVisible).ToList();
        Assert.True(realized.Count > 0, $"{step}: nothing realized");
        var indices = realized.Select(thumbs.IndexFromContainer).Order().ToList();
        Assert.Equal(Enumerable.Range(indices[0], indices.Count), indices); // contiguous: no hole in the band
        var first = realized.Min(c => c.Bounds.Top);
        var last = realized.Max(c => c.Bounds.Bottom);
        Assert.True(first <= top + 1 && last >= bottom - 1,
            $"{step}: realized {first:F0}..{last:F0} does not cover the viewport {top:F0}..{bottom:F0} (indices {indices[0]}..{indices[^1]})");

        var extent = scroll.Extent.Height;
        for (var pass = 0; pass < 2; pass++)
        {
            panel.InvalidateMeasure();
            Ui.Settle(window);
            Assert.True(Math.Abs(scroll.Extent.Height - extent) <= 0.5, $"{step}: extent {extent:F1} -> {scroll.Extent.Height:F1} without a scroll");
            Assert.True(Math.Abs(scroll.Offset.Y - top) <= 0.5, $"{step}: offset {top:F1} -> {scroll.Offset.Y:F1} without a scroll");
        }
    }

    [Fact]
    public Task MixedOrientation_JumpsToMiddleAndEnd_ShowRealizedRowsAndAStableExtent() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, _, vm, thumbs) = await ShowDocumentAsync(services, temp.Write("mixed.pdf", TestPdf.Create(Mixed)));
        try
        {
            Assert.Equal(200, vm.Pages.Count);
            Assert.True(thumbs.GetRealizedContainers().Count() < vm.Pages.Count, "the strip is virtualized");
            var scroll = ScrollOf(thumbs);
            Assert.True(scroll.Extent.Height > 3 * scroll.Viewport.Height, "the strip scrolls");
            AssertViewportCoveredAndStable(window, thumbs, "top");

            foreach (var (step, fraction) in new[] { ("middle", 0.5), ("end", 1.0), ("quarter", 0.25), ("three quarters", 0.75) })
            {
                var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                scroll.Offset = new Vector(0, max * fraction);
                Ui.Settle(window);
                AssertViewportCoveredAndStable(window, thumbs, step);
            }

            // Selecting a far page from the view model scrolls it into view, at its real place.
            vm.SelectedPage = vm.Pages[180];
            Ui.Settle(window);
            var target = thumbs.ContainerFromIndex(180);
            Assert.NotNull(target);
            var offset = scroll.Offset.Y;
            Assert.True(target.Bounds.Bottom > offset && target.Bounds.Top < offset + scroll.Viewport.Height, "the selected page is in view");
            AssertViewportCoveredAndStable(window, thumbs, "select p181");
        }
        finally
        {
            window.Close();
            vm.Close();
        }
    });

    /// <summary>The panel's handlers on the page view models: one per page while the strip is shown, none on the pages a
    /// Reset replaced (a reopen, an undo), none at all once the strip leaves the tree (a closed or hidden document's
    /// pages are not kept alive by it).</summary>
    [Fact]
    public Task PanelHandlers_FollowTheShownPages_AndAreDetachedAfterResetAndRemoval() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, view, vm, thumbs) = await ShowDocumentAsync(services, temp.Write("a.pdf", TestPdf.Create(30)));
        try
        {
            var first = vm.Pages.ToList();
            Assert.All(first, p => Assert.Equal(1, PanelHandlers(p)));

            await vm.OpenPathAsync(temp.Write("b.pdf", TestPdf.Create(Mixed.Take(40))));
            await Ui.WaitUntilAsync(() => vm.Pages.Count == 40 && vm.Pages.All(p => p.Thumbnail is not null), window, 30_000);
            var second = vm.Pages.ToList();
            Assert.Empty(first.Intersect(second));
            Assert.All(first, p => Assert.Equal(0, PanelHandlers(p))); // the Reset unhooked the replaced pages
            Assert.All(second, p => Assert.Equal(1, PanelHandlers(p)));

            window.Content = null; // the document view leaves the tree (closed tab, other window)
            Ui.Settle(window);
            Assert.All(second, p => Assert.Equal(0, PanelHandlers(p)));

            window.Content = view; // and comes back
            Ui.Settle(window);
            Assert.All(second, p => Assert.Equal(1, PanelHandlers(p)));
        }
        finally
        {
            window.Close();
            vm.Close();
        }
    });

    private static readonly FieldInfo PropertyChangedField =
        typeof(ObservableObject).GetField(nameof(ObservableObject.PropertyChanged), BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static int PanelHandlers(PageItemViewModel page) =>
        (PropertyChangedField.GetValue(page) as PropertyChangedEventHandler)?.GetInvocationList()
            .Count(d => d.Target is VirtualizingWrapPanel) ?? 0;

    // ── The panel alone, under a plain ListBox: what a bulk update of every page costs it ──

    private static (Window Window, ListBox List, VirtualizingWrapPanel Panel, Func<int> HintReads) PanelHost(PageList pages)
    {
        var reads = 0;
        var panel = new VirtualizingWrapPanel
        {
            ItemWidth = 110,
            // As DocumentView wires it.
            ItemHeightHintPropertyName = nameof(PageItemViewModel.ThumbHeight),
            ItemHeightHint = item =>
            {
                reads++;
                return item is PageItemViewModel page ? page.ThumbHeight : double.NaN;
            },
        };
        var list = new ListBox
        {
            ItemsSource = pages,
            ItemsPanel = new FuncTemplate<Panel?>(() => panel),
            ItemTemplate = new FuncDataTemplate<PageItemViewModel>((_, _) => new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new Border
                    {
                        [!Layoutable.WidthProperty] = new Binding(nameof(PageItemViewModel.ThumbWidth)),
                        [!Layoutable.HeightProperty] = new Binding(nameof(PageItemViewModel.ThumbHeight)),
                    },
                    new TextBlock { [!TextBlock.TextProperty] = new Binding(nameof(PageItemViewModel.Label)) },
                },
            }),
        };
        var window = new Window { Width = 240, Height = 600, Content = list };
        window.Show();
        Ui.Settle(window);
        return (window, list, panel, () => reads);
    }

    private static List<PageItemViewModel> MakePages(int count) =>
        Enumerable.Range(0, count).Select(i => new PageItemViewModel(1, i) { Label = (i + 1).ToString(), ThumbHeight = i % 3 == 0 ? 68 : 130 }).ToList();

    /// <summary>
    /// A bulk update of every page's box (thumbnails dropped or arriving, a rotation of all pages) invalidates the panel's
    /// measure once: the first notification reads its page's height and invalidates, the others find the measure invalid
    /// and return (no scan of the item list per notification, which was O(pages²)); the layout that follows reads every
    /// page's height once. Notifications of other properties (a zoom step changing every page's display size) cost nothing.
    /// </summary>
    [Fact]
    public Task BulkUpdateOfEveryPage_InvalidatesTheMeasureOnce() => ui.RunAsync(() =>
    {
        const int count = 2000;
        var pages = new PageList();
        pages.ReplaceAll(MakePages(count));
        var (window, _, panel, reads) = PanelHost(pages);
        try
        {
            Assert.True(panel.IsMeasureValid);

            var before = reads();
            foreach (var page in pages) page.SetZoom(1.5); // DisplayWidth / DisplayHeight: not the hint
            Assert.Equal(before, reads());
            Assert.True(panel.IsMeasureValid);

            before = reads();
            foreach (var page in pages) page.ThumbHeight = page.ThumbHeight == 130 ? 68 : 130;
            Assert.Equal(1, reads() - before); // only the first notification looked at its page
            Assert.False(panel.IsMeasureValid);

            before = reads();
            Ui.Settle(window);
            Assert.True(panel.IsMeasureValid);
            Assert.Equal(count, reads() - before); // one measure: every hint read once
        }
        finally
        {
            window.Close();
        }
        return Task.CompletedTask;
    });

    /// <summary><see cref="PageList.ReplaceAll"/> raises one Reset (not a Clear and one Add per page), and the panel
    /// drops the replaced pages' handlers and containers with it.</summary>
    [Fact]
    public Task ReplaceAll_RaisesOneReset_AndThePanelLetsTheOldPagesGo() => ui.RunAsync(() =>
    {
        var pages = new PageList();
        pages.ReplaceAll(MakePages(300));
        var (window, list, _, _) = PanelHost(pages);
        try
        {
            var old = pages.ToList();
            Assert.All(old, p => Assert.Equal(1, PanelHandlers(p)));
            var events = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
            pages.CollectionChanged += (_, e) => events.Add(e.Action);

            var fresh = MakePages(250);
            pages.ReplaceAll(fresh);
            Ui.Settle(window);

            Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Reset], events);
            Assert.Equal(fresh, pages);
            Assert.All(old, p => Assert.Equal(0, PanelHandlers(p)));
            Assert.All(fresh, p => Assert.Equal(1, PanelHandlers(p)));
            Assert.All(list.GetRealizedContainers(), c => Assert.Contains(c.DataContext as PageItemViewModel, fresh));
        }
        finally
        {
            window.Close();
        }
        return Task.CompletedTask;
    });
}
