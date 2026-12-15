using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.App.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Hisui.Pdf.App.Services;

/// <summary>Opens documents as tabs of the shell <see cref="MainWindow"/>; each tab has its own
/// <see cref="MainViewModel"/> and document session.</summary>
internal sealed class WindowService : IWindowService
{
    private readonly IServiceProvider _services;

    public WindowService(IServiceProvider services) => _services = services;

    public void OpenWindow(string? filePath = null)
    {
        var window = MainWindow.Active ?? _services.GetRequiredService<MainWindow>();
        if (filePath is null) window.OpenInTab();
        else window.OpenInTabWhenFound(filePath, emptyTabIfMissing: true);
    }

    public void OpenUnsaved(byte[] pdf, string title) =>
        (MainWindow.Active ?? _services.GetRequiredService<MainWindow>()).OpenUnsavedInTab(pdf, title);

    public bool ActivateExisting(string filePath) => MainWindow.ActivateExisting(filePath);
}
