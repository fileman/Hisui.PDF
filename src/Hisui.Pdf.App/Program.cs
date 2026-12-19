using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Hisui.Pdf.App.Services;

namespace Hisui.Pdf.App;

internal sealed class Program
{
    /// <summary>Started at process entry; startup milestones are logged against it.</summary>
    internal static readonly System.Diagnostics.Stopwatch Startup = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Wall-clock time of <see cref="Main"/>: with the process start time it gives the runtime's own startup.</summary>
    internal static DateTime MainUtc { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        Startup.Restart(); // the static is initialized lazily; start timing at entry
        MainUtc = DateTime.UtcNow;
        // "--mcp": this process is the MCP server of an AI assistant (standard input/output), not a window. Checked
        // before the single-instance hand-over, which would pass the argument to the running app and exit.
        if (args is ["--mcp", ..])
        {
            McpMode.Run();
            return;
        }
        if (!SingleInstance.TryBecomePrimary(args)) return;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
        // The linux-x64 SkiaSharp native build has no fontconfig, so Skia reports no system default font and
        // Avalonia aborts at startup ("Default font family name can't be null or empty"). Use the bundled Inter.
        return OperatingSystem.IsLinux()
            ? builder.With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
            : builder;
    }
}

/// <summary>
/// Startup milestones in ms since <see cref="Program.Main"/>, written to the log once the first frame is on screen
/// (and, when a file was passed, once its first page is). The first mark of each name wins (later tabs and windows
/// don't overwrite it); after <see cref="Stop"/> every call is a no-op. Thread-safe: render marks come from the
/// render thread.
/// </summary>
internal static class StartupMarks
{
    private static readonly object Gate = new();
    private static List<(string Name, long Ms)>? _marks = [];
    private static readonly HashSet<string> Seen = [];
    private static volatile bool _stopped; // lock-free check for the calls made long after startup

    public static void Mark(string name)
    {
        if (_stopped) return;
        var ms = Program.Startup.ElapsedMilliseconds;
        lock (Gate)
        {
            if (_marks is null || Seen.Count >= 64 || !Seen.Add(name)) return;
            _marks.Add((name, ms));
        }
    }

    /// <summary>Writes a line to the log. Set by App.</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>A file was passed on the command line: after the first frame, the marks go on until its first page.</summary>
    public static bool ExpectPage { get; set; }

    private static bool _frameLogged, _pageRendered; // UI thread only

    /// <summary>The first frame is drawn (UI thread): logs every mark so far; ends the marks unless a page is awaited.</summary>
    public static void FrameRendered()
    {
        if (_stopped || _frameLogged) return;
        _frameLogged = true;
        Log?.Invoke("Startup marks: " + Take(withRuntime: true)); // a page drawn already is in this line
        if (!ExpectPage || _pageRendered) Stop();
    }

    /// <summary>The startup file's first page is drawn (UI thread): logs its marks after the frame line, then ends.</summary>
    public static void PageRendered()
    {
        if (_stopped) return;
        _pageRendered = true;
        if (!_frameLogged) return; // FrameRendered logs it with the frame marks and stops
        Log?.Invoke("Startup page: " + Take());
        Stop();
    }

    /// <summary>The startup file is not going to show (missing, failed, cancelled): no page line.</summary>
    public static void PageAbandoned()
    {
        if (_stopped) return;
        ExpectPage = false;
        if (_frameLogged) Stop();
    }

    public static bool IsActive => !_stopped;

    /// <summary>Marks <paramref name="name"/> when the render thread has drawn the next composition batch of
    /// <paramref name="visual"/>'s compositor (everything the UI thread changed up to its commit), then posts
    /// <paramref name="then"/> to the UI thread.</summary>
    public static void MarkWhenRendered(string name, Visual visual, Action? then = null)
    {
        if (!IsActive || ElementComposition.GetElementVisual(visual)?.Compositor is not { } compositor) return;
        compositor.RequestCompositionBatchCommitAsync().Rendered.ContinueWith(_ =>
        {
            Mark(name); // on the render thread, as soon as the batch is drawn (continuations of Rendered run inline)
            if (then is not null) Avalonia.Threading.Dispatcher.UIThread.Post(then, Avalonia.Threading.DispatcherPriority.Background);
        }, TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    /// <summary>The marks taken since the last call, as "name N" pairs (runtime = process start to Main).</summary>
    public static string Take(bool withRuntime = false)
    {
        List<(string Name, long Ms)> taken;
        lock (Gate)
        {
            if (_marks is null) return "";
            taken = [.. _marks];
            _marks.Clear(); // the names stay in Seen: the first write still wins
        }
        var parts = taken.OrderBy(m => m.Ms).Select(m => $"{m.Name} {m.Ms}");
        if (withRuntime)
        {
            // Methods the JIT compiled so far (ReadyToRun code is not counted) and the time it took, all threads.
            parts = parts.Append($"jit {System.Runtime.JitInfo.GetCompiledMethodCount()} methods {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:0} ms");
            try
            {
                var runtime = (Program.MainUtc - System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalMilliseconds;
                parts = parts.Prepend($"runtime {runtime:0}");
            }
            catch (Exception) { } // process times not available: leave it out
        }
        return string.Join(", ", parts);
    }

    public static void Stop()
    {
        _stopped = true;
        lock (Gate) _marks = null;
    }
}
