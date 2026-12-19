using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using Hisui.Pdf.Core.IO;

namespace Hisui.Pdf.App.Services;

/// <summary>
/// Keeps one app process per user session: later launches (e.g. Explorer's "Open with" on several PDFs)
/// forward their command-line arguments to the running instance over a named pipe and exit, so all files end up as tabs.
/// The same pipe takes the requests of the app's MCP server (an AI assistant driving this window): one JSON line in,
/// one JSON line back. See <see cref="AppPipe"/>. The pipe is open to the current user only.
/// </summary>
internal static class SingleInstance
{
#if DEBUG
    // A development build runs beside the installed app instead of handing its files to it.
    private static readonly string Id = AppPipe.Name(debugBuild: true);
#else
    private static readonly string Id = AppPipe.Name(debugBuild: false);
#endif

    /// <summary>The pipe this build's running instance listens on.</summary>
    public static string PipeName => Id;

    /// <summary>Answers a JSON request with a JSON line. Set once the UI is ready; until then requests are told the
    /// app is starting.</summary>
    public static Func<string, Task<string>>? Request { get; set; }

    private const string StartingAnswer = """{"ok":false,"starting":true,"error":"The Hisui PDF app is still starting. Try again in a moment."}""";
    private const string FailedAnswer = """{"ok":false,"error":"The Hisui PDF app could not handle the request."}""";
    private static readonly object Gate = new();
    private static List<string[]>? _pending = [];
    private static Action<string[]>? _received;
    private static Mutex? _mutex;

    /// <summary>Set once the UI is ready; arguments that arrived earlier are delivered immediately.</summary>
    public static Action<string[]>? Received
    {
        set
        {
            List<string[]>? backlog;
            lock (Gate) { _received = value; backlog = _pending; _pending = null; }
            if (value is not null && backlog is not null) foreach (var args in backlog) value(args);
        }
    }

    /// <summary>Returns true when this process is the primary instance and should continue starting up.
    /// Returns false when the arguments were handed to the running instance.</summary>
    public static bool TryBecomePrimary(string[] args)
    {
        _mutex = new Mutex(true, Id, out var created);
        if (created)
        {
            _ = Task.Run(ListenAsync);
            return true;
        }

        _mutex.Dispose();
        _mutex = null;
        // The primary may still be starting its pipe server (Explorer launches all copies at once): retry briefly.
        // If it never answers, run as an independent instance rather than dropping the files.
        return !Forward(args);
    }

    private static bool Forward(string[] args)
    {
        // One line per launch: "A:" + tab-separated args (existing files made absolute; the receiver's cwd differs).
        var message = AppPipe.ArgsPrefix + string.Join('\t', args.Select(a => File.Exists(a) ? Path.GetFullPath(a) : a));
        try
        {
            using var client = new NamedPipeClientStream(".", Id, PipeDirection.Out);
            client.Connect(10_000);
            using var writer = new StreamWriter(client, new UTF8Encoding(false));
            writer.WriteLine(message);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            return false;
        }
    }

    private static async Task ListenAsync()
    {
        while (true)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(Id, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync();
                // Served on its own: a request can take a while (opening a file), and launches must not wait behind it.
                _ = ServeAsync(server);
                server = null;
            }
            catch (IOException) { /* client vanished while connecting: keep listening */ }
            finally
            {
                if (server is not null) await server.DisposeAsync();
            }
        }
    }

    private static async Task ServeAsync(NamedPipeServerStream server)
    {
        try
        {
            await using (server)
            {
                var utf8 = new UTF8Encoding(false);
                using var reader = new StreamReader(server, utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                if (await reader.ReadLineAsync() is not { } line) return;
                if (line.StartsWith(AppPipe.ArgsPrefix, StringComparison.Ordinal))
                {
                    Deliver(line[AppPipe.ArgsPrefix.Length..].Split('\t', StringSplitOptions.RemoveEmptyEntries));
                }
                else if (line.StartsWith(AppPipe.RequestPrefix, StringComparison.Ordinal))
                {
                    string answer;
                    try
                    {
                        answer = Request is { } handler ? await handler(line[AppPipe.RequestPrefix.Length..]) : StartingAnswer;
                    }
                    catch (Exception) { answer = FailedAnswer; } // the handler logs its own failures
                    await server.WriteAsync(utf8.GetBytes(answer.ReplaceLineEndings(" ") + "\n"));
                    await server.FlushAsync();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* client vanished mid-message */ }
    }

    private static void Deliver(string[] args)
    {
        Action<string[]>? handler;
        lock (Gate)
        {
            handler = _received;
            if (handler is null) { _pending!.Add(args); return; }
        }
        handler(args);
    }
}
