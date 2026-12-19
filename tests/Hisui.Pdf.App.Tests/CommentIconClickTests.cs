using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Hisui.Pdf.Core.Model;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>A comment's icon on the page answers a click with the Comments panel closed: the panel opens on it, so
/// its text shows (it did nothing unless the panel was already open).</summary>
public class CommentIconClickTests(UiSession ui)
{
    [Fact]
    public Task ClickingACommentIcon_WithThePanelClosed_OpensThePanelOnIt() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var window = new MainWindow(services) { Width = 1196, Height = 768 };
        window.Show();
        var vm = (MainViewModel)window.CurrentView!.DataContext!;
        try
        {
            await vm.OpenPathAsync(temp.Write("doc.pdf", TestPdf.Create(1)));
            Ui.Settle(window);
            Assert.False(vm.IsCommentsPanel);

            await vm.AddCommentAsync(vm.Pages[0], PdfRect.FromLTWH(0.15, 0.12, 0, 0), "read me");
            await Ui.WaitUntilAsync(() => vm.CommentList.Count == 1, window); // read with the panel closed too
            Assert.False(vm.IsCommentsPanel);

            // The area the user would click: on screen with nothing over it. Hit testing reads the rendered scene, which
            // takes render ticks to catch up with a new area, so wait for it.
            Point? centre = null;
            await Ui.WaitUntilAsync(() =>
            {
                foreach (var opener in Openers(window).ToList())
                {
                    opener.BringIntoView();
                    Ui.Settle(window);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    var at = opener.TranslatePoint(new Point(opener.Bounds.Width / 2, opener.Bounds.Height / 2), window)!.Value;
                    if (ReferenceEquals(window.InputHitTest(at), opener)) { centre = at; return true; }
                }
                return false;
            }, window);
            Assert.NotNull(centre);
            window.MouseDown(centre.Value, MouseButton.Left);
            window.MouseUp(centre.Value, MouseButton.Left);
            Ui.Settle(window);

            Assert.True(vm.IsCommentsPanel);
            Assert.Equal("read me", vm.SelectedComment?.Comment.Text);
        }
        finally
        {
            // The comment is an unsaved change: closing would ask what to do with it and leave the window open (and
            // in MainWindow's static list for the tests after this one). Undo it first.
            if (vm.UndoCommand.CanExecute(null)) vm.UndoCommand.Execute(null);
            await Ui.WaitUntilAsync(() => !vm.HasUnsavedChanges, window);
            window.Close();
            Ui.Settle(window);
        }
    });

    /// <summary>The click areas of the comment layers that are on screen.</summary>
    private static IEnumerable<Border> Openers(Window window) =>
        window.GetVisualDescendants().OfType<CommentLayer>().Where(l => l.IsEffectivelyVisible && l.Bounds.Width > 0)
            .SelectMany(l => l.Children.OfType<Border>()).Where(b => b.Bounds.Width > 0);
}
