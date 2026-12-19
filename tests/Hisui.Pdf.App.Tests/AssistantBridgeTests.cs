using System.Text.Json;
using Avalonia.Controls;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>The requests of the app's MCP server (an AI assistant) as the real window answers them
/// (MainWindow.HandleAssistantRequestAsync), on the headless platform. The pipe that carries them is not involved.</summary>
public class AssistantBridgeTests(UiSession ui)
{
    private static async Task<(MainWindow Window, MainViewModel Vm, string Path)> WindowWithDocumentAsync(IServiceProvider services, TempFolder temp, int pages)
    {
        var window = new MainWindow(services) { Width = 1200, Height = 800 };
        window.Show();
        var vm = (MainViewModel)window.CurrentView!.DataContext!;
        var path = temp.Write("assistant.pdf", TestPdf.Create(pages));
        try
        {
            await vm.OpenPathAsync(path);
            await Ui.WaitUntilAsync(() => vm.Pages.Count == pages, window);
        }
        catch
        {
            await CloseAsync(window);
            throw;
        }
        return (window, vm, path);
    }

    private static Task CloseAsync(MainWindow window) => Ui.CloseDiscardingAsync(window);

    private static async Task<JsonElement> AskAsync(IServiceProvider services, object request) =>
        JsonDocument.Parse(await MainWindow.HandleAssistantRequestAsync(JsonSerializer.Serialize(request), services.GetRequiredService<ISettingsService>())).RootElement;

    [Fact]
    public Task State_ListsTheOpenDocument_AndGoToMovesThePage() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, vm, path) = await WindowWithDocumentAsync(services, temp, 4);
        try
        {
            var state = await AskAsync(services, new { cmd = "state" });
            Assert.True(state.GetProperty("ok").GetBoolean());
            var document = Assert.Single(state.GetProperty("documents").EnumerateArray(), d => d.GetProperty("path").GetString() == path);
            Assert.True(document.GetProperty("active").GetBoolean());
            Assert.Equal(4, document.GetProperty("pageCount").GetInt32());
            Assert.Equal(1, document.GetProperty("currentPage").GetInt32());
            Assert.False(document.GetProperty("unsavedChanges").GetBoolean());

            var moved = await AskAsync(services, new { cmd = "goto", page = 3 });
            Assert.True(moved.GetProperty("ok").GetBoolean());
            Assert.Equal(3, moved.GetProperty("currentPage").GetInt32());
            Assert.Equal(2, vm.CurrentPageIndex);

            var beyond = await AskAsync(services, new { cmd = "goto", page = 9 });
            Assert.False(beyond.GetProperty("ok").GetBoolean());
            Assert.Contains("4 page(s)", beyond.GetProperty("error").GetString());
            Assert.Equal(2, vm.CurrentPageIndex);
            Assert.False(vm.HasUnsavedChanges); // looking is not editing
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task Open_ShowsAnotherFileInANewTab_AtThePageAsked() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, vm, first) = await WindowWithDocumentAsync(services, temp, 2);
        try
        {
            var second = temp.Write("second.pdf", TestPdf.Create(5));

            var opened = await AskAsync(services, new { cmd = "open", path = second, page = 4 });

            Assert.True(opened.GetProperty("ok").GetBoolean(), opened.ToString());
            Assert.Equal(second, opened.GetProperty("path").GetString());
            Assert.Equal(4, opened.GetProperty("currentPage").GetInt32());
            Assert.True(opened.GetProperty("active").GetBoolean());
            Assert.Equal(2, window.FindControl<TabControl>("Tabs")!.ItemCount);
            Assert.Equal(first, vm.CurrentPath); // the first document is still there, untouched

            // Asking again brings the same tab forward instead of loading a copy.
            Assert.True((await AskAsync(services, new { cmd = "open", path = second })).GetProperty("ok").GetBoolean());
            Assert.Equal(2, window.FindControl<TabControl>("Tabs")!.ItemCount);

            // A request naming a file selects its tab.
            Assert.Equal(2, (await AskAsync(services, new { cmd = "goto", page = 2, path = first })).GetProperty("pageCount").GetInt32());
            Assert.Same(vm, window.CurrentView!.DataContext);

            var missing = await AskAsync(services, new { cmd = "open", path = Path.Combine(temp.Path, "missing.pdf") });
            Assert.False(missing.GetProperty("ok").GetBoolean());
            var notOpen = await AskAsync(services, new { cmd = "goto", page = 1, path = Path.Combine(temp.Path, "missing.pdf") });
            Assert.Contains("not open", notOpen.GetProperty("error").GetString());
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task Text_And_Find_ReadTheDocumentShown() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, vm, _) = await WindowWithDocumentAsync(services, temp, 3);
        try
        {
            var text = await AskAsync(services, new { cmd = "text", pages = "2-3" });
            Assert.True(text.GetProperty("ok").GetBoolean(), text.ToString());
            Assert.Equal(3, text.GetProperty("pageCount").GetInt32());
            Assert.Equal([2, 3], text.GetProperty("pages").EnumerateArray().Select(p => p.GetProperty("page").GetInt32()));

            var shown = await AskAsync(services, new { cmd = "text" }); // no pages: the one shown
            Assert.Equal([1], shown.GetProperty("pages").EnumerateArray().Select(p => p.GetProperty("page").GetInt32()));

            var bad = await AskAsync(services, new { cmd = "text", pages = "7" });
            Assert.False(bad.GetProperty("ok").GetBoolean());

            var found = await AskAsync(services, new { cmd = "find", query = "nothing here" });
            Assert.True(found.GetProperty("ok").GetBoolean(), found.ToString());
            Assert.Equal(0, found.GetProperty("matches").GetInt32());
            Assert.True(vm.IsFindVisible); // the user sees what was searched
            Assert.Equal("nothing here", vm.SearchQuery);
            Assert.False(vm.HasUnsavedChanges);
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task WhenTurnedOff_EveryRequestIsRefused_ButAPing() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        using var temp = new TempFolder();
        var (window, vm, path) = await WindowWithDocumentAsync(services, temp, 3);
        try
        {
            services.GetRequiredService<ISettingsService>().Settings.AllowAssistantControl = false;

            foreach (var request in new object[] { new { cmd = "state" }, new { cmd = "goto", page = 2 }, new { cmd = "text" }, new { cmd = "open", path } })
            {
                var answer = await AskAsync(services, request);
                Assert.False(answer.GetProperty("ok").GetBoolean());
                Assert.Contains("turned off", answer.GetProperty("error").GetString());
            }
            Assert.Equal(0, vm.CurrentPageIndex);
            Assert.True((await AskAsync(services, new { cmd = "ping" })).GetProperty("ok").GetBoolean());
        }
        finally { await CloseAsync(window); }
    });

    [Fact]
    public Task MalformedAndUnknownRequests_AreAnsweredNotThrown() => ui.RunAsync(async () =>
    {
        using var services = TestHost.Build();
        var settings = services.GetRequiredService<ISettingsService>();
        foreach (var json in new[] { "not json", "[1,2]", "{}", """{"cmd":5}""", """{"cmd":"print"}""", """{"cmd":"goto","page":"two"}""", """{"cmd":"open","path":"relative.pdf"}""" })
        {
            var answer = JsonDocument.Parse(await MainWindow.HandleAssistantRequestAsync(json, settings)).RootElement;
            Assert.False(answer.GetProperty("ok").GetBoolean(), json);
            Assert.False(string.IsNullOrWhiteSpace(answer.GetProperty("error").GetString()));
        }
    });
}
