using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

namespace Hisui.Pdf.App.Services;

/// <summary>
/// Keeps one app process per user session: later launches (e.g. Explorer's "Open with" on several PDFs)
/// forward their command-line arguments to the running instance over a named pipe and exit, so all files end up as tabs.
/// </summary>
public static class SingleInstance
{
#if DEBUG
    // A development build runs beside the installed app instead of handing its files to it.
    private static readonly string Id = $"HisuiPDF.Debug.{Environment.UserName}.{Process.GetCurrentProcess().SessionId}";
#else
    private static readonly string Id = $"HisuiPDF.{Environment.UserName}.{Process.GetCurrentProcess().SessionId}";
#endif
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

    private static List<string>? _pendingLog = [];
    private static Action<string>? _log;

    /// <summary>Set once logging is up; lines written earlier are logged immediately.</summary>
    public static Action<string>? Log
    {
        set
        {
            List<string>? backlog;
            lock (Gate) { _log = value; backlog = _pendingLog; _pendingLog = null; }
            if (value is not null && backlog is not null) foreach (var line in backlog) value(line);
        }
    }

    private static void WriteLog(string line)
    {
        Action<string>? log;
        lock (Gate)
        {
            log = _log;
            if (log is null) { _pendingLog?.Add(line); return; }
        }
        log(line);
    }

    /// <summary>How long a later launch tries to hand its arguments over (the primary may still be starting) before it
    /// runs on its own; also how long the primary gives one connection to send its line and read the answer.</summary>
    private static readonly TimeSpan HandOverTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The primary's answer once it has taken a launch's line: only then is the launch's job done.</summary>
    private const string Taken = "K";

    /// <summary>Returns true when this process is the primary instance and should continue starting up.
    /// Returns false when the arguments were handed to the running instance.</summary>
    public static bool TryBecomePrimary(string[] args)
    {
        _mutex = new Mutex(true, Id, out var created);
        if (created)
        {
            _ = Task.Run(() => ListenAsync(Id, Deliver, CancellationToken.None));
            return true;
        }

        _mutex.Dispose();
        _mutex = null;
        // The primary may still be starting its pipe server (Explorer launches all copies at once): Forward retries for a
        // while. If the primary never takes them, run as an independent instance rather than dropping the files.
        return !Forward(Id, args, HandOverTimeout);
    }

    /// <summary>Hands <paramref name="args"/> to the instance serving <paramref name="pipeName"/>. True once that instance
    /// has answered that it took them; false when it could not be reached or refused within <paramref name="timeout"/>
    /// (this launch should then run on its own). Internal to the app; public for its tests.</summary>
    public static bool Forward(string pipeName, string[] args, TimeSpan timeout)
    {
        // One line per launch: "A:" + tab-separated args (existing files made absolute; the receiver's cwd differs). A
        // --convert value stays as it is, even where a file of that name exists here.
        var message = "A:" + string.Join('\t', args.Select((a, i) =>
            !CommandLineActions.IsSwitchValue(args, i) && File.Exists(a) ? Path.GetFullPath(a) : a));
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (SendAsync(pipeName, message, timeout - elapsed.Elapsed).GetAwaiter().GetResult()) return true;
                // Connected, but that server instance went without answering: it did not take the line, try again.
            }
            catch (IOException) { /* the instance broke before taking the line: try again */ }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or UnauthorizedAccessException)
            {
                WriteLog($"Single instance: handing the arguments over failed ({ex.GetType().Name}); running on its own");
                return false;
            }
            if (elapsed.Elapsed >= timeout)
            {
                WriteLog("Single instance: the running instance did not take the arguments; running on its own");
                return false;
            }
            Thread.Sleep(20);
        }
    }

    private static async Task<bool> SendAsync(string pipeName, string message, TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero) throw new TimeoutException();
        using var cts = new CancellationTokenSource(timeout);
        // CurrentUserOnly: the connection fails unless the pipe's server runs as this user, so a pipe of that name
        // taken first by another account never receives the files (this launch then runs on its own). Identification:
        // whoever serves the pipe may learn who connected, never act as this user (the default would let it impersonate).
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        await client.ConnectAsync(timeout, cts.Token);
        await client.WriteAsync(new UTF8Encoding(false).GetBytes(message + "\n"), cts.Token);
        await client.FlushAsync(cts.Token);
        using var reader = new StreamReader(client, Encoding.UTF8, false, 16, leaveOpen: true);
        return await reader.ReadLineAsync(cts.Token) == Taken;
    }

    private static NamedPipeServerStream CreateServer(string pipeName, bool first) =>
        new(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None));

    /// <summary>Waits for a client on <paramref name="server"/>; a failure (also one ConnectNamedPipe reports at once)
    /// comes out of the task, never out of the call.</summary>
    private static async Task AcceptAsync(NamedPipeServerStream server, CancellationToken ct) => await server.WaitForConnectionAsync(ct);

    /// <summary>
    /// Serves <paramref name="pipeName"/> until <paramref name="ct"/> is cancelled (the app: for as long as the process
    /// runs), handing each launch's arguments to <paramref name="deliver"/> once. The first server instance must be the
    /// pipe's first (FirstPipeInstance): a pipe of that name made earlier by another process is never joined. Each next
    /// instance is created, and waiting, before the one just connected is read, so a burst of launches is served at once
    /// and the name is never free for another process to take meanwhile. When the pipe can't be served (taken, or
    /// refused), this instance runs on its own: later launches don't reach it and run on their own too (their
    /// CurrentUserOnly connection fails, or times out). Internal to the app; public for its tests.
    /// </summary>
    public static async Task ListenAsync(string pipeName, Action<string[]> deliver, CancellationToken ct)
    {
        NamedPipeServerStream? server = null;
        try
        {
            server = CreateServer(pipeName, first: true);
            var waiting = AcceptAsync(server, ct);
            while (true)
            {
                try { await waiting; }
                catch (IOException)
                {
                    // A client that connected and left at once breaks this instance: replace it, the new one first.
                    var broken = server;
                    server = CreateServer(pipeName, first: false);
                    waiting = AcceptAsync(server, ct);
                    await broken.DisposeAsync();
                    continue;
                }
                var connected = server;
                server = null;
                try
                {
                    server = CreateServer(pipeName, first: false);
                    waiting = AcceptAsync(server, ct);
                }
                finally
                {
                    // On a thread of its own: the read may complete at once, and must not hold up the next client.
                    _ = Task.Run(() => ServeAsync(connected, deliver));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (server is not null) await server.DisposeAsync();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            WriteLog($"Single instance: the pipe can't be served ({ex.GetType().Name}: {ex.Message}); running on its own");
            if (server is not null) await server.DisposeAsync();
        }
    }

    /// <summary>Reads one launch's line, delivers it, answers <see cref="Taken"/>, then waits for the client to close
    /// (closing first could drop the answer unread). A client that sends nothing gets nothing, within
    /// <see cref="HandOverTimeout"/>.</summary>
    private static async Task ServeAsync(NamedPipeServerStream connected, Action<string[]> deliver)
    {
        await using (connected)
        {
            try
            {
                using var cts = new CancellationTokenSource(HandOverTimeout);
                using var reader = new StreamReader(connected, Encoding.UTF8, false, 1024, leaveOpen: true);
                if (await reader.ReadLineAsync(cts.Token) is not { } line || !line.StartsWith("A:")) return;
                deliver(line[2..].Split('\t', StringSplitOptions.RemoveEmptyEntries));
                await connected.WriteAsync(Encoding.ASCII.GetBytes(Taken + "\n"), cts.Token);
                await connected.FlushAsync(cts.Token);
                _ = await connected.ReadAsync(new byte[1], cts.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { /* client vanished: keep listening */ }
        }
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
