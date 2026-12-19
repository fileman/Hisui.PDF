using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>The pages-and-zoom bar in its default place is docked under the page: the page scroller ends above it, so
/// the bar never covers the text. Dragged elsewhere it floats and the scroller takes the whole area again.</summary>
public class ViewBarDockTests(UiSession ui)
{
    [Fact]
    public Task ADockedBar_SitsUnderThePageScroller_AndAMovedOneFloatsOverIt() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var settings = services.GetRequiredService<ISettingsService>().Settings;
        var window = new Views.MainWindow(services) { Width = 1196, Height = 768 };
        window.Show();
        try
        {
            var view = window.CurrentView!;
            var vm = (MainViewModel)view.DataContext!;
            await vm.OpenPathAsync(temp.Write("doc.pdf", TestPdf.Create(3)));
            Ui.Settle(window);

            var bar = view.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ViewBar");
            var grip = view.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "ViewBarGrip");
            var scroller = view.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name is "ContinuousScroll" or "PreviewScroll" or "SpreadScroll" && s.IsVisible);
            await Ui.WaitUntilAsync(() => scroller.Margin.Bottom > 0, window);
            Ui.Settle(window);

            var host = (Visual)bar.Parent!;
            var barTop = bar.TranslatePoint(default, host)!.Value.Y;
            var scrollerBottom = scroller.TranslatePoint(new Point(0, scroller.Bounds.Height), host)!.Value.Y;
            Assert.True(barTop >= scrollerBottom, $"the bar starts at {barTop}, the page scroller ends at {scrollerBottom}");

            settings.ViewBarX = 0.5;
            settings.ViewBarY = 0.3;
            window.Width = 1100; // a resize places the bar again, now from the saved position
            Ui.Settle(window);
            await Ui.WaitUntilAsync(() => scroller.Margin.Bottom == 0, window);

            grip.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, null!));
            Ui.Settle(window);
            await Ui.WaitUntilAsync(() => scroller.Margin.Bottom > 0, window);
        }
        finally
        {
            window.Close();
            Ui.Settle(window);
        }
    });
}
