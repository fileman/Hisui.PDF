using Avalonia;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Xunit;

[assembly: AssemblyFixture(typeof(Hisui.Pdf.App.Tests.Infrastructure.UiSession))]
// One Avalonia application and one UI thread per process, and MainWindow keeps a static list of its windows: tests run
// one at a time so none sees another's windows, tabs or dispatcher work.
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace Hisui.Pdf.App.Tests.Infrastructure;

/// <summary>
/// The app's <see cref="App"/> (its styles, theme and resources) on Avalonia's headless platform: no native window, no
/// display, no input devices. <see cref="App.OnFrameworkInitializationCompleted"/> does nothing here (no desktop
/// lifetime), so the real settings, log file, crash recovery and update check are never started. Every test body runs
/// on the session's UI thread through <see cref="RunAsync"/>.
/// </summary>
public sealed class UiSession : IDisposable
{
    private readonly HeadlessUnitTestSession _session =
        HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder), AvaloniaTestIsolationLevel.PerAssembly);

    public UiSession() => MuteJumpList();

    /// <summary>
    /// A document view publishes the recent files to the Windows taskbar Jump List whenever it comes into view
    /// (WindowsJumpList.Update: a shell call writing under the user's profile). The app has no seam for it, so the
    /// test process marks its publisher as already running: updates are queued and never handed to the shell. Fails
    /// loudly if the field is renamed, rather than letting the tests reach the shell.
    /// </summary>
    private static void MuteJumpList()
    {
        var jumpList = typeof(App).Assembly.GetType("Hisui.Pdf.App.Services.WindowsJumpList", throwOnError: true)!;
        var running = jumpList.GetField("_running", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("WindowsJumpList._running not found: the tests would publish a Jump List");
        running.SetValue(null, true);
    }

    /// <summary>Longest a test body may take before it fails (an await that never completes, e.g. an open that hangs).</summary>
    public static readonly TimeSpan TestTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Runs <paramref name="test"/> on the UI thread and waits for it, exceptions included; fails with a
    /// <see cref="TimeoutException"/> after <see cref="TestTimeout"/>.</summary>
    public async Task RunAsync(Func<Task> test)
    {
        // Bounded on the UI thread: a body whose await never completes is abandoned there (TimeoutException), so the
        // session's dispatcher frame ends and the next tests still run. No cancellation token goes to Dispatch: on
        // cancellation the session leaves its frame and then blocks the UI thread on the unfinished body.
        var dispatched = _session.Dispatch(async () =>
        {
            await test().WaitAsync(TestTimeout);
            return true;
        }, CancellationToken.None);
        // Bounded here too, a little later: a body blocking the UI thread synchronously never reaches its own bound.
        var bounded = dispatched.WaitAsync(TestTimeout + TimeSpan.FromSeconds(30));
        // The session completes its task on its UI thread, and a plain await would let the runner carry on there (the
        // next test's dispatch, the fixture's Dispose) and wait on that thread forever: resume on the thread pool.
        await bounded.ContinueWith(static _ => { }, CancellationToken.None,
            TaskContinuationOptions.RunContinuationsAsynchronously, TaskScheduler.Default);
        await bounded; // completed: rethrows the test's failure (or the timeout) here
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>Entry point the headless session builds the application from (found by name: BuildAvaloniaApp).</summary>
public static class TestAppBuilder
{
    // Skia, as the app draws: real text measurement and bitmaps. Text uses the fonts the app's styles ask for (App.axaml:
    // "Segoe UI Variable Text, Segoe UI" first, so system fonts where installed); the bundled Inter is the default family
    // for anything else, as the app sets it on Linux.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .WithInterFont()
        .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>Layout and dispatcher helpers for headless tests.</summary>
public static class Ui
{
    /// <summary>Drains the dispatcher queue and runs layout until both are quiet (bounded): bindings, layout passes
    /// started by viewport changes, posted work.</summary>
    public static void Settle(Layoutable root, int rounds = 6)
    {
        for (var i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
            root.UpdateLayout();
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Closes a main window whatever its documents' state and checks that it is gone. A window with unsaved changes
    /// asks before closing (MainWindow.OnClosing) and no one answers a prompt on the headless platform, so the window
    /// would stay open, and in MainWindow's static window list, for every test after it. The test marks the close as
    /// already confirmed. Fails loudly if the field is renamed.
    /// </summary>
    public static async Task CloseDiscardingAsync(Hisui.Pdf.App.Views.MainWindow window)
    {
        var confirmed = typeof(Hisui.Pdf.App.Views.MainWindow).GetField("_closeConfirmed",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("MainWindow._closeConfirmed not found: the window would wait for a prompt");
        confirmed.SetValue(window, true);

        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!closed && watch.ElapsedMilliseconds < 10_000)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        if (!closed) throw new InvalidOperationException("MainWindow did not close");
    }

    /// <summary>Lets background work (PDF open, renders) finish: yields the UI thread until <paramref name="done"/>
    /// holds, then settles <paramref name="root"/>. Fails after <paramref name="timeoutMs"/>.</summary>
    public static async Task WaitUntilAsync(Func<bool> done, Layoutable root, int timeoutMs = 15_000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Condition not reached in " + timeoutMs + " ms");
            Settle(root, 1);
            await Task.Delay(10);
        }
        Settle(root);
    }
}
