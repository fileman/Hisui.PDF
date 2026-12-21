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
    private static readonly CancellationTokenSource Listening = new();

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
            _ = Task.Run(() => ListenAsync(Id, Deliver, Listening.Token));
            return true;
        }

        _mutex.Dispose();
        _mutex = null;
        // The primary may still be starting its pipe server (Explorer launches all copies at once): Forward retries for a
        // while. If the primary never takes them, run as an independent instance rather than dropping the files.
        return !Forward(Id, args, HandOverTimeout);
    }

    /// <summary>Stops serving the pipe; the app calls it as it exits, once its windows are gone. A later launch is then
    /// not taken here, where its files would be lost, but runs on its own; a line read after this is not delivered.
    /// A line delivered just before it is still answered, and its post to the UI thread may then never run: that
    /// window is now as short as the exit's start, no longer the whole exit.</summary>
    public static void Stop() => Listening.Cancel();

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

    /// <summary>How many connections the primary serves at once. One that sends nothing keeps its place for up to
    /// <see cref="HandOverTimeout"/>; past this many, the next connection waits for a place (still connected, so the pipe
    /// name stays taken) before another instance is made. A process that opens the pipe over and over can then delay
    /// later launches, never make the primary create instances without end (until kernel memory or the pipe's limit runs
    /// out, which once ended ListenAsync for good, and every later launch ran on its own).</summary>
    public const int MaxServing = 32;

    /// <summary>The longest pause between attempts to make a server instance while the pipe has none left to give.</summary>
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(2);

    private static NamedPipeServerStream CreateServer(string pipeName, bool first, int maxInstances) =>
        new(pipeName, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None));

    /// <summary>Makes the next server instance. While the pipe has no instance left to give (another process of this
    /// user holds them all) it tries again, less and less often, until it can or <paramref name="ct"/> is cancelled,
    /// rather than give up serving the pipe for good. With a limit on instances that is "All pipe instances are busy"
    /// (IOException); with none (the app's), Windows makes instances until kernel memory runs out, and the constructor
    /// then throws OutOfMemoryException: as transient here as the other, once that process lets them go.</summary>
    private static async Task<NamedPipeServerStream> CreateNextAsync(string pipeName, int maxInstances, CancellationToken ct)
    {
        var delay = TimeSpan.FromMilliseconds(50);
        var logged = false;
        while (true)
        {
            try { return CreateServer(pipeName, first: false, maxInstances); }
            catch (Exception ex) when (ex is IOException or OutOfMemoryException)
            {
                if (!logged) WriteLog($"Single instance: no pipe instance free ({ex.GetType().Name}); trying again");
                logged = true;
            }
            await Task.Delay(delay, ct);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
        }
    }

    /// <summary>Waits for a client on <paramref name="server"/>; a failure (also one ConnectNamedPipe reports at once)
    /// comes out of the task, never out of the call.</summary>
    private static async Task AcceptAsync(NamedPipeServerStream server, CancellationToken ct) => await server.WaitForConnectionAsync(ct);

    /// <summary>
    /// Serves <paramref name="pipeName"/> until <paramref name="ct"/> is cancelled (the app: until <see cref="Stop"/>, as
    /// it exits), handing each launch's arguments to <paramref name="deliver"/> once; a line read after that is neither
    /// delivered nor answered. The first server instance must be the pipe's first (FirstPipeInstance): a pipe of that
    /// name made earlier by another process is never joined. Each next instance is created, and waiting, before the one
    /// just connected is read, so a burst of launches is served at once and the name is never free for another process
    /// to take meanwhile; at most <see cref="MaxServing"/> are served at a time. When the pipe can't be served (taken,
    /// or refused), this instance runs on its own: later launches don't reach it and run on their own too (their
    /// CurrentUserOnly connection fails, or times out). <paramref name="maxInstances"/> limits the pipe's instances, for
    /// tests only (the app's pipe has no limit). Internal to the app; public for its tests.
    /// </summary>
    public static async Task ListenAsync(string pipeName, Action<string[]> deliver, CancellationToken ct,
        int maxInstances = NamedPipeServerStream.MaxAllowedServerInstances)
    {
        // Never disposed: ServeAsync calls still running when this returns release their place into it.
        var places = new SemaphoreSlim(MaxServing, MaxServing);
        NamedPipeServerStream? server = null, connected = null;
        try
        {
            server = CreateServer(pipeName, first: true, maxInstances);
            var waiting = AcceptAsync(server, ct);
            while (true)
            {
                try { await waiting; }
                catch (IOException)
                {
                    // A client that connected and left at once breaks this instance: replace it, the new one first.
                    connected = server;
                    server = null;
                    server = await CreateNextAsync(pipeName, maxInstances, ct);
                    waiting = AcceptAsync(server, ct);
                    var broken = connected;
                    connected = null;
                    await broken.DisposeAsync();
                    continue;
                }
                connected = server;
                server = null;
                await places.WaitAsync(ct);
                try
                {
                    server = await CreateNextAsync(pipeName, maxInstances, ct);
                    waiting = AcceptAsync(server, ct);
                }
                catch
                {
                    places.Release();
                    throw;
                }
                var serving = connected;
                connected = null;
                // On a thread of its own: the read may complete at once, and must not hold up the next client.
                _ = Task.Run(() => ServeAsync(serving, deliver, places, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            WriteLog($"Single instance: the pipe can't be served ({ex.GetType().Name}: {ex.Message}); running on its own");
        }
        finally
        {
            // A connection not yet served gets no answer: its launch runs on its own.
            if (connected is not null) await connected.DisposeAsync();
            if (server is not null) await server.DisposeAsync();
        }
    }

    /// <summary>Reads one launch's line, delivers it, answers <see cref="Taken"/>, then waits for the client to close
    /// (closing first could drop the answer unread), and gives its place back. A client that sends nothing gets
    /// nothing, within <see cref="HandOverTimeout"/>; once <paramref name="stop"/> is cancelled, a line not yet
    /// delivered never is, and gets no answer.</summary>
    private static async Task ServeAsync(NamedPipeServerStream connected, Action<string[]> deliver, SemaphoreSlim places,
        CancellationToken stop)
    {
        try
        {
            await using (connected)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(HandOverTimeout);
                    using var reading = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stop);
                    using var reader = new StreamReader(connected, Encoding.UTF8, false, 1024, leaveOpen: true);
                    if (await reader.ReadLineAsync(reading.Token) is not { } line || !line.StartsWith("A:")) return;
                    if (stop.IsCancellationRequested) return; // the app is exiting: the launch runs on its own
                    deliver(line[2..].Split('\t', StringSplitOptions.RemoveEmptyEntries));
                    // Delivered: answer even if the app starts exiting now, or the launch would open the files again.
                    await connected.WriteAsync(Encoding.ASCII.GetBytes(Taken + "\n"), timeout.Token);
                    await connected.FlushAsync(timeout.Token);
                    _ = await connected.ReadAsync(new byte[1], timeout.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { /* client vanished: keep listening */ }
            }
        }
        finally
        {
            places.Release();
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
