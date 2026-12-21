using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Hisui.Pdf.App.Services;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>
/// SingleInstance's pipe, on a pipe name of each test's own (never the running app's): a burst of launches (Explorer's
/// classic menu starts one process per selected file, all at once) each reach the primary, exactly once.
/// </summary>
public class SingleInstanceTests
{
    private static string UniquePipeName() => "HisuiPDF.Test." + Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData(2)]
    [InlineData(64)]
    public async Task ABurstOfLaunches_EveryOneArrives_Once(int launches)
    {
        var name = UniquePipeName();
        var received = new ConcurrentBag<string>();
        using var stop = new CancellationTokenSource();
        var listening = Task.Run(() => SingleInstance.ListenAsync(name, args => received.Add(string.Join('|', args)), stop.Token));

        // All clients start together, each on a thread of its own (as separate processes would).
        using var start = new Barrier(launches);
        var forwarded = new bool[launches];
        var clients = Enumerable.Range(0, launches).Select(i => new Thread(() =>
        {
            start.SignalAndWait();
            forwarded[i] = SingleInstance.Forward(name, ["--merge", $"file{i}.pdf"], TimeSpan.FromSeconds(20));
        })).ToList();
        clients.ForEach(t => t.Start());
        clients.ForEach(t => t.Join());

        Assert.All(forwarded, x => Assert.True(x)); // every launch handed its arguments over (none runs on its own)
        // Delivered before the client returns: nothing to wait for.
        Assert.Equal(Enumerable.Range(0, launches).Select(i => $"--merge|file{i}.pdf").Order(), received.Order());

        stop.Cancel();
        await listening;
    }

    [Fact]
    public async Task AServerGoneBeforeItAnswers_TheLaunchRunsOnItsOwn()
    {
        var name = UniquePipeName();
        // A server that takes the message and closes without acknowledging it (e.g. an instance broken meanwhile, then
        // no instance at all): the launch must not count the files as handed over.
        var server = Task.Run(async () =>
        {
            await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync();
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            return await reader.ReadLineAsync();
        });

        Assert.False(SingleInstance.Forward(name, ["a.pdf"], TimeSpan.FromSeconds(2)));
        Assert.Equal("A:a.pdf", await server);
    }

    /// <summary>The launch never lets the pipe's server act as its user: a server could otherwise be another account's
    /// (one that made the pipe name first) and impersonate the user it reads from.</summary>
    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task TheLaunch_GrantsTheServerIdentificationOnly()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Named pipe impersonation is Windows only.");
        var name = UniquePipeName();
        var server = Task.Run(async () =>
        {
            await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync();
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await reader.ReadLineAsync(); // a server can impersonate only once it has read from the pipe
            var level = TokenImpersonationLevel.None;
            pipe.RunAsClient(() => level = WindowsIdentity.GetCurrent(ifImpersonating: true)?.ImpersonationLevel ?? TokenImpersonationLevel.None);
            await pipe.WriteAsync("K\n"u8.ToArray());
            await pipe.FlushAsync();
            try { _ = await pipe.ReadAsync(new byte[1]); } catch (IOException) { }
            return level;
        });

        SingleInstance.Forward(name, ["a.pdf"], TimeSpan.FromSeconds(5));

        Assert.Equal(TokenImpersonationLevel.Identification, await server);
    }

    /// <summary>Connections that send nothing (e.g. another process of this user opening the pipe over and over) take
    /// at most <see cref="SingleInstance.MaxServing"/> places, never all the pipe's instances, and once they are gone
    /// the next launch is taken as usual.</summary>
    [Fact]
    public async Task ConnectionsThatSendNothing_AreCapped_AndTheNextLaunchIsTaken()
    {
        var name = UniquePipeName();
        var received = new ConcurrentBag<string>();
        using var stop = new CancellationTokenSource();
        var listening = Task.Run(() => SingleInstance.ListenAsync(name, args => received.Add(string.Join('|', args)), stop.Token));

        var holders = new ConcurrentBag<NamedPipeClientStream>();
        var threads = Enumerable.Range(0, SingleInstance.MaxServing + 16).Select(_ => new Thread(() =>
        {
            var client = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.CurrentUserOnly);
            try { client.Connect(5000); holders.Add(client); }
            catch (TimeoutException) { client.Dispose(); }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        // The ones served, plus one connected and waiting for a place (there is no instance left to connect to).
        Assert.InRange(holders.Count, SingleInstance.MaxServing, SingleInstance.MaxServing + 1);
        foreach (var holder in holders) holder.Dispose();

        Assert.True(SingleInstance.Forward(name, ["a.pdf"], TimeSpan.FromSeconds(10)));
        Assert.Equal(["a.pdf"], received);
        Assert.False(listening.IsCompleted);

        stop.Cancel();
        await listening;
    }

    /// <summary>When another process of this user holds every instance the pipe can have, the primary waits for one to
    /// come free instead of giving up the pipe (which would leave every later launch running on its own). The pipe gets
    /// a small limit here; the app's has none, where the same comes from kernel memory running out.</summary>
    [Fact]
    public async Task EveryPipeInstanceTaken_TheListenerWaits_AndServesAgain()
    {
        const int maxInstances = 4;
        var name = UniquePipeName();
        var received = new ConcurrentBag<string>();
        using var stop = new CancellationTokenSource();
        var listening = Task.Run(() => SingleInstance.ListenAsync(name, args => received.Add(string.Join('|', args)), stop.Token, maxInstances));
        Assert.True(SingleInstance.Forward(name, ["first.pdf"], TimeSpan.FromSeconds(10))); // the pipe is up

        var others = new List<NamedPipeServerStream>();
        var clients = new List<NamedPipeClientStream>();
        try
        {
            // Take every instance left, then connect to all of them: the listener's waiting one too, which makes it
            // need another instance while there is none to make.
            for (var i = 0; i < maxInstances; i++)
            {
                try
                {
                    others.Add(new NamedPipeServerStream(name, PipeDirection.InOut, maxInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly));
                }
                catch (IOException) { break; }
            }
            Assert.InRange(others.Count, 1, maxInstances - 1);
            for (var i = 0; i < maxInstances + 1; i++)
            {
                var client = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.CurrentUserOnly);
                try { client.Connect(300); clients.Add(client); }
                catch (TimeoutException) { client.Dispose(); break; }
            }
            await Task.Delay(300); // the listener meets the busy pipe, and keeps trying
            Assert.False(listening.IsCompleted);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
            others.ForEach(s => s.Dispose());
        }

        Assert.True(SingleInstance.Forward(name, ["second.pdf"], TimeSpan.FromSeconds(10)));
        Assert.Equal(["first.pdf", "second.pdf"], received.Order());
        Assert.False(listening.IsCompleted);

        stop.Cancel();
        await listening;
    }

    /// <summary>Once stopped (the app exiting), a launch is not taken: it runs on its own instead of being lost. A guard
    /// against regressions: cancelling the listener has always ended it.</summary>
    [Fact]
    public async Task AfterStop_ALaunchIsNotTaken()
    {
        var name = UniquePipeName();
        var received = new ConcurrentBag<string>();
        using var stop = new CancellationTokenSource();
        var listening = Task.Run(() => SingleInstance.ListenAsync(name, args => received.Add(string.Join('|', args)), stop.Token));
        Assert.True(SingleInstance.Forward(name, ["a.pdf"], TimeSpan.FromSeconds(10)));

        stop.Cancel();
        await listening;

        Assert.False(SingleInstance.Forward(name, ["b.pdf"], TimeSpan.FromSeconds(1)));
        Assert.Equal(["a.pdf"], received);
    }

    /// <summary>A launch connected before the stop but whose line comes after it is neither delivered nor answered.</summary>
    [Fact]
    public async Task ALineReadAfterStop_IsNotDeliveredNorAnswered()
    {
        var name = UniquePipeName();
        var received = new ConcurrentBag<string>();
        using var stop = new CancellationTokenSource();
        var listening = Task.Run(() => SingleInstance.ListenAsync(name, args => received.Add(string.Join('|', args)), stop.Token));

        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(5000);
        await Task.Delay(200); // the listener hands the connection over to be served
        stop.Cancel();
        await listening;

        string? answer;
        try
        {
            await client.WriteAsync("A:late.pdf\n"u8.ToArray());
            await client.FlushAsync();
            using var reader = new StreamReader(client, Encoding.UTF8, false, 16, leaveOpen: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            answer = await reader.ReadLineAsync(timeout.Token);
        }
        catch (IOException) { answer = null; }

        Assert.Null(answer);
        Assert.Empty(received);
    }
}
