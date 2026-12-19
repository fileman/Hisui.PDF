using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.IO;
using Hisui.Pdf.Core.Model;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// Requests of the app's MCP server (an AI assistant, see <see cref="McpMode"/>) arriving on the single-instance pipe:
/// which documents are open, open a file, go to a page, find, read the text. One JSON object in, one out
/// (<c>{"ok":true,...}</c> or <c>{"ok":false,"error":"..."}</c>, the error written for the assistant to read).
/// Looking and navigating only: no request edits, saves, closes or prints. Runs on the UI thread.
/// </summary>
public partial class MainWindow
{
    /// <summary>How long a request waits for a file that is still loading (a password prompt may be up).</summary>
    private static readonly TimeSpan AssistantLoadWait = TimeSpan.FromSeconds(100);

    public static async Task<string> HandleAssistantRequestAsync(string json, ISettingsService settings, ILogger? log = null)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject request || request["cmd"]?.GetValue<string>() is not { } command)
                return Error("Malformed request.");
            if (command == "ping") return Ok(new JsonObject());
            if (!settings.Settings.AllowAssistantControl)
                return Error("Access by AI assistants is turned off in the Hisui PDF app. The user can turn it on in the app's menu: Preferences, \"Allow AI assistants (MCP)\".");

            return command switch
            {
                "state" => State(),
                "open" => await OpenForAssistantAsync(request),
                "goto" => GoTo(request),
                "find" => await FindAsync(request),
                "text" => await TextAsync(request),
                _ => Error($"Unknown request \"{command}\" (different versions of the app and its MCP server?)."),
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return Error("Malformed request.");
        }
        catch (Exception ex)
        {
            log?.LogError(ex, "An assistant request failed");
            return Error("The app failed to handle the request: " + ex.Message);
        }
    }

    private static string Ok(JsonObject result)
    {
        result["ok"] = true;
        return result.ToJsonString();
    }

    private static string Error(string message) => new JsonObject { ["ok"] = false, ["error"] = message }.ToJsonString();

    private readonly record struct OpenDocument(MainWindow Window, TabItem Tab, MainViewModel Vm);

    private static IEnumerable<OpenDocument> Documents() =>
        from window in Open
        from tab in window.Tabs.Items.OfType<TabItem>()
        let vm = ViewOf(tab)?.DataContext as MainViewModel
        where vm is not null
        select new OpenDocument(window, tab, vm);

    private static JsonObject Describe(OpenDocument d) => new()
    {
        ["title"] = d.Vm.Title,
        ["path"] = d.Vm.CurrentPath, // null: a document made in the app and not saved yet
        ["pageCount"] = d.Vm.Pages.Count,
        ["currentPage"] = d.Vm.CurrentPageIndex + 1,
        ["unsavedChanges"] = d.Vm.HasUnsavedChanges,
        ["active"] = ReferenceEquals(d.Window, Active) && ReferenceEquals(d.Window.Tabs.SelectedItem, d.Tab),
    };

    private static string State()
    {
        var documents = new JsonArray();
        foreach (var d in Documents().Where(d => d.Vm.IsDocumentLoaded)) documents.Add(Describe(d));
        return Ok(new JsonObject { ["documents"] = documents });
    }

    /// <summary>The loaded document a request is about: the tab holding its "path" (selected, its window left where it
    /// is), else the one the user is looking at. Null with <paramref name="error"/> set when there is none.</summary>
    private static OpenDocument? Target(JsonObject request, out string error)
    {
        error = "";
        if (request["path"]?.GetValue<string>() is { Length: > 0 } path)
        {
            foreach (var d in Documents())
                if (d.Vm.IsDocumentLoaded && d.Vm.CurrentPath is not null && d.Vm.IsShowingFile(path))
                {
                    d.Window.Tabs.SelectedItem = d.Tab;
                    return d;
                }
            error = $"That file is not open in the app: {path}. Open it with app_open_document, or leave 'path' out for the document shown.";
            return null;
        }

        if (Active is { } window && window.Tabs.SelectedItem is TabItem tab && ViewOf(tab)?.DataContext is MainViewModel { IsDocumentLoaded: true } vm)
            return new OpenDocument(window, tab, vm);
        error = "No document is open in the app. Open one with app_open_document.";
        return null;
    }

    private static async Task<string> OpenForAssistantAsync(JsonObject request)
    {
        if (request["path"]?.GetValue<string>() is not { Length: > 0 } path || !Path.IsPathFullyQualified(path))
            return Error("'path' must be an absolute path.");
        if (!await FileProbe.Shared.ExistsAsync(path)) return Error($"File not found: {path}");
        if (Active is not { } window) return Error("The app has no window.");

        window.Bring();
        window.OpenInTab(path); // a file already open (or loading) is brought forward instead

        var waited = TimeSpan.Zero;
        OpenDocument? found;
        while ((found = Documents().Cast<OpenDocument?>().FirstOrDefault(d => d!.Value.Vm.IsShowingFile(path))) is { Vm.OpeningPath: not null })
        {
            if (waited >= AssistantLoadWait)
                return Error("The file is still opening: the app may be waiting for the user (a password?). Ask them to look at its window.");
            await Task.Delay(100);
            waited += TimeSpan.FromMilliseconds(100);
        }
        if (found is not { Vm.IsDocumentLoaded: true } document)
            return Error("The app did not open the file: it is busy, the file needs a password the user did not give, or it is not a readable PDF. Its window says why.");

        if (request["page"]?.GetValue<int>() is { } page && !document.Vm.GoToPageNumber(page))
            return Error($"The file is open, but page {page} does not exist: it has {document.Vm.Pages.Count} page(s).");
        return Ok(Describe(document));
    }

    private static string GoTo(JsonObject request)
    {
        if (Target(request, out var error) is not { } document) return Error(error);
        if (request["page"]?.GetValue<int>() is not { } page) return Error("'page' is required.");
        return document.Vm.GoToPageNumber(page)
            ? Ok(Describe(document))
            : Error($"Page {page} does not exist: the document has {document.Vm.Pages.Count} page(s).");
    }

    private static async Task<string> FindAsync(JsonObject request)
    {
        if (Target(request, out var error) is not { } document) return Error(error);
        if (request["query"]?.GetValue<string>() is not { } query || string.IsNullOrWhiteSpace(query)) return Error("'query' is empty.");

        var found = await document.Vm.FindForAssistantAsync(query,
            request["matchCase"]?.GetValue<bool>() ?? false, request["wholeWord"]?.GetValue<bool>() ?? false);
        if (found is null) return Error("The app could not search right now (it is busy with another operation). Try again.");
        return Ok(new JsonObject
        {
            ["matches"] = found.Matches,
            ["pagesWithMatches"] = found.Pages.Count > 0 ? PageRanges.Format(found.Pages) : null,
            ["shownPage"] = found.ShownPage + 1,
        });
    }

    private static async Task<string> TextAsync(JsonObject request)
    {
        if (Target(request, out var error) is not { } document) return Error(error);
        var count = document.Vm.Pages.Count;
        IReadOnlyList<int> indices = [document.Vm.CurrentPageIndex];
        if (request["pages"]?.GetValue<string>() is { Length: > 0 } pages)
        {
            if (PageRanges.Parse(pages, count) is not { } parsed)
                return Error($"Invalid 'pages': \"{pages}\". Use 1-based numbers and ranges such as \"1-3, 5\"; the document has {count} page(s).");
            indices = parsed;
        }

        var maxChars = Math.Clamp(request["maxChars"]?.GetValue<int>() ?? 60_000, 1_000, 2_000_000);
        var read = await document.Vm.ReadTextForAssistantAsync(indices, maxChars);
        if (read is null) return Error("The app could not read the document right now (it is busy with another operation). Try again.");

        var texts = new JsonArray();
        foreach (var (index, text) in read) texts.Add(new JsonObject { ["page"] = index + 1, ["text"] = text });
        var notRead = new JsonArray();
        foreach (var index in indices.Skip(read.Count)) notRead.Add(index + 1);
        return Ok(new JsonObject { ["title"] = document.Vm.Title, ["pageCount"] = count, ["pages"] = texts, ["notRead"] = notRead });
    }
}
