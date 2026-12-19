using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Procure.Abstractions;
using Procure.App.Platform;
using Procure.Services;
using Procure.Utilities;

namespace Procure.App;

// Background updates, as in the MAUI app (App.xaml.cs / AppShell there): no prompt, no popup. Checks at
// launch and then at least every 24h while open; a found update downloads immediately, and the only thing
// anyone sees is the sidebar's "Update ready" card once there is something to restart into.
public sealed partial class MainWindow
{
    private bool _updateReady;

    private void StartUpdateWork()
    {
        _ = CheckForUpdatesInBackgroundAsync();
        _ = ShowWhatsNewIfJustUpdatedAsync();
        _ = ReportFailedUpdateAsync();
    }

    // The last launch handed over to the updater for version X. If we are still older than X the swap
    // did not happen (it is silent, so nobody was told): say so once and offer a retry or the installer.
    private async Task ReportFailedUpdateAsync()
    {
        try
        {
            var target = UpdateStateStore.GetPendingApplyVersion();
            if (string.IsNullOrEmpty(target)) return;

            var updates = App.Services.GetRequiredService<IUpdateService>();
            if (updates.CurrentVersionString == "Dev build"
                || (Version.TryParse(target.Split('-')[0], out var want) && updates.CurrentVersion >= want))
            {
                UpdateStateStore.SetPendingApplyVersion(null);   // it installed
                return;
            }

            CrashLog.Write($"UPDATE FAILED: still on {updates.CurrentVersionString}, wanted {target}");
            await Task.Delay(4000);   // after the first screen and the background check
            var dialogs = App.Services.GetRequiredService<IDialogService>();
            // Waits behind any other open dialog (the dialog service shows one at a time). The marker is
            // cleared only once this has been seen - clearing it first lost the message for good.
            var choice = await dialogs.DisplayActionSheetAsync(
                $"The update to v{target} did not install",
                "Not now", null, "Try again", "Download the installer");
            UpdateStateStore.SetPendingApplyVersion(null);   // announced

            if (choice == "Try again")
            {
                var update = await updates.CheckForUpdatesAsync(AppConstants.GitHubRepository);
                if (update.IsUpdateAvailable)
                {
                    await updates.DownloadUpdateAsync(update);
                    // "Try again" is the go-ahead: install straight away, as the sidebar's Restart does.
                    if (updates.DownloadStatus == UpdateDownloadStatus.Done)
                        DispatcherQueue.TryEnqueue(() => _ = InstallUpdateNowAsync());
                }
            }
            else if (choice == "Download the installer")
            {
                await updates.OpenReleaseInBrowserAsync(
                    updates.LastKnownUpdate?.ReleaseUrl ?? $"https://github.com/{AppConstants.GitHubRepository}/releases/latest");
            }
        }
        catch
        {
            // A courtesy message; never worth disturbing startup.
        }
    }

    /// <summary>After the move to the new installer: once the board has loaded, remove the old copy.</summary>
    private async Task RemoveOldCopyAfterAsync(Task boardLoad)
    {
        try
        {
            await boardLoad;
            if (App.Services.GetRequiredService<IUpdateService>() is UpdateService { Kind: InstallKind.Inno })
            {
                LegacyInstallCleanup.Changed += (_, _) => DispatcherQueue.TryEnqueue(RefreshUpdateReadyVisibility);
                await LegacyInstallCleanup.RunIfDueAsync();
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write("Removing the old copy failed", ex);
        }
    }

    private async Task CheckForUpdatesInBackgroundAsync()
    {
        await Task.Delay(3000);   // let the first screen settle
        var isFirstCheck = true;
        var updates = App.Services.GetRequiredService<IUpdateService>();

        while (true)
        {
            try
            {
                // Read each cycle, so turning the setting off in Settings stops the daily checks too.
                if (_settings.AutoCheckUpdatesOnStartup
                    && (isFirstCheck || UpdateCheckScheduler.ShouldCheckNow(UpdateStateStore.GetLastUpdateCheckUtc(), DateTime.UtcNow)))
                {
                    var update = await updates.CheckForUpdatesAsync(AppConstants.GitHubRepository);
                    UpdateStateStore.SetLastUpdateCheckUtc(DateTime.UtcNow);
                    if (update.IsUpdateAvailable)
                    {
                        // UpdateService dedupes this against a Settings "Download & Install" click.
                        await updates.DownloadUpdateAsync(update);
                        if (updates.DownloadStatus == UpdateDownloadStatus.Done)
                            DispatcherQueue.TryEnqueue(() => ShowUpdateReady(update.TagName));
                    }
                }
            }
            catch
            {
                // Silent: the next cycle tries again, and nobody asked to see a failed check.
            }
            isFirstCheck = false;
            UpdateService.CleanUpLeftoverHelpers();
            // Woken hourly; ShouldCheckNow holds it to one real check a day (survives sleep/resume better
            // than a single 24h delay).
            await Task.Delay(TimeSpan.FromHours(1));
        }
    }

    private async Task ShowWhatsNewIfJustUpdatedAsync()
    {
        try
        {
            var updates = App.Services.GetRequiredService<IUpdateService>();
            var current = updates.CurrentVersionString;

            // A dev build reports "Dev build" as its version, which never matches what was last
            // shown - so every F5 popped a "What's New in vDev build" box over the app.
            if (current == "Dev build") return;

            var lastShown = UpdateStateStore.GetLastWhatsNewVersionShown();
            if (string.IsNullOrEmpty(lastShown))
            {
                // First run with the marker: nothing to announce, start tracking from here.
                UpdateStateStore.SetLastWhatsNewVersionShown(current);
                return;
            }
            if (lastShown == current) return;

            // Written before the network call, so a slow or failed fetch can't make it show every launch.
            UpdateStateStore.SetLastWhatsNewVersionShown(current);
            var notes = await updates.GetReleaseNotesForVersionAsync(AppConstants.GitHubRepository, current);

            await Task.Delay(1500);   // the dialog needs the window's content to be up
            var dialogs = App.Services.GetRequiredService<IDialogService>();
            DispatcherQueue.TryEnqueue(() => _ = string.IsNullOrWhiteSpace(notes) || dialogs is not WinUiDialogService winUi
                ? dialogs.DisplayAlertAsync($"What's New in v{current}", "Procure has been updated. Check Settings for release details.", "OK")
                : winUi.ShowReleaseNotesAsync($"What's New in v{current}", notes, "OK"));
        }
        catch
        {
            // A nice-to-have; never worth disturbing startup.
        }
    }

    private void ShowUpdateReady(string versionTag)
    {
        _updateReady = true;
        if (!_updateInstalling) UpdateReadyText.Text = ReadyText(versionTag);
        RefreshUpdateReadyVisibility();
    }

    private static string ReadyText(string? versionTag) => string.IsNullOrWhiteSpace(versionTag)
        ? "Downloaded in the background. Restart to apply."
        : $"{versionTag} downloaded in the background. Restart to apply.";

    // Card when the sidebar is open, dot on Settings when it is collapsed to icons.
    // The dot also stands, open or collapsed, while the old copy could not be removed (Settings says why).
    private void RefreshUpdateReadyVisibility()
    {
        var updateDot = _updateReady && !Nav.IsPaneOpen;
        var oldCopy = LegacyInstallCleanup.LastFailure is not null;
        UpdateReadyCard.Visibility = _updateReady && Nav.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed;
        UpdateReadyDot.Visibility = updateDot || oldCopy ? Visibility.Visible : Visibility.Collapsed;
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(UpdateReadyDot, updateDot
            ? "Update ready - expand the sidebar to restart"
            : "The old copy of Procure could not be removed - see Settings");
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        _updateReady = false;
        RefreshUpdateReadyVisibility();
    }

    private void UpdateRestart_Click(object sender, RoutedEventArgs e) => _ = InstallUpdateNowAsync();

    private bool _updateInstalling;

    /// <summary>Installs the downloaded update: the app closes the normal way and the installer shows its own
    /// progress, then reopens the app. The one way in, for the sidebar's Restart, Settings' "Install and
    /// restart" and the "did not install - Try again" message, so two clicks never start two handovers.
    /// Returns false, having said why, when nothing was handed over.</summary>
    public async Task<bool> InstallUpdateNowAsync()
    {
        if (_updateInstalling) return true;   // already handing over
        _updateInstalling = true;
        UpdateReadyText.Text = "Installing... the app will close and reopen by itself.";
        UpdateRestartButton.IsEnabled = UpdateLaterButton.IsEnabled = false;

        var updates = App.Services.GetRequiredService<IUpdateService>();
        if (await updates.InstallAsync()) return true;   // the app is closing

        _updateInstalling = false;
        UpdateRestartButton.IsEnabled = UpdateLaterButton.IsEnabled = true;
        var gone = updates.DownloadStatus != UpdateDownloadStatus.Done;
        _updateReady = !gone;
        UpdateReadyText.Text = ReadyText(updates.PendingUpdateTag ?? updates.LastKnownUpdate?.TagName);
        RefreshUpdateReadyVisibility();
        await App.Services.GetRequiredService<IDialogService>().DisplayAlertAsync("The update was not installed",
            gone
                ? "The downloaded update is no longer there. Check for updates in Settings to download it again. Your work is untouched."
                : "The update could not be started. Your work is untouched. Try again, or download the installer from the release page in Settings.",
            "OK");
        return false;
    }
}
