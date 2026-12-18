using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.Views;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>A menu item on screen shows the app's shortcut text (<see cref="MenuGestures"/>) in place of the theme's
/// own, and follows a gesture set later.</summary>
public class MenuGestureTextTests(UiSession ui)
{
    [Fact]
    public Task MenuItem_ShowsTheAppsShortcutText() => ui.RunAsync(() =>
    {
        MenuGestures.Install();
        var up = new KeyGesture(Key.Up, KeyModifiers.Alt);
        var item = new MenuItem { Header = "Sposta su", InputGesture = up };
        var window = new Window { Width = 400, Height = 200, Content = new StackPanel { Children = { item } } };
        window.Show();
        try
        {
            Ui.Settle(window);
            var text = item.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PART_InputGestureText");
            Assert.Equal(MenuGestures.Format(up), text.Text);
            Assert.DoesNotContain("Arrow", text.Text); // the platform's own name for the key

            var rotate = new KeyGesture(Key.R, KeyModifiers.Control | KeyModifiers.Shift);
            item.InputGesture = rotate;
            Ui.Settle(window);
            Assert.Equal(MenuGestures.Format(rotate), text.Text);
        }
        finally
        {
            window.Close();
            Ui.Settle(window);
        }
        return Task.CompletedTask;
    });
}
