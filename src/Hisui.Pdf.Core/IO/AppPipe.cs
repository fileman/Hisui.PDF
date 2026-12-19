using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

namespace Hisui.Pdf.Core.IO;

/// <summary>
/// The named pipe of the running app (one per user session) and the client side of its request/response messages.
/// A message is one UTF-8 line: <see cref="ArgsPrefix"/> + tab-separated command-line arguments (a later launch handing
/// its files over, no answer), or <see cref="RequestPrefix"/> + a JSON request, answered with one JSON line.
/// The pipe is open to the current user only.
/// </summary>
public static class AppPipe
{
    public const string ArgsPrefix = "A:";
    public const string RequestPrefix = "R:";

    /// <summary>The pipe (and mutex) name of the app for this user and session. A development build has its own, so it
    /// runs beside the installed app.</summary>
    public static string Name(bool debugBuild) =>
        $"HisuiPDF.{(debugBuild ? "Debug." : "")}{Environment.UserName}.{Process.GetCurrentProcess().SessionId}";

    /// <summary>
    /// Sends one JSON request to the running app and returns its JSON answer. Null when no app answers on
    /// <paramref name="pipeName"/> within <paramref name="connectTimeout"/> (not running) or it closed the pipe without
    /// answering. Throws <see cref="TimeoutException"/> when the app took the request but did not answer within
    /// <paramref name="answerTimeout"/> (e.g. a dialog of its own is waiting for the user).
    /// </summary>
    public static async Task<string?> RequestAsync(string pipeName, string json, TimeSpan connectTimeout, TimeSpan answerTimeout,
        CancellationToken ct = default)
    {
        if (json.AsSpan().IndexOfAny('\r', '\n') >= 0) throw new ArgumentException("A request is a single line.", nameof(json));

        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await client.ConnectAsync((int)connectTimeout.TotalMilliseconds, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        using var answerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        answerCts.CancelAfter(answerTimeout);
        try
        {
            var utf8 = new UTF8Encoding(false);
            await client.WriteAsync(utf8.GetBytes(RequestPrefix + json + "\n"), answerCts.Token);
            await client.FlushAsync(answerCts.Token);
            using var reader = new StreamReader(client, utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            return await reader.ReadLineAsync(answerCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The app did not answer in time.");
        }
        catch (IOException)
        {
            return null;
        }
    }
}
