using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Hisui.Pdf.Core;
using Hisui.Pdf.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Hisui.Pdf.App.Tests.Infrastructure;

/// <summary>
/// The app's container (App.OnFrameworkInitializationCompleted) with every service that reaches the user's folders,
/// the network or the shell replaced: settings live in memory (no %APPDATA%\Hisui.PDF\settings.json), the signature
/// library, file dialogs, printing, windows, updates and OCR languages are mocks, logging has no provider (no
/// hisui.log). Crash recovery is never started (MainViewModel.StartRecovery is App-only), so nothing is written under
/// %LOCALAPPDATA%\Hisui.PDF. The PDF engine is the real one (Core), reading only the files a test writes to its
/// <see cref="TempFolder"/>.
/// </summary>
public static class TestHost
{
    public static ServiceProvider Build(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddPdfCore();
        services.AddLogging(); // no provider: nothing written anywhere
        services.AddSingleton(new Mock<IFileDialogService>().Object); // every picker "cancelled"
        services.AddSingleton<ISettingsService, InMemorySettings>();
        services.AddSingleton(Mock.Of<ISignatureService>(s => s.Signatures == Array.Empty<SavedSignature>()));
        services.AddSingleton(new Mock<IPrintService>().Object);
        services.AddSingleton(new Mock<IWindowService>().Object);
        services.AddSingleton<IScannerService, UnsupportedScannerService>(); // no device access; scan tests register a fake
        services.AddSingleton(Mock.Of<IUpdateService>(u => u.CurrentVersion == new Version(1, 0)));
        services.AddSingleton(new Mock<IOcrLanguageStore>().Object);
        services.AddSingleton<ILocalizer>(Localizer.Instance);
        services.AddTransient<MainViewModel>();
        services.AddTransient<DocumentView>();
        configure?.Invoke(services); // later registrations win
        return services.BuildServiceProvider();
    }
}

/// <summary>Settings as the app's defaults, in memory only, but for the zoom: pages open at 100% instead of fitted to
/// the width. A fit follows the viewport, so its zoom moves whenever a late render or a scroll bar changes the layout
/// (deferred while a field is edited, applied when it is left): the page is resized and its field editors rebuilt at a
/// moment that depends on the machine's speed, and a test holding an editor then finds it gone. A test about fitting
/// sets the mode itself.</summary>
public sealed class InMemorySettings : ISettingsService
{
    public AppSettings Settings { get; } = new() { FitMode = "None" };
    public void AddRecentFile(string path) => Settings.RecentFiles.Insert(0, path);
    public void RemoveRecentFile(string path) => Settings.RecentFiles.Remove(path);
    public void SetPinned(string path, bool pinned) { }
    public void ClearRecentFiles() => Settings.RecentFiles.Clear();
    public void Save() { }
}

/// <summary>A folder under the system temp directory for one test's files, deleted with it.</summary>
public sealed class TempFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hisui-app-tests", Guid.NewGuid().ToString("N"));

    public TempFolder() => Directory.CreateDirectory(Path);

    public string Write(string name, byte[] bytes)
    {
        var file = System.IO.Path.Combine(Path, name);
        File.WriteAllBytes(file, bytes);
        return file;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { } // a renderer may still hold a handle briefly; the system temp folder is cleaned anyway
        catch (UnauthorizedAccessException) { }
    }
}
