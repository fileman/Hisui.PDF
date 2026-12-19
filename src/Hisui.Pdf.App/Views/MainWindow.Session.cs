using Avalonia.Controls;
using Avalonia.Threading;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// Session restore: the open tabs (their file, page and zoom, and which one is in front) are kept in the settings while
/// the app runs, and a start with no file reopens them (<see cref="AppSettings.RestoreSession"/>, on by default).
/// The list follows the tabs with a short delay, so a crash or a kill loses little; closing the last window keeps the
/// tabs it had. Documents with no file and files that needed a password are never in it. Unsaved work is not its
/// business: that is the recovery copies' (<see cref="OfferRecoveryAsync"/>), which it never reads or deletes.
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan SessionSaveDelay = TimeSpan.FromSeconds(2);

    // The app is closing: the list as it was when the last window was asked to close stays, whatever the tabs do
    // while they go away.
    private static bool _sessionFrozen;
    // Tabs of the last session are still being reopened: the stored list is the complete one until they are.
    private static bool _sessionRestoring;

    private DispatcherTimer? _sessionTimer;
    private Task _sessionRestore = Task.CompletedTask;

    /// <summary>The tabs changed (opened, closed, another in front, another page or zoom): store them once things are
    /// quiet for <see cref="SessionSaveDelay"/>.</summary>
    private void ScheduleSessionSave()
    {
        if (_sessionFrozen || _windowClosed) return;
        if (_sessionTimer is null)
        {
            _sessionTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = SessionSaveDelay };
            _sessionTimer.Tick += (_, _) =>
            {
                _sessionTimer.Stop();
                SaveSession();
            };
        }
        _sessionTimer.Stop(); // restart: one write after a run of changes (scrolling through pages)
        _sessionTimer.Start();
    }

    /// <summary>Stores the tabs of every window, in order, and where each recent file is now. With the preference off
    /// the stored list is emptied. Nothing while the last session is still being reopened or the app is closing.</summary>
    public void SaveSession()
    {
        if (_sessionFrozen || _sessionRestoring) return;
        var service = _services.GetRequiredService<ISettingsService>();
        var settings = service.Settings;
        var tabs = new List<SessionTab>();
        var selected = 0;
        var front = Active;
        foreach (var window in Open)
            foreach (var item in window.Tabs.Items.OfType<TabItem>())
            {
                if (ViewOf(item)?.DataContext is not MainViewModel vm) continue;
                if (!settings.RestoreSession)
                {
                    vm.RememberPosition(); // the recent files' positions are kept either way
                    continue;
                }
                if (vm.CaptureSessionTab() is not { } tab) continue;
                if (ReferenceEquals(window, front) && ReferenceEquals(item, window.Tabs.SelectedItem)) selected = tabs.Count;
                tabs.Add(tab);
            }
        settings.SessionTabs = tabs;
        settings.SessionSelectedTab = selected;
        service.Save();
    }

    /// <summary>This window is about to close for good: when it is the last one, its tabs are the session to restore.</summary>
    private void KeepSessionIfLastWindow()
    {
        if (Open.Count(w => !w._windowClosed) > 1) return;
        KeepSessionForExit();
    }

    /// <summary>Stores the tabs as they are and stops following them: the app is closing.</summary>
    private void KeepSessionForExit()
    {
        _sessionTimer?.Stop();
        SaveSession();
        _sessionFrozen = true;
    }

    /// <summary>This window closed while the app goes on (or its last tab was closed): the session is what is left.</summary>
    private void OnClosedSession()
    {
        _sessionTimer?.Stop();
        SaveSession();
    }

    /// <summary>
    /// Reopens the tabs of the last session (a start with no file to open): each file that still exists, in order, at
    /// its page and zoom, with the same tab in front. A file that is gone is skipped without a word, and one that does
    /// not open (unreadable, or now protected by a password, which is never asked for here) leaves no tab behind.
    /// Does nothing with the preference off. Never throws.
    /// </summary>
    public void RestoreSession()
    {
        var settings = _services.GetRequiredService<ISettingsService>().Settings;
        if (!settings.RestoreSession || settings.SessionTabs.Count == 0) return;
        var wanted = settings.SessionTabs.ToList();
        var selected = settings.SessionSelectedTab;
        // Checked off the UI thread, all at once (a dead share takes the SMB timeout to answer); opened in order.
        var checks = wanted.Select(t => FileProbe.Shared.ExistsAsync(t.Path)).ToList();
        _sessionRestoring = true;
        var previous = _pendingOpens;
        var claim = ClaimAsync();
        _pendingOpens = claim;
        _sessionRestore = FinishAsync();

        async Task<List<(TabItem Tab, MainViewModel Vm, Task Load)>> ClaimAsync()
        {
            await previous;
            var opened = new List<(TabItem Tab, MainViewModel Vm, Task Load)>();
            try
            {
                TabItem? front = null;
                for (var i = 0; i < wanted.Count; i++)
                {
                    var path = wanted[i].Path;
                    if (!await checks[i] || _windowClosed) continue;
                    if (opened.Any(o => o.Vm.IsShowingFile(path))) continue;
                    var view = ClaimEmptyTab();
                    if (view.DataContext is not MainViewModel vm
                        || Tabs.Items.OfType<TabItem>().FirstOrDefault(t => ReferenceEquals(ViewOf(t), view)) is not { } tab) continue;
                    var load = vm.OpenPathAsync(path, new ReadingPosition(wanted[i].Page, wanted[i].Zoom), fromSession: true);
                    opened.Add((tab, vm, load));
                    if (i == selected) front = tab;
                }
                if ((front ?? opened.FirstOrDefault().Tab) is { } show) Tabs.SelectedItem = show;
            }
            catch (Exception ex)
            {
                _services.GetService<ILogger<MainWindow>>()?.LogError(ex, "Restoring the last session failed");
            }
            return opened;
        }

        async Task FinishAsync()
        {
            try
            {
                var opened = await claim;
                try { await Task.WhenAll(opened.Select(o => o.Load)); }
                catch (Exception ex)
                {
                    _services.GetService<ILogger<MainWindow>>()?.LogError(ex, "Reopening a tab of the last session failed");
                }
                if (_windowClosed) return;
                foreach (var (tab, vm, _) in opened)
                {
                    // Did not open: no empty tab in its place (the last tab stays, as the empty start).
                    if (vm.IsDocumentLoaded || vm.IsBusy || !Tabs.Items.Contains(tab) || Tabs.ItemCount < 2) continue;
                    Tabs.Items.Remove(tab);
                    RetireTab(tab);
                }
            }
            finally
            {
                _sessionRestoring = false;
                ScheduleSessionSave();
            }
        }
    }

    /// <summary>The tab a recovered copy opens in: the one showing its original file untouched (the session just
    /// reopened it; the copy is that document with the unsaved work), else an empty one.</summary>
    private DocumentView RecoveryTabFor(string? original)
    {
        if (original is not null)
            foreach (var item in Tabs.Items.OfType<TabItem>())
                if (ViewOf(item) is { DataContext: MainViewModel { IsBusy: false, HasUnsavedChanges: false } vm } view
                    && vm.IsShowingFile(original))
                {
                    Tabs.SelectedItem = item;
                    _claimed.Add(view);
                    return view;
                }
        return ClaimEmptyTab();
    }
}
