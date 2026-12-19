using System.IO;
using System.Text.Json;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.Mcp;

namespace Hisui.Pdf.App;

/// <summary>
/// The app started with <c>--mcp</c>: no window, the PDF engine as tools for an AI assistant over standard
/// input/output (Model Context Protocol). One executable serves both, so the assistant's tools and the app always
/// match, and nothing else has to be installed. The server finds a running window through
/// <see cref="SingleInstance.PipeName"/>.
/// </summary>
internal static class McpMode
{
    public static void Run()
    {
        // The executable to start a window with: not the "dotnet" host of a framework-dependent development run.
        var exe = Environment.ProcessPath;
        if (exe is not null && Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) exe = null;

        McpHost.RunAsync(new McpHostOptions
        {
            AppPipeName = SingleInstance.PipeName,
            AppExecutable = exe,
            BundledTessDataDir = Path.Combine(AppContext.BaseDirectory, "tessdata"),
            UserTessDataDir = AppDataPaths.TessDataDir,
            DefaultOcrLanguages = SavedOcrLanguages() ?? "eng",
            Version = typeof(McpMode).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
        }).GetAwaiter().GetResult();
    }

    /// <summary>The entry an MCP client (Claude Desktop, Claude Code, ...) needs to start this app as its server:
    /// the "mcpServers" block of its settings file, with this executable's path.</summary>
    public static string ClientConfiguration()
    {
        var server = new System.Text.Json.Nodes.JsonObject
        {
            ["command"] = Environment.ProcessPath ?? "Hisui.Pdf.App",
            ["args"] = new System.Text.Json.Nodes.JsonArray("--mcp"),
        };
        var root = new System.Text.Json.Nodes.JsonObject
        {
            ["mcpServers"] = new System.Text.Json.Nodes.JsonObject { ["hisui-pdf"] = server },
        };
        return root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // a path with accents stays readable
        });
    }

    /// <summary>The OCR languages chosen in the app, read straight from its settings file (never written here).</summary>
    private static string? SavedOcrLanguages()
    {
        try
        {
            if (!File.Exists(AppDataPaths.SettingsFile)) return null;
            using var settings = JsonDocument.Parse(File.ReadAllText(AppDataPaths.SettingsFile));
            return settings.RootElement.TryGetProperty(nameof(AppSettings.OcrLanguages), out var value)
                   && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
