using System;
using System.Threading;
using System.Threading.Tasks;
using Procure.Models;
using Procure.Utilities;

namespace Procure.Services
{
    public interface IUpdateService
    {
        string CurrentVersionString { get; }
        Version CurrentVersion { get; }
        Task<UpdateInfo> CheckForUpdatesAsync(string repoOwnerAndName);
        Task<string> DownloadUpdateAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken ct = default);
        /// <summary>Hands the downloaded installer over and closes the app; false if nothing was handed over
        /// (no download, a bad signature, or the database copy before the move failed).</summary>
        Task<bool> InstallAsync();
        Task OpenReleaseInBrowserAsync(string releaseUrl);

        // Shared download state - one owner, so the startup auto-download and the Settings button
        // can't run two downloads at once, and Settings can show a background download live.
        UpdateDownloadStatus DownloadStatus { get; }
        double DownloadProgress { get; }
        string? PendingUpdateTag { get; }
        UpdateInfo? LastKnownUpdate { get; }
        bool IsUpdateBusy { get; }
        event EventHandler? UpdateStateChanged;

        // The notes for any version (the check above only knows the latest) - for the one-time
        // "What's New" prompt shown right after an update lands.
        Task<string?> GetReleaseNotesForVersionAsync(string repoOwnerAndName, string version);
    }
}
