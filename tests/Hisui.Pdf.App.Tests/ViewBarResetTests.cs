using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>The pages-and-zoom bar opens where it was left, and a double tap on its grip puts it back at the bottom
/// centre, forgetting the stored place.</summary>
public class ViewBarResetTests(UiSession ui)
{
    [Fact]
    public Task AMovedBar_OpensWhereLeft_AndADoubleTapOnTheGripPutsItBack() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var settings = services.GetRequiredService<ISettingsService>().Settings;
        settings.ViewBarX = 0.25;
        settings.ViewBarY = 0.2;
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
            await Ui.WaitUntilAsync(() => bar.RenderTransform is TranslateTransform, window);
            Assert.Equal(HorizontalAlignment.Left, bar.HorizontalAlignment);
            Assert.Equal(VerticalAlignment.Top, bar.VerticalAlignment);

            grip.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, null!));
            Ui.Settle(window);

            Assert.Null(settings.ViewBarX);
            Assert.Null(settings.ViewBarY);
            Assert.Null(bar.RenderTransform);
            Assert.Equal(HorizontalAlignment.Center, bar.HorizontalAlignment);
            Assert.Equal(VerticalAlignment.Bottom, bar.VerticalAlignment);
        }
        finally
        {
            window.Close();
            Ui.Settle(window);
        }
    });
}
