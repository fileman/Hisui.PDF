using System.Text.Encodings.Web;
using System.Text.Json;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using ModelContextProtocol;

namespace Hisui.Pdf.Mcp;

/// <summary>
/// The files a tool call names: reading an input PDF (refusing what the server leaves to the app), and writing a result
/// to a new file only. A message thrown as <see cref="McpException"/> is what the assistant reads.
/// </summary>
public sealed class PdfFiles(IPdfSecurityService security, IPdfRenderer renderer)
{
    /// <summary>Largest input read into memory (the engine works on whole buffers).</summary>
    public const long MaxInputBytes = 512L * 1024 * 1024;

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // accented text as it is, not \u escapes
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    internal static string ToJson(object value) => JsonSerializer.Serialize(value, Json);

    /// <summary>
    /// The bytes of the PDF at <paramref name="path"/>. A file that needs a password to open is refused. A file
    /// protected with permissions only is refused <paramref name="forEdit"/> (the copy written would lose the protection);
    /// for reading, the copy every service can read is returned.
    /// </summary>
    public async Task<byte[]> ReadAsync(string path, bool forEdit, CancellationToken ct)
    {
        var full = RequireAbsolute(path, "path");
        var info = new FileInfo(full);
        if (!info.Exists) throw new McpException($"File not found: {full}");
        if (info.Length > MaxInputBytes) throw new McpException($"The file is too large for this server ({info.Length / (1024 * 1024)} MB).");

        var bytes = await File.ReadAllBytesAsync(full, ct);
        if (bytes.Length < 5 || bytes.AsSpan(0, Math.Min(bytes.Length, 1024)).IndexOf("%PDF-"u8) < 0)
            throw new McpException($"Not a PDF file: {full}");
        if (await security.IsEncryptedAsync(bytes, ct))
            throw new McpException("The file needs a password to open. Open it in the Hisui PDF app instead (app_open_document); this server never handles passwords.");

        var state = await security.ReadSecurityInfoAsync(bytes, ct: ct);
        if (!state.IsEncrypted) return bytes;
        if (forEdit)
            throw new McpException("The file is protected (permission restrictions). This server does not change protected files: use the Hisui PDF app.");
        return await security.DecryptPermissionsOnlyAsync(bytes, ct) ?? bytes;
    }

    /// <summary>Lets the renderer drop the document it cached for <paramref name="pdf"/> (a server reads many files).</summary>
    public void Release(byte[]? pdf)
    {
        if (pdf is not null) renderer.Release(pdf);
    }

    public static string RequireAbsolute(string? path, string parameter)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new McpException($"'{parameter}' is required.");
        if (!Path.IsPathFullyQualified(path)) throw new McpException($"'{parameter}' must be an absolute path: {path}");
        return Path.GetFullPath(path);
    }

    /// <summary>The full path of a file to create: absolute, with one of <paramref name="extensions"/> (the first is
    /// added when the name has none), in an existing folder, and not there yet.</summary>
    public static string NewOutput(string? path, string parameter, params string[] extensions)
    {
        var full = RequireAbsolute(path, parameter);
        var extension = Path.GetExtension(full);
        if (extension.Length == 0) full += extensions[0];
        else if (!extensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new McpException($"'{parameter}' must end in {string.Join(" or ", extensions)}.");
        if (Path.GetDirectoryName(full) is not { } folder || !Directory.Exists(folder))
            throw new McpException($"The folder of '{parameter}' does not exist: {Path.GetDirectoryName(full)}");
        if (File.Exists(full) || Directory.Exists(full))
            throw new McpException($"'{parameter}' already exists: {full}. This server never overwrites a file; give a new name.");
        return full;
    }

    /// <summary>Writes a new file; fails rather than replace one that appeared meanwhile.</summary>
    public static async Task WriteNewAsync(string fullPath, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await stream.WriteAsync(bytes, ct);
        }
        catch (IOException) when (File.Exists(fullPath) && new FileInfo(fullPath).Length == 0)
        {
            try { File.Delete(fullPath); } catch (IOException) { } // our own empty leftover of a failed write
            throw;
        }
    }

    /// <summary>Zero-based indices from a 1-based list such as "1-3, 5"; every page when <paramref name="pages"/> is empty.</summary>
    public static IReadOnlyList<int> Pages(string? pages, int pageCount)
    {
        if (string.IsNullOrWhiteSpace(pages)) return [.. Enumerable.Range(0, pageCount)];
        return PageRanges.Parse(pages, pageCount)
            ?? throw new McpException($"Invalid 'pages': \"{pages}\". Use 1-based numbers and ranges such as \"1-3, 5\"; the document has {pageCount} page(s).");
    }

    /// <summary>Zero-based index of a 1-based page number.</summary>
    public static int Page(int page, int pageCount) =>
        page >= 1 && page <= pageCount ? page - 1
            : throw new McpException($"Page {page} does not exist: the document has {pageCount} page(s).");

    /// <summary>
    /// Runs a tool body, turning what it throws into a message for the assistant: without this the protocol answers
    /// only "an error occurred". Cancellation passes through.
    /// </summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> body)
    {
        try
        {
            return await body();
        }
        catch (OperationCanceledException) { throw; }
        catch (McpException) { throw; }
        catch (OcrUnavailableException ex) { throw new McpException("OCR is not available: " + ex.Message); }
        catch (Exception ex)
        {
            throw new McpException($"{ex.GetType().Name}: {ex.Message}");
        }
    }
}
