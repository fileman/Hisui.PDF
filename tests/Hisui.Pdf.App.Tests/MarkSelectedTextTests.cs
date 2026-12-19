using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>The selected text's menu marks it in one step (highlight, underline, strike-out, with no dialog) and looks
/// it up in the document.</summary>
public class MarkSelectedTextTests(UiSession ui)
{
    // Two lines of two words each.
    private static readonly TextWord[] Words =
    [
        new() { Text = "one", BoundingBox = new PdfRect(0.10, 0.10, 0.20, 0.12) },
        new() { Text = "two", BoundingBox = new PdfRect(0.22, 0.10, 0.32, 0.12) },
        new() { Text = "three", BoundingBox = new PdfRect(0.10, 0.14, 0.20, 0.16) },
        new() { Text = "four", BoundingBox = new PdfRect(0.22, 0.14, 0.32, 0.16) },
    ];

    private static async Task<MainViewModel> OpenAsync(ServiceProvider services, TempFolder temp)
    {
        var vm = services.GetRequiredService<MainViewModel>();
        await vm.OpenPathAsync(temp.Write("doc.pdf", TestPdf.Create(1)));
        Assert.True(vm.IsDocumentLoaded);
        return vm;
    }

    private static async Task<IReadOnlyList<PlacedAnnotation>> PlacedAsync(MainViewModel vm, int count)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (vm.Pages[0].Placed.Count < count && watch.ElapsedMilliseconds < 10_000) await Task.Delay(20);
        return vm.Pages[0].Placed;
    }

    [Theory]
    [InlineData(AnnotationTool.Underline)]
    [InlineData(AnnotationTool.StrikeOut)]
    public Task UnderlineAndStrikeOut_AreOneAnnotationOverEveryLine(AnnotationTool tool) => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var vm = await OpenAsync(services, temp);
        try
        {
            Assert.True(await vm.MarkSelectedTextAsync(vm.Pages[0], tool, Words, 0, 3));
            var placed = Assert.Single(await PlacedAsync(vm, 1));
            Assert.Equal(tool, placed.Tool);
            Assert.Equal(2, placed.Strokes!.Strokes.Count); // one quad per line
            Assert.True(vm.HasUnsavedChanges);
        }
        finally { vm.Close(); }
    });

    [Fact]
    public Task Highlight_IsOneBoxPerLine() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var vm = await OpenAsync(services, temp);
        try
        {
            Assert.True(await vm.MarkSelectedTextAsync(vm.Pages[0], AnnotationTool.Highlight, Words, 1, 2));
            var placed = await PlacedAsync(vm, 2);
            Assert.Equal(2, placed.Count);
            Assert.All(placed, p => Assert.Equal(AnnotationTool.Highlight, p.Tool));
        }
        finally { vm.Close(); }
    });

    [Fact]
    public Task AnotherToolOrABadRange_MarksNothing() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var vm = await OpenAsync(services, temp);
        try
        {
            Assert.False(await vm.MarkSelectedTextAsync(vm.Pages[0], AnnotationTool.Rectangle, Words, 0, 1));
            Assert.False(await vm.MarkSelectedTextAsync(vm.Pages[0], AnnotationTool.Underline, Words, 2, 9));
            Assert.False(vm.HasUnsavedChanges);
        }
        finally { vm.Close(); }
    });

    [Fact]
    public Task Find_OpensTheWidgetOnTheSelectedText() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var vm = await OpenAsync(services, temp);
        try
        {
            await vm.FindTextAsync("  two\r\nthree ");
            Assert.Equal("two three", vm.SearchQuery);
            Assert.True(vm.IsFindVisible);
        }
        finally { vm.Close(); }
    });
}
