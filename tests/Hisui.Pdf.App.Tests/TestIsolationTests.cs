using System.Reflection;
using Avalonia;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>
/// The test host never reaches the user's files: no app service that reads or writes %APPDATA%\Hisui.PDF (settings,
/// signature library, log), %LOCALAPPDATA%\Hisui.PDF (crash recovery), the user's folders (file dialogs) or the
/// network (updates, OCR language downloads) is in the container, and the desktop startup that would start them
/// (App.OnFrameworkInitializationCompleted) does not run.
/// </summary>
public class TestIsolationTests(UiSession ui)
{
    [Fact]
    public Task TestHost_UsesNoServiceThatReachesUserFoldersOrTheNetwork() => ui.RunAsync(() =>
    {
        using var services = TestHost.Build();
        Assert.IsType<InMemorySettings>(services.GetRequiredService<ISettingsService>());
        var appAssembly = typeof(App).Assembly;
        foreach (var type in new[] { typeof(IFileDialogService), typeof(ISignatureService), typeof(IPrintService),
                     typeof(IWindowService), typeof(IUpdateService), typeof(IOcrLanguageStore) })
        {
            var implementation = services.GetRequiredService(type).GetType();
            Assert.NotEqual(appAssembly, implementation.Assembly); // a test double, not the app's file/network-backed one
            Assert.NotEqual(typeof(IOcrLanguageStore).Assembly, implementation.Assembly);
        }

        // No desktop lifetime: App.OnFrameworkInitializationCompleted skipped the settings file, the log file, crash
        // recovery and the update check.
        Assert.Null(Application.Current!.ApplicationLifetime);
        var recovery = typeof(MainViewModel).GetProperty("Recovery", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Null(recovery.GetValue(null));

        // The taskbar Jump List publisher never starts (see UiSession.MuteJumpList).
        var jumpList = typeof(App).Assembly.GetType("Hisui.Pdf.App.Services.WindowsJumpList")!;
        Assert.Equal(true, jumpList.GetField("_running", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null));
        return Task.CompletedTask;
    });
}
