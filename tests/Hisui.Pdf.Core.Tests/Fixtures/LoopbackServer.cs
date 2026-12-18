using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Hisui.Pdf.Core.Tests.Fixtures;

/// <summary>
/// A bare TCP listener on 127.0.0.1 that counts every connection made to it (whatever the protocol: HTTP, LDAP, FTP…)
/// and answers HTTP requests with <see cref="Handler"/>. Every URL it hands out lives under a path unique to this
/// instance, so nothing another run (or a cache keyed by URL) saw can answer for it.
/// </summary>
internal sealed class LoopbackServer : IDisposable
{
    /// <summary>What the server answers to one request: a status, extra header lines, a body, a delay before anything is
    /// sent, and whether to send a Content-Length (false: the body ends when the connection closes).</summary>
    public sealed record Reply(int Status, byte[] Body, string[]? Headers = null, TimeSpan Delay = default, bool ContentLength = true)
    {
        public static Reply Ok(byte[] body, string contentType = "application/pkix-cert") => new(200, body, [$"Content-Type: {contentType}"]);
        public static Reply NotFound { get; } = new(404, []);
        public static Reply Redirect(string location) => new(302, [], [$"Location: {location}"]);
    }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private int _connections;

    public LoopbackServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Prefix = $"/{Guid.NewGuid():N}";
        _ = AcceptAsync();
    }

    public int Port { get; }

    /// <summary>Path prefix unique to this instance.</summary>
    public string Prefix { get; }

    /// <summary>Connections accepted so far (any protocol).</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>Request paths received, in order.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>Answer to a request path (default: 404).</summary>
    public Func<string, Reply> Handler { get; set; } = _ => Reply.NotFound;

    /// <summary>An address on this server under its unique prefix, with <paramref name="scheme"/>.</summary>
    public string Url(string name, string scheme = "http") => $"{scheme}://127.0.0.1:{Port}{Prefix}/{name}";

    public string PathOf(string name) => $"{Prefix}/{name}";

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch { return; }
            Interlocked.Increment(ref _connections);
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var head = new StringBuilder();
            var buffer = new byte[1];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && head.Length < 16_384)
            {
                if (await stream.ReadAsync(buffer, timeout.Token) == 0) return;
                head.Append((char)buffer[0]);
            }
            var requestLine = head.ToString().Split("\r\n")[0].Split(' ');
            if (requestLine.Length < 2) return;
            var path = requestLine[1];
            Requests.Enqueue(path);
            var reply = Handler(path);
            if (reply.Delay > TimeSpan.Zero) await Task.Delay(reply.Delay, _stop.Token);
            var text = new StringBuilder($"HTTP/1.1 {reply.Status} X\r\nConnection: close\r\n");
            foreach (var h in reply.Headers ?? []) text.Append(h).Append("\r\n");
            if (reply.ContentLength) text.Append($"Content-Length: {reply.Body.Length}\r\n");
            text.Append("\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(text.ToString()), _stop.Token);
            await stream.WriteAsync(reply.Body, _stop.Token);
        }
        catch
        {
            // The client went away (a timeout, a refused size): nothing to answer.
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _listener.Dispose();
    }
}
