using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>A choice dialog shows every button: the area capture's four choices were cut off at the fixed width.</summary>
public class ChooseDialogWidthTests(UiSession ui)
{
    [Fact]
    public Task FourLongChoices_AllFitInsideTheDialog() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        var owner = new Views.MainWindow(services) { Width = 1196, Height = 768 };
        owner.Show();
        try
        {
            string[] choices = ["Annulla", "Copia negli appunti", "Salva come file...", "Aggiungi un commento sull'area"];
            Ui.Settle(owner);
            var vm = (MainViewModel)owner.CurrentView!.DataContext!;
            var chosen = vm.ChooseAsync!("Area catturata (749×265 px). Cosa vuoi farne?", choices);
            await Ui.WaitUntilAsync(() => owner.OwnedWindows.Count == 1, owner);
            var dialog = owner.OwnedWindows[0];
            Ui.Settle(dialog);

            var buttons = dialog.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Equal(choices.Length, buttons.Count);
            foreach (var button in buttons)
            {
                var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), dialog)!.Value.X;
                Assert.True(button.Bounds.Width > 0 && right <= dialog.ClientSize.Width,
                    $"'{button.Content}' ends at {right}, the dialog is {dialog.ClientSize.Width} wide");
            }
            Assert.True(dialog.ClientSize.Width >= 460);

            dialog.Close(1);
            Assert.Equal(1, await chosen);
        }
        finally
        {
            owner.Close();
            Ui.Settle(owner);
        }
    });
}
