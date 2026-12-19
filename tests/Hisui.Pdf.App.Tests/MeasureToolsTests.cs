using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Hisui.Pdf.Core.Model;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>The measuring tools of the Annotate panel: the value shows while the shape is drawn, the finished
/// measurement stays on the page as a placed annotation read at the scale in use, and the scale is typed or
/// calibrated on a line of known length.</summary>
public class MeasureToolsTests(UiSession ui)
{
    private static readonly MeasureScale OneToHundred = new(1, MeasureUnit.Centimeter, 1, MeasureUnit.Meter);

    private static double Number(string value) => double.Parse(value.Split(' ')[0], CultureInfo.CurrentCulture);

    private static Task<AnnotationInputModel?> NoDialog(AnnotationTool tool) =>
        throw new InvalidOperationException("A measurement asks for no options");

    private Task WithDocumentAsync(Func<MainWindow, MainViewModel, Size, Task> test) => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var window = new MainWindow(services) { Width = 1196, Height = 768 };
        window.Show();
        try
        {
            var vm = (MainViewModel)window.CurrentView!.DataContext!;
            vm.PromptMeasureScaleAsync = (_, _) => Task.FromResult<MeasureScale?>(OneToHundred);
            await vm.OpenPathAsync(temp.Write("doc.pdf", TestPdf.Create(1)));
            Ui.Settle(window);
            await vm.SetMeasureScaleCommand.ExecuteAsync(null);
            Assert.Equal(OneToHundred, vm.MeasureScale);

            vm.ActiveTool = AnnotationTool.MeasureDistance; // brings the tool canvas up over the page
            Canvas? canvas = null;
            await Ui.WaitUntilAsync(() =>
            {
                canvas = window.GetVisualDescendants().OfType<Canvas>().FirstOrDefault(c => c.Name == "AnnotationCanvas");
                return canvas is { IsEffectivelyVisible: true, Bounds.Width: > 50, Bounds.Height: > 50 };
            }, window);
            await test(window, vm, canvas!.Bounds.Size);
        }
        finally
        {
            // The measurements left the document changed: save it (to the test's own folder), or the window stays
            // open on its "save changes?" prompt and the tests after this one find it.
            if (window.CurrentView?.DataContext is MainViewModel { HasUnsavedChanges: true } changed)
            {
                changed.ActiveTool = AnnotationTool.None;
                await changed.SaveCommand.ExecuteAsync(null);
                await Ui.WaitUntilAsync(() => !changed.IsBusy && !changed.HasUnsavedChanges, window);
            }
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.Close();
            await Ui.WaitUntilAsync(() => closed, window);
        }
    });

    [Fact]
    public Task Distance_ShowsItsValueWhileDrawn_AndStaysOnThePage() => WithDocumentAsync(async (window, vm, canvas) =>
    {
        // Half the width of an A4 page (21 cm) at 1 cm = 1 m: 10.5 m.
        var (from, to) = (new Point(canvas.Width * 0.25, canvas.Height * 0.4), new Point(canvas.Width * 0.75, canvas.Height * 0.4));
        Assert.False(vm.SketchPressed(from, canvas, 1));
        vm.SketchMoved(new Point(canvas.Width * 0.5, canvas.Height * 0.4));
        Assert.Equal(5.25, Number(vm.Sketch!.Text), 1);        // halfway: the live value follows the pointer
        Assert.Equal(vm.Sketch.Text, vm.StatusMessage);
        vm.SketchMoved(to);
        Assert.Equal(10.5, Number(vm.Sketch!.Text), 1);
        Assert.EndsWith(" m", vm.Sketch.Text);

        Assert.True(vm.SketchReleased(to));
        await vm.FinishSketchAsync(to, NoDialog);
        var pending = vm.Pending!;
        Assert.Equal(AnnotationTool.MeasureDistance, pending.Tool);
        Assert.Equal(OneToHundred, pending.Measure);
        Assert.Equal(10.5, Number(pending.Text), 1);
        Ui.Settle(window); // the pending box draws the shape with its label

        await vm.CommitPendingAsync(pending);
        await Ui.WaitUntilAsync(() => vm.Pages[0].Placed.Count == 1 && !vm.IsBusy, window);
        var placed = vm.Pages[0].Placed[0];
        Assert.Equal(AnnotationTool.MeasureDistance, placed.Tool);
        Assert.Equal(OneToHundred, placed.Measure);
        Assert.Equal(10.5, Number(placed.Text), 1);
        Assert.EndsWith(" m", placed.Text);
        Assert.Equal(AnnotationTool.MeasureDistance, vm.ActiveTool); // armed for the next measurement

        // In the panel's list it shows as a measurement with its value.
        await Ui.WaitUntilAsync(() => vm.PlacedList.Count == 1, window);
        Assert.Equal(placed.Text, vm.PlacedList[0].Summary);
        Assert.True(vm.PlacedList[0].IsMarkup);
    });

    [Fact]
    public Task Perimeter_AndArea_TakeAPointPerClick() => WithDocumentAsync(async (window, vm, canvas) =>
    {
        // A 0.4 × 0.2 box of the page: 8.4 cm × 5.94 cm on A4, so 8.4 m × 5.94 m.
        Point At(double x, double y) => new(canvas.Width * x, canvas.Height * y);
        Point[] corners = [At(0.2, 0.2), At(0.6, 0.2), At(0.6, 0.4), At(0.2, 0.4)];

        vm.ActiveTool = AnnotationTool.MeasurePerimeter;
        foreach (var c in corners) Assert.False(vm.SketchPressed(c, canvas, 1));
        Assert.True(vm.HasOpenSketch);
        Assert.Equal(8.4 + 5.94 + 8.4, Number(vm.Sketch!.Text), 1); // three sides: the path is open
        await vm.FinishSketchAsync(default, NoDialog);              // Enter
        Assert.Equal(AnnotationTool.MeasurePerimeter, vm.Pending!.Tool);
        Assert.Equal(22.74, Number(vm.Pending.Text), 1);
        await vm.CommitPendingAsync(vm.Pending);
        await Ui.WaitUntilAsync(() => vm.Pages[0].Placed.Count == 1 && !vm.IsBusy, window);

        vm.ActiveTool = AnnotationTool.MeasureArea;
        foreach (var c in corners) vm.SketchPressed(c, canvas, 1);
        vm.SketchMoved(corners[^1]);
        Assert.EndsWith(" m²", vm.Sketch!.Text);
        await vm.FinishSketchAsync(default, NoDialog);
        Assert.Equal(AnnotationTool.MeasureArea, vm.Pending!.Tool);
        Assert.Equal(8.4 * 5.94, Number(vm.Pending.Text), 0);
        await vm.CommitPendingAsync(vm.Pending);
        await Ui.WaitUntilAsync(() => vm.Pages[0].Placed.Count == 2 && !vm.IsBusy, window);
        Assert.Equal([AnnotationTool.MeasurePerimeter, AnnotationTool.MeasureArea], vm.Pages[0].Placed.Select(p => p.Tool));
        Assert.EndsWith(" m²", vm.Pages[0].Placed[1].Text);

        // Too few points measure nothing.
        vm.SketchPressed(corners[0], canvas, 1);
        vm.SketchPressed(corners[1], canvas, 1);
        await vm.FinishSketchAsync(default, NoDialog);
        Assert.Null(vm.Pending);
    });

    [Fact]
    public Task Calibration_SetsTheScaleFromALineOfKnownLength() => WithDocumentAsync(async (window, vm, canvas) =>
    {
        double? drawn = null;
        vm.PromptMeasureScaleAsync = (_, points) =>
        {
            drawn = points;
            return Task.FromResult<MeasureScale?>(points is { } p ? MeasureScale.Calibrated(p, 10, MeasureUnit.Meter) : null);
        };
        vm.ActiveTool = AnnotationTool.None;
        vm.CalibrateMeasureCommand.Execute(null);
        Assert.True(vm.IsCalibratingMeasure);
        Assert.Equal(AnnotationTool.MeasureDistance, vm.ActiveTool);

        var (from, to) = (new Point(canvas.Width * 0.25, canvas.Height * 0.5), new Point(canvas.Width * 0.75, canvas.Height * 0.5));
        vm.SketchPressed(from, canvas, 1);
        vm.SketchMoved(to);
        Assert.Contains("cm", vm.Sketch!.Text); // its length on the page while it is drawn
        Assert.True(vm.SketchReleased(to));
        await vm.FinishSketchAsync(to, NoDialog);

        Assert.Null(vm.Pending); // the calibration line is not a measurement
        Assert.False(vm.IsCalibratingMeasure);
        // Half an A4 width, in points (the page on screen is a whole number of pixels: within a point).
        Assert.InRange(drawn!.Value, 10.5 * MeasureUnit.Centimeter.Points() - 1, 10.5 * MeasureUnit.Centimeter.Points() + 1);
        Assert.Equal(MeasureUnit.Meter, vm.MeasureScale.RealUnit);
        Assert.Contains("= 10 m", vm.MeasureScaleText);

        // The same line now measures the known length.
        vm.SketchPressed(from, canvas, 1);
        vm.SketchMoved(to);
        Assert.True(vm.SketchReleased(to));
        await vm.FinishSketchAsync(to, NoDialog);
        Assert.Equal(10, Number(vm.Pending!.Text), 6);

        // A cancelled calibration keeps the scale.
        var kept = vm.MeasureScale;
        vm.PromptMeasureScaleAsync = (_, _) => Task.FromResult<MeasureScale?>(null);
        vm.CalibrateMeasureCommand.Execute(null);
        Assert.Null(vm.Pending);
        vm.SketchPressed(from, canvas, 1);
        vm.SketchMoved(to);
        vm.SketchReleased(to);
        await vm.FinishSketchAsync(to, NoDialog);
        Assert.Equal(kept, vm.MeasureScale);
    });

    [Fact]
    public Task ThePanel_HasTheThreeTools_AndTheScale() => WithDocumentAsync((window, vm, _) =>
    {
        vm.ActiveTool = AnnotationTool.None;
        vm.ToggleToolPanelCommand.Execute(RibbonTab.Annota);
        Ui.Settle(window);
        var radios = window.GetVisualDescendants().OfType<RadioButton>().Where(r => r.GroupName == "AnnotTools" && r.IsEffectivelyVisible).ToList();
        foreach (var tool in new[] { AnnotationTool.MeasureDistance, AnnotationTool.MeasurePerimeter, AnnotationTool.MeasureArea })
        {
            vm.ActiveTool = tool;
            Ui.Settle(window);
            Assert.Single(radios, r => r.IsChecked == true);
            Assert.DoesNotContain("Measure.", vm.CanvasTooltip); // a real text, not a missing key
            // The command bar offers the tool's look: colour, opacity and line width, no fill.
            Assert.True(vm.HasToolOptions);
            Assert.True(vm.ShowToolOpacity);
            Assert.True(vm.ShowToolLineWidth);
            Assert.False(vm.ShowToolFill);
            Assert.DoesNotContain("Tool.", vm.ToolOptionsName);
            Assert.Equal(1, vm.ToolLineWidth); // a thin dimension line by default
        }
        // Under their own caption.
        var captions = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("panel-caption") && t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        Assert.Contains(captions, c => c is "MISURA" or "MEASURE");
        var buttons = window.GetVisualDescendants().OfType<Button>().ToList();
        Assert.Contains(buttons, b => ReferenceEquals(b.Command, vm.SetMeasureScaleCommand));
        Assert.Contains(buttons, b => ReferenceEquals(b.Command, vm.CalibrateMeasureCommand));
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == vm.MeasureScaleText);
        return Task.CompletedTask;
    });

    [Fact]
    public Task AMeasurement_TakesTheLookSetInTheCommandBar() => WithDocumentAsync(async (window, vm, canvas) =>
    {
        var before = vm.ToolStyleFor(AnnotationTool.MeasureDistance)!;
        try
        {
            vm.SetToolColorCommand.Execute("#0000FF");
            vm.ToolLineWidth = 2;
            var (from, to) = (new Point(canvas.Width * 0.3, canvas.Height * 0.3), new Point(canvas.Width * 0.6, canvas.Height * 0.3));
            vm.SketchPressed(from, canvas, 1);
            vm.SketchMoved(to);
            Assert.True(vm.SketchReleased(to));
            await vm.FinishSketchAsync(to, NoDialog);

            Assert.Equal("#0000FF", vm.Pending!.ColorHex);
            Assert.Equal(2, vm.Pending.LineWidth);
            Assert.Null(vm.Pending.FillHex);
            await vm.CommitPendingAsync(vm.Pending);
            await Ui.WaitUntilAsync(() => vm.Pages[0].Placed.Count == 1 && !vm.IsBusy, window);
            Assert.Equal("#0000FF", vm.Pages[0].Placed[0].ColorHex);
            Assert.Equal(2, vm.Pages[0].Placed[0].LineWidth, 3);
        }
        finally
        {
            // The look is kept for the running session: put it back for the other tests.
            vm.SetToolColorCommand.Execute(before.ColorHex);
            vm.ToolLineWidth = before.LineWidth;
        }
    });

    [Theory]
    [InlineData("2", 2)]
    [InlineData("2,5", 2.5)]
    [InlineData(" 0.25 ", 0.25)]
    public void ALength_IsTypedWithACommaOrAPoint(string text, double expected)
    {
        Assert.True(MeasureDialogs.TryParseLength(text, out var value));
        Assert.Equal(expected, value, 9);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("due")]
    [InlineData("1e400")]
    public void ALength_MustBeAPositiveNumber(string? text) => Assert.False(MeasureDialogs.TryParseLength(text, out _));

    [Fact]
    public Task EveryString_IsInItalianAndEnglish() => ui.RunAsync(() =>
    {
        string[] keys =
        [
            "Tool.MeasureDistance", "Tool.MeasureDistance.Tooltip", "Tool.MeasurePerimeter", "Tool.MeasurePerimeter.Tooltip",
            "Tool.MeasureArea", "Tool.MeasureArea.Tooltip", "Measure.Scale", "Measure.Scale.Tooltip", "Measure.Calibrate",
            "Measure.Calibrate.Tooltip", "Measure.Scale.Title", "Measure.Scale.Hint", "Measure.Scale.OnPage", "Measure.Scale.Real",
            "Measure.Scale.Invalid", "Measure.Calibrate.Title", "Measure.Calibrate.Hint", "Measure.Calibrate.Real",
            "Measure.CalibrateTooltip", "Measure.CalibrateLive", "Measure.DistanceTooltip", "Measure.PolygonTooltip",
            "Measure.ScaleSet", "Measure.Placed", "Panel.Section.Measure",
            .. Enum.GetNames<MeasureUnit>().Select(u => "Measure.Unit." + u),
        ];
        var texts = new Dictionary<string, Dictionary<string, string>>();
        foreach (var language in new[] { "it", "en" })
        {
            using var stream = AssetLoader.Open(new Uri($"avares://Hisui.Pdf.App/Assets/i18n/{language}.json"));
            texts[language] = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
            foreach (var key in keys) Assert.False(string.IsNullOrWhiteSpace(texts[language].GetValueOrDefault(key)), $"{language}: {key}");
        }
        // Translated, not copied: only the language-neutral ones may match.
        Assert.All(keys.Where(k => k.StartsWith("Tool.", StringComparison.Ordinal)), k => Assert.NotEqual(texts["it"][k], texts["en"][k]));
        return Task.CompletedTask;
    });
}
