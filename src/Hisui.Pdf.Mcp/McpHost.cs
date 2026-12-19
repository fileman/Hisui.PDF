using Hisui.Pdf.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Protocol;

namespace Hisui.Pdf.Mcp;

/// <summary>What the host (the app started with <c>--mcp</c>) tells the server about its surroundings.</summary>
public sealed record McpHostOptions
{
    /// <summary>The running app's pipe (see <see cref="Hisui.Pdf.Core.IO.AppPipe"/>), for the tools that drive it.</summary>
    public required string AppPipeName { get; init; }

    /// <summary>The app's executable, started to show a document when no app is running. Null: never started.</summary>
    public string? AppExecutable { get; init; }

    /// <summary>OCR language data shipped with the app, and the languages the user added.</summary>
    public required string BundledTessDataDir { get; init; }
    public required string UserTessDataDir { get; init; }

    /// <summary>OCR languages used when a tool call names none (Tesseract syntax, e.g. "ita+eng").</summary>
    public string DefaultOcrLanguages { get; init; } = "eng";

    public string Version { get; init; } = "1.0.0";
}

/// <summary>
/// The Model Context Protocol server: the PDF engine as tools for an AI assistant, over standard input/output.
/// Standard output carries the protocol only; nothing else may write to it.
/// </summary>
public static class McpHost
{
    public const string Instructions =
        "Hisui PDF: read, search, convert and edit PDF files on this computer, and show documents in the Hisui PDF app. " +
        "Paths are absolute. Page numbers are 1-based; page lists look like \"1-3, 5\". " +
        "Tools that change a document never touch the original: they write a new file at 'output', which must not exist yet. " +
        "Password-protected files, digital signing, encryption and redaction are left to the app's own window. " +
        "The app_* tools act on the app's window the user is looking at.";

    /// <summary>Runs the server until the client closes standard input.</summary>
    public static async Task RunAsync(McpHostOptions options, CancellationToken ct = default)
    {
        // Empty builder: no console logger (it would write into the protocol stream) and no configuration sources.
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddHisuiPdfMcp(options);
        builder.Services
            .AddMcpServer(server =>
            {
                server.ServerInfo = new Implementation { Name = "hisui-pdf", Title = "Hisui PDF", Version = options.Version };
                server.ServerInstructions = Instructions;
            })
            .WithStdioServerTransport()
            .WithTools<PdfReadTools>()
            .WithTools<PdfWriteTools>()
            .WithTools<AppTools>();
        await builder.Build().RunAsync(ct);
    }

    /// <summary>The services the tool classes need (the PDF engine included).</summary>
    public static IServiceCollection AddHisuiPdfMcp(this IServiceCollection services, McpHostOptions options)
    {
        services.AddPdfCore();
        services.AddSingleton(options);
        services.AddSingleton<PdfFiles>();
        services.AddSingleton<AppLink>();
        return services;
    }
}
