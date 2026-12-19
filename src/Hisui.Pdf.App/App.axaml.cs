using System.IO;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Logging;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Hisui.Pdf.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App;

public partial class App : Application
{
    private IHost? _host;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Views.MenuGestures.Install(); // menu shortcuts in the app's language
    }

    public override async void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var tFramework = Program.Startup.ElapsedMilliseconds;
            // Empty builder: the default one wires appsettings/env/command-line configuration, console lifetime and
            // logging providers the app doesn't use (logging is configured explicitly below), costing startup time.
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());

            builder.Services.AddPdfCore();
            builder.Services.AddSingleton<IFileDialogService, FileDialogService>();
            builder.Services.AddSingleton<ISettingsService, SettingsService>();
            builder.Services.AddSingleton<ISignatureService, SignatureService>();
            builder.Services.AddSingleton<IPrintService, PrintService>();
            builder.Services.AddSingleton<IWindowService, WindowService>();
            builder.Services.AddSingleton<IUpdateService, UpdateService>();
            // Scanners: Windows Image Acquisition; elsewhere there is no implementation and the command says so.
            if (OperatingSystem.IsWindows()) builder.Services.AddSingleton<IScannerService, WiaScannerService>();
            else builder.Services.AddSingleton<IScannerService, UnsupportedScannerService>();
            builder.Services.AddSingleton<Hisui.Pdf.Core.Abstractions.IOcrLanguageStore>(_ => new Hisui.Pdf.Core.Services.OcrLanguageStore(
                System.IO.Path.Combine(AppContext.BaseDirectory, "tessdata"), AppDataPaths.TessDataDir,
                new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(5) }));
            builder.Services.AddSingleton<ILocalizer>(Localizer.Instance);
            // Transient so each window owns an independent view model + document session (multi-window).
            builder.Services.AddTransient<MainViewModel>();
            builder.Services.AddTransient<DocumentView>();
            builder.Services.AddSingleton<MainWindow>(); // tabbed shell; each tab is a DocumentView

            builder.Logging.ClearProviders();
            builder.Logging.AddDebug();
            builder.Logging.AddProvider(new FileLoggerProvider());

            _host = builder.Build();
            await _host.StartAsync();
            var tHost = Program.Startup.ElapsedMilliseconds;

            // Make crashes and fire-and-forget failures visible in the log viewer.
            var crashLog = _host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Unhandled");
            AppDomain.CurrentDomain.UnhandledException += (_, e) => crashLog.LogCritical(e.ExceptionObject as Exception, "Unhandled exception");
            TaskScheduler.UnobservedTaskException += (_, e) => crashLog.LogError(e.Exception, "Unobserved task exception");
            // An exception escaping a UI event handler (async void included) would close the app and lose unsaved work;
            // log it and keep running instead. Out-of-memory still ends the process: its state can't be trusted.
            Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                crashLog.LogError(e.Exception, "Unhandled exception on the UI thread");
                if (e.Exception is not OutOfMemoryException) e.Handled = true;
            };

            // Apply the saved language before any view is built so the first render is localized.
            var settings = _host.Services.GetRequiredService<ISettingsService>();
            Localizer.Instance.SetLanguage(settings.Settings.Language ?? Localizer.BaseLanguage);

            // Apply the saved theme (Light / Dark / System) before the first window is shown.
            Theming.ThemeManager.Apply(settings.Settings.Theme);

            var tSettings = Program.Startup.ElapsedMilliseconds;
            StartupMarks.Mark("settings");
            var window = _host.Services.GetRequiredService<MainWindow>();
            var tWindow = Program.Startup.ElapsedMilliseconds;
            StartupMarks.Mark("window");
            var startupLog = _host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
            window.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                startupLog.LogInformation("Startup: framework {Framework} ms, host {Host} ms, settings {Settings} ms, window {Window} ms, first frame {Shown} ms",
                    tFramework, tHost, tSettings, tWindow, Program.Startup.ElapsedMilliseconds), Avalonia.Threading.DispatcherPriority.Background);
            // The line above is posted at Background priority, so it also counts work queued behind the first frame.
            // The marks time the steps in between and the frame actually drawn ("frame": its composition batch
            // rendered); with a file on the command line a second line times its first page ("page").
            // A file to open is any argument but a "--convert docx|txt|png" pair or "--combine", as MainWindow.OpenArgs reads them
            // (a missing or failing one ends the marks: StartupMarks.PageAbandoned).
            var startArgs = desktop.Args ?? [];
            var startsWithFile = false;
            for (var i = 0; i < startArgs.Length; i++)
            {
                if (startArgs[i] == "--convert" && i + 1 < startArgs.Length && startArgs[i + 1] is "docx" or "txt" or "png") i++;
                else if (startArgs[i] != "--combine") StartupMarks.ExpectPage = startsWithFile = true;
            }
            StartupMarks.Log = line => startupLog.LogInformation("{Marks}", line);
            window.Opened += (_, _) =>
            {
                StartupMarks.Mark("opened");
                window.RequestAnimationFrame(_ => StartupMarks.Mark("tick")); // first render pass starts on the UI thread
                StartupMarks.MarkWhenRendered("frame", window, StartupMarks.FrameRendered);
            };
            // The start-screen thumbnails read files and use PDFium: none before the first frame is drawn.
            window.Opened += (_, _) =>
            {
                if (Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(window)?.Compositor is { } compositor)
                    compositor.RequestCompositionBatchCommitAsync().Rendered.ContinueWith(_ => MainViewModel.OnFirstFrameShown(),
                        TaskContinuationOptions.ExecuteSynchronously);
                else MainViewModel.OnFirstFrameShown();
            };
            desktop.MainWindow = window;
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnLastWindowClose; // windows are peers; exit with the last one

            // Crash recovery: periodic copies of unsaved documents; the copies a crashed run left behind are offered
            // once the first frame is up (listing them touches the disk, so it never delays startup).
            var recoveryLog = _host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Recovery");
            MainViewModel.StartRecovery(new Hisui.Pdf.Core.IO.RecoveryStore(AppDataPaths.RecoveryDir, recoveryLog),
                settings.Settings.AutoSaveMinutes, recoveryLog);
            window.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = window.OfferRecoveryAsync(),
                Avalonia.Threading.DispatcherPriority.Background);

            // Silent startup check (first window only); only prompts if a newer, non-skipped release exists.
            if (settings.Settings.CheckForUpdates)
                window.Opened += (_, _) => _ = window.CurrentView?.CheckForUpdatesAsync(manual: false);

            // "Open with" / command-line: open every file passed (the first reuses the empty startup tab).
            window.OpenArgs(desktop.Args ?? []);
            // No file to open: the tabs of the last session come back (Preferences; files that still exist).
            if (!startsWithFile) window.RestoreSession();

            // Arguments forwarded by later launches (single instance) open as extra tabs here.
            SingleInstance.Received = args => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                var target = MainWindow.Active ?? window;
                target.Bring();
                target.OpenArgs(args);
            });

            // Requests of the app's MCP server (an AI assistant): answered on the UI thread, see MainWindow.Assistant.cs.
            var assistantLog = _host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Assistant");
            SingleInstance.Request = json => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => MainWindow.HandleAssistantRequestAsync(json, settings, assistantLog));

            StartupMarks.Mark("show"); // the lifetime shows MainWindow right after this method returns
            desktop.Exit += async (_, _) =>
            {
                (settings as SettingsService)?.Flush(); // settings are written in the background: finish before exiting
                MainViewModel.FlushRecovery(TimeSpan.FromSeconds(5)); // the closed tabs' copies are deleted in the background too
                await _host.StopAsync();
                _host.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
