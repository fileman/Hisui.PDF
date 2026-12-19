using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hisui.Pdf.Core.IO;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Hisui.Pdf.Mcp;

/// <summary>The running app, reached over its pipe (see <see cref="AppPipe"/>): one JSON request, one JSON answer.</summary>
public sealed class AppLink(McpHostOptions host)
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>Opening a file can wait on the app's own dialogs (a password, a recovery offer): give the user time.</summary>
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(2);

    public const string NotRunning = "The Hisui PDF app is not running. Use app_open_document to start it with a document.";

    /// <summary>How long a request waits for an app that is on the pipe already but still building its window.</summary>
    private static readonly TimeSpan StartupWait = TimeSpan.FromSeconds(30);

    /// <summary>The app's answer, or null when no app is running.</summary>
    public async Task<JsonObject?> TryRequestAsync(JsonObject request, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        JsonObject? reply;
        while (true)
        {
            string? answer;
            try
            {
                answer = await AppPipe.RequestAsync(host.AppPipeName, request.ToJsonString(), ConnectTimeout, AnswerTimeout, ct);
            }
            catch (TimeoutException)
            {
                throw new McpException("The Hisui PDF app did not answer: it may be busy or showing a dialog that waits for the user. Ask the user to look at its window.");
            }
            if (answer is null) return null;

            try { reply = JsonNode.Parse(answer) as JsonObject; }
            catch (JsonException) { reply = null; }
            if (reply is null) throw new McpException("The Hisui PDF app gave an answer this server does not understand (different versions?).");
            // The pipe opens before the window is built: wait for the window rather than report a start in progress.
            if (reply["starting"]?.GetValue<bool>() != true || started.Elapsed >= StartupWait) break;
            await Task.Delay(300, ct);
        }
        if (reply["ok"]?.GetValue<bool>() != true)
            throw new McpException(reply["error"]?.GetValue<string>() ?? "The Hisui PDF app refused the request.");
        reply.Remove("ok");
        return reply;
    }

    public async Task<JsonObject> RequestAsync(JsonObject request, CancellationToken ct) =>
        await TryRequestAsync(request, ct) ?? throw new McpException(NotRunning);

    /// <summary>Starts the app with <paramref name="file"/> and waits until it answers on the pipe. False when it can't
    /// be started or does not come up in time.</summary>
    public async Task<bool> StartAsync(string file, CancellationToken ct)
    {
        if (host.AppExecutable is not { } exe || !File.Exists(exe)) return false;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(exe) { ArgumentList = { file }, UseShellExecute = false });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }

        // On the pipe = started; a request then waits for its window (see TryRequestAsync).
        var ping = new JsonObject { ["cmd"] = "ping" };
        for (var attempt = 0; attempt < 30; attempt++)
        {
            await Task.Delay(500, ct);
            try
            {
                if (await AppPipe.RequestAsync(host.AppPipeName, ping.ToJsonString(), ConnectTimeout, TimeSpan.FromSeconds(5), ct) is not null) return true;
            }
            catch (TimeoutException) { return true; } // connected, slow to answer: it is up
        }
        return false;
    }
}

/// <summary>Tools that act on the app's window: what the user sees. Nothing is saved or changed in a document.</summary>
[McpServerToolType]
public sealed class AppTools(AppLink app)
{
    private const string TabHelp = "Absolute path of an open document to act on. Omit for the document the user is looking at.";

    [McpServerTool(Name = "app_get_state", Title = "Hisui PDF app: open documents", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The documents open in the Hisui PDF app right now: file path, title, page count, the page shown, whether there are unsaved changes, and which one the user is looking at. Use it to learn what \"this document\" or \"this page\" means.")]
    public Task<string> GetState(CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
        (await app.RequestAsync(new JsonObject { ["cmd"] = "state" }, ct)).ToJsonString(PdfFiles.Json));

    [McpServerTool(Name = "app_open_document", Title = "Hisui PDF app: show a document", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Shows a PDF file to the user in the Hisui PDF app (starting the app if it is not running; a file that is already open is brought to the front), optionally at a page. Use it after making a file, or to point the user at something.")]
    public Task<string> OpenDocument(
        [Description("Absolute path of the PDF file to show.")] string path,
        [Description("Page to show, 1-based. Omit to leave the page as it is.")] int? page = null,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        var full = PdfFiles.RequireAbsolute(path, "path");
        if (!File.Exists(full)) throw new McpException($"File not found: {full}");
        var request = new JsonObject { ["cmd"] = "open", ["path"] = full };
        if (page is { } number) request["page"] = number;

        var reply = await app.TryRequestAsync(request, ct);
        if (reply is null)
        {
            if (!await app.StartAsync(full, ct)) throw new McpException("The Hisui PDF app is not running and could not be started. If a window of an older version is open, ask the user to close it and try again.");
            reply = await app.RequestAsync(request, ct);
        }
        return reply.ToJsonString(PdfFiles.Json);
    });

    [McpServerTool(Name = "app_go_to_page", Title = "Hisui PDF app: go to a page", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Shows a page of an open document in the Hisui PDF app.")]
    public Task<string> GoToPage(
        [Description("Page to show, 1-based.")] int page,
        [Description(TabHelp)] string? path = null,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
        (await app.RequestAsync(WithTab(new JsonObject { ["cmd"] = "goto", ["page"] = page }, path), ct)).ToJsonString(PdfFiles.Json));

    [McpServerTool(Name = "app_find", Title = "Hisui PDF app: find and highlight", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Searches an open document in the Hisui PDF app as its find bar does: the matches are highlighted on the page and the first one is shown to the user. Returns how many matches there are and on which pages.")]
    public Task<string> Find(
        [Description("The text to find (literal).")] string query,
        bool match_case = false,
        bool whole_word = false,
        [Description(TabHelp)] string? path = null,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(query)) throw new McpException("'query' is empty.");
        var request = new JsonObject { ["cmd"] = "find", ["query"] = query, ["matchCase"] = match_case, ["wholeWord"] = whole_word };
        return (await app.RequestAsync(WithTab(request, path), ct)).ToJsonString(PdfFiles.Json);
    });

    [McpServerTool(Name = "app_read_document_text", Title = "Hisui PDF app: read the open document", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The text of a document as it is open in the Hisui PDF app, with the user's unsaved changes, page by page. For a saved file, pdf_read_text does the same without the app.")]
    public Task<string> ReadDocumentText(
        [Description("Pages to read, 1-based, e.g. \"1-3, 5\". Omit for the page shown.")] string? pages = null,
        [Description(TabHelp)] string? path = null,
        [Description("Stop after about this many characters (default 60000).")] int max_chars = 60_000,
        CancellationToken ct = default) => PdfFiles.RunAsync(async () =>
    {
        max_chars = Math.Clamp(max_chars, 1_000, 2_000_000);
        var request = new JsonObject { ["cmd"] = "text", ["maxChars"] = max_chars };
        if (!string.IsNullOrWhiteSpace(pages)) request["pages"] = pages;
        var reply = await app.RequestAsync(WithTab(request, path), ct);

        var pageCount = reply["pageCount"]!.GetValue<int>();
        var texts = new Dictionary<int, string>();
        var order = new List<int>();
        foreach (var item in reply["pages"]!.AsArray())
        {
            var index = item!["page"]!.GetValue<int>() - 1;
            texts[index] = item["text"]!.GetValue<string>();
            order.Add(index);
        }
        foreach (var notRead in reply["notRead"]?.AsArray() ?? []) order.Add(notRead!.GetValue<int>() - 1);
        return await PdfReadTools.PageTextAsync(index => Task.FromResult(texts.GetValueOrDefault(index, "")), order, pageCount, max_chars);
    });

    private static JsonObject WithTab(JsonObject request, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path)) request["path"] = PdfFiles.RequireAbsolute(path, "path");
        return request;
    }
}
