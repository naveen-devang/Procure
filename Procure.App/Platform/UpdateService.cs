using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetSparkleUpdater;
using NetSparkleUpdater.Configurations;
using NetSparkleUpdater.Enums;
using NetSparkleUpdater.Interfaces;
using NetSparkleUpdater.SignatureVerifiers;
using Procure.Services;
using Procure.Utilities;
using UpdateInfo = Procure.Models.UpdateInfo;

namespace Procure.App.Platform;

/// <summary>
/// Finds, downloads and installs updates with NetSparkle, using none of its own windows: the update list
/// (appcast.xml on the latest GitHub release) and every installer must carry a valid Ed25519 signature.
/// Installing closes the app through its normal close path; NetSparkle's helper then runs the Inno
/// installer, which reopens the app.
/// </summary>
public sealed class UpdateService : IUpdateService
{
    private static readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly ILogger<UpdateService>? _logger;
    private readonly UpdateDownloadCoordinator _download = new();
    private volatile bool _isChecking;

    private SparkleUpdater? _sparkle;
    private AppCastItem? _pendingItem;
    private string? _downloadedPath;

    /// <summary>How this copy was installed; only an installed copy checks for updates.</summary>
    public InstallKind Kind { get; } = UpdateInstallRules.Detect(AppContext.BaseDirectory, File.Exists,
        UpdateInstallRules.InnoRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), BuildFlavor.IsTestBuild));

    public UpdateDownloadStatus DownloadStatus => _download.Status;
    public double DownloadProgress => _download.Progress;
    public string? PendingUpdateTag => _download.VersionTag;
    public UpdateInfo? LastKnownUpdate { get; private set; }
    public bool IsUpdateBusy => _isChecking || _download.IsRunning;

    public event EventHandler? UpdateStateChanged;

    private void RaiseState() => UpdateStateChanged?.Invoke(this, EventArgs.Empty);

    private static readonly Version _assemblyVersion =
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : new Version(1, 0, 0);

    public string CurrentVersionString => Kind == InstallKind.None ? "Dev build" : _assemblyVersion.ToString();

    public Version CurrentVersion => _assemblyVersion;

    public UpdateService(ILogger<UpdateService>? logger = null)
    {
        _logger = logger;
        _download.Changed += (_, _) => RaiseState();
    }

    private static string DownloadsDir =>
        Path.Combine(Path.GetTempPath(), BuildFlavor.IsTestBuild ? "ProcureTest-updates" : "Procure-updates");

    /// <summary>Deletes the helper scripts NetSparkle left in %TEMP% from earlier updates (it never deletes its
    /// own). Only ours (UpdateInstallRules.IsLeftoverInstallHelper), and only once they are a few minutes old,
    /// so the one that started this copy has long finished.</summary>
    public static void CleanUpLeftoverHelpers()
    {
        try
        {
            var downloads = DownloadsDir;
            var cutoff = DateTime.UtcNow.AddMinutes(-5);
            foreach (var file in Directory.EnumerateFiles(Path.GetTempPath(), "*.cmd"))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > 16_384 || info.LastWriteTimeUtc > cutoff) continue;
                    if (!UpdateInstallRules.IsLeftoverInstallHelper(info.Name, File.ReadAllText(file), downloads)) continue;
                    File.Delete(file);
                    CrashLog.Write($"UPDATE: removed a leftover update helper {info.Name}");
                }
                catch { /* in use or gone; the next pass tries again */ }
            }
        }
        catch { /* never worth disturbing the app */ }
    }

    private SparkleUpdater Sparkle()
    {
        if (_sparkle is not null) return _sparkle;

        var (feed, key) = UpdateInstallRules.Feed(BuildFlavor.IsTestBuild, Environment.GetEnvironmentVariable);
        // With no key NetSparkle would look for a key file on disk instead; never let it.
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("This copy of Procure has no update key, so it cannot check for updates.");

        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Procure.exe");
        var downloads = DownloadsDir;
        Directory.CreateDirectory(downloads);

        var sparkle = new SparkleUpdater(feed,
            new Ed25519Checker(SecurityMode.Strict, key, publicKeyFile: null, readFileBeingVerifiedInChunks: true), exe)
        {
            UIFactory = null,
            // Kept in memory: no registry keys, and Procure's own scheduler decides when to check.
            Configuration = new FixedVersionConfiguration(exe, _assemblyVersion.ToString()),
            RelaunchAfterUpdate = false,   // the installer reopens the app once it has finished
            CustomInstallerArguments = "/SILENT /SP- /NORESTART /PROCUREUPDATE=1",
            TmpDownloadFilePath = downloads,
            CheckServerFileName = false,   // name the download after the link, which is the installer's name
            LogWriter = BuildFlavor.IsTestBuild ? new CrashLogWriter() : new LogWriter(LogWriterOutputMode.None),
        };
        sparkle.CloseApplicationAsync += CloseForInstallAsync;
        return _sparkle = sparkle;
    }

    public async Task<UpdateInfo> CheckForUpdatesAsync(string repoOwnerAndName)
    {
        var result = new UpdateInfo { CurrentVersionString = CurrentVersionString, IsUpdateAvailable = false };

        if (Kind == InstallKind.None)
        {
            _logger?.LogInformation("Not an installed copy - skipping the update check.");
            return result;
        }

        _download.ClearFailure();   // a fresh check reports its own result, not the last failed download
        _isChecking = true;
        RaiseState();
        try
        {
            var sparkle = Sparkle();

            // GitHub is sometimes slow or down; give up after UpdateCheckMessages.Timeout rather than leave
            // Settings on "Checking..." - the abandoned request finishes (or fails) unobserved.
            var check = sparkle.CheckForUpdatesQuietly();
            if (await Task.WhenAny(check, Task.Delay(UpdateCheckMessages.Timeout)) != check)
            {
                _ = check.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw new TimeoutException("Update check timed out.");
            }
            var info = await check;

            var status = info.Status switch
            {
                UpdateStatus.UpdateAvailable => NetSparkleStatus.UpdateAvailable,
                UpdateStatus.UpdateNotAvailable => NetSparkleStatus.UpdateNotAvailable,
                UpdateStatus.UserSkipped => NetSparkleStatus.UserSkipped,
                _ => NetSparkleStatus.CouldNotDetermine,
            };
            var missing = status == NetSparkleStatus.CouldNotDetermine && await FeedIsMissingAsync(sparkle.AppCastUrl);
            switch (UpdateFeedResult.Classify(status, missing))
            {
                case FeedOutcome.Failed:
                    throw new InvalidOperationException("The update list could not be read, or its signature did not check out.");
                case FeedOutcome.UpToDate:
                    return result;
            }

            var item = info.Updates
                .Where(i => !string.IsNullOrWhiteSpace(i.DownloadLink) && ParseVersion(i.Version) is { } iv && iv > CurrentVersion)
                .MaxBy(i => ParseVersion(i.Version));
            if (item is null) return result;

            var version = ParseVersion(item.Version)!;
            _pendingItem = item;
            result.Version = version;
            result.LatestVersionString = version.ToString();
            result.TagName = $"v{version}";
            result.Title = result.TagName;
            result.ReleaseUrl = $"https://github.com/{repoOwnerAndName.Trim().Trim('/')}/releases/tag/{result.TagName}";
            result.DownloadUrl = item.DownloadLink!;
            result.AssetName = Path.GetFileName(new Uri(item.DownloadLink!).LocalPath);
            result.SizeBytes = item.UpdateSize;
            result.PublishedAt = item.PublicationDate == default ? null : item.PublicationDate;
            result.ReleaseNotes = await GetReleaseNotesForVersionAsync(repoOwnerAndName, result.TagName) ?? item.Description ?? string.Empty;
            result.IsUpdateAvailable = true;

            LastKnownUpdate = result;
            return result;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Update check failed");
            throw;
        }
        finally
        {
            _isChecking = false;
            RaiseState();
        }
    }

    /// <summary>"2.6.0", "2.6.0-beta" or "2.6.0.0" → 2.6.0.</summary>
    private static Version? ParseVersion(string? text) =>
        Version.TryParse((text ?? "").Split('-', '+')[0], out var v) ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : null;

    /// <summary>True when the update list itself is not published (404) - the normal state while the newest
    /// release is the one-time move release - as opposed to the network or GitHub being down.</summary>
    private static async Task<bool> FeedIsMissingAsync(string url)
    {
        try
        {
            using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            return response.StatusCode == HttpStatusCode.NotFound;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> DownloadUpdateAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (_pendingItem is not { } item || _sparkle is not { } sparkle)
            throw new InvalidOperationException("No pending update to download - call CheckForUpdatesAsync first.");

        var tag = string.IsNullOrWhiteSpace(update.TagName) ? $"v{item.Version}" : update.TagName;
        await _download.RunAsync(tag, async (coordProgress, token) =>
        {
            ClearOldInstallers(sparkle.TmpDownloadFilePath, update.AssetName);

            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnProgress(object s, AppCastItem i, NetSparkleUpdater.Events.ItemDownloadProgressEventArgs e)
            {
                var f = e.ProgressPercentage / 100.0;
                coordProgress.Report(f);
                progress?.Report(f);
            }
            void OnFinished(AppCastItem i, string path) => done.TrySetResult(path);
            // NetSparkle reports a file whose signature did not check out as a NetSparkleException (network
            // failures keep their own types); say so in a type the page can word plainly.
            void OnError(AppCastItem i, string? path, Exception e) => done.TrySetException(e is NetSparkleException
                ? new InvalidDataException("The downloaded installer's signature did not check out.", e)
                : e);
            void OnCanceled(AppCastItem i, string path) => done.TrySetCanceled();

            sparkle.DownloadMadeProgress += OnProgress;
            sparkle.DownloadFinished += OnFinished;
            sparkle.DownloadHadError += OnError;
            sparkle.DownloadCanceled += OnCanceled;
            using var cancel = token.Register(() => { sparkle.CancelFileDownload(); done.TrySetCanceled(); });
            var sw = Stopwatch.StartNew();
            try
            {
                await sparkle.InitAndBeginDownload(item);
                _downloadedPath = await done.Task;   // only a file whose signature checked out gets here
            }
            finally
            {
                sparkle.DownloadMadeProgress -= OnProgress;
                sparkle.DownloadFinished -= OnFinished;
                sparkle.DownloadHadError -= OnError;
                sparkle.DownloadCanceled -= OnCanceled;
            }
            try { CrashLog.Write($"UPDATE DOWNLOAD {tag}: ~{update.SizeBytes / 1048576.0:F1} MB, took {sw.Elapsed.TotalSeconds:F1}s"); }
            catch { /* logging must never break the update */ }
        }, ct).ConfigureAwait(false);

        progress?.Report(1.0);
        return _downloadedPath ?? throw new InvalidOperationException("The update download did not finish.");
    }

    /// <summary>Each update is a full installer of about 100 MB; keep only the one being fetched.</summary>
    private static void ClearOldInstallers(string? dir, string keep)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            if (string.Equals(Path.GetFileName(file), keep, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(file); } catch { /* in use or gone - the next download tries again */ }
        }
    }

    public async Task<bool> InstallAsync()
    {
        if (_pendingItem is not { } item || _sparkle is not { } sparkle || _downloadedPath is not { } installerPath)
        {
            _logger?.LogError("InstallAsync called with nothing downloaded.");
            return false;
        }
        if (!File.Exists(installerPath))
        {
            // Cleared from %TEMP% since it downloaded (Disk Clean-up, say). Forget it, so Settings offers the
            // download again instead of an "Install" that can never work.
            CrashLog.Write("UPDATE INSTALL NOT STARTED: the downloaded installer is gone");
            _downloadedPath = null;
            _download.Reset();
            return false;
        }

        var failed = false;
        bool OnFailed(InstallUpdateFailureReason reason, string? path)
        {
            failed = true;
            CrashLog.Write($"UPDATE INSTALL NOT STARTED: {reason}");
            return true;
        }

        try
        {
            // The one-time move from the old installer: take a checked copy of the database first, and
            // don't go on without one.
            if (Kind == InstallKind.Velopack)
            {
                var copy = await App.Services.GetRequiredService<Procure.Data.SqliteDatabase>().BackupCopyAsync("pre-move");
                CrashLog.Write($"UPDATE MOVE: database copy {Path.GetFileName(copy)} checked");
            }

            UpdateStateStore.SetPendingApplyVersion(ParseVersion(item.Version)?.ToString() ?? item.Version);
            sparkle.InstallUpdateFailed += OnFailed;
            CrashLog.Write($"UPDATE INSTALL {item.Version}: handing over to the installer");
            // Checks the installer's signature again, starts the helper that waits for this process to exit
            // and then runs it, and asks the app to close (CloseForInstallAsync).
            await sparkle.InstallUpdate(item, installerPath);
        }
        catch (Exception ex)
        {
            CrashLog.Write("UPDATE INSTALL failed", ex);
            failed = true;
        }
        finally
        {
            sparkle.InstallUpdateFailed -= OnFailed;
        }

        if (failed) UpdateStateStore.SetPendingApplyVersion(null);   // nothing was handed over
        return !failed;
    }

    /// <summary>NetSparkle's helper waits up to 90 s for this process to exit before it gives up on the
    /// installer, so this closes the window the normal way (finishing any delete still in its Undo window)
    /// and ends the app.</summary>
    private Task CloseForInstallAsync()
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        App.UiQueue.TryEnqueue(async () =>
        {
            try
            {
                if (App.Services.GetRequiredService<ShellContext>().Window is MainWindow main)
                    await main.CloseForUpdateAsync();
                Microsoft.UI.Xaml.Application.Current.Exit();
            }
            catch (Exception ex)
            {
                CrashLog.Write("UPDATE: closing for the installer failed", ex);
                Microsoft.UI.Xaml.Application.Current.Exit();
            }
            closed.TrySetResult();
        });
        return closed.Task;
    }

    public async Task<string?> GetReleaseNotesForVersionAsync(string repoOwnerAndName, string version)
    {
        if (string.IsNullOrWhiteSpace(repoOwnerAndName) || string.IsNullOrWhiteSpace(version))
            return null;

        var tag = version.StartsWith('v') ? version : $"v{version}";
        var url = $"https://api.github.com/repos/{repoOwnerAndName.Trim().Trim('/')}/releases/tags/{tag}";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Procure-App", version.TrimStart('v')));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.v3+json"));

            using var response = await _httpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() : null;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to fetch release notes for {Version}", version);
            return null;
        }
    }

    public Task OpenReleaseInBrowserAsync(string releaseUrl)
    {
        if (string.IsNullOrWhiteSpace(releaseUrl)) return Task.CompletedTask;
        try
        {
            Process.Start(new ProcessStartInfo(releaseUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to open release URL in browser: {Url}", releaseUrl);
        }
        return Task.CompletedTask;
    }

    /// <summary>NetSparkle's settings kept in memory, with the version Procure reports for itself rather than
    /// the exe's product-version text (which the build may decorate with a commit id).</summary>
    private sealed class FixedVersionConfiguration : DefaultConfiguration
    {
        public FixedVersionConfiguration(string exe, string version)
            : base(new NetSparkleUpdater.AssemblyAccessors.AssemblyDiagnosticsAccessor(exe)) => InstalledVersion = version;
    }

    /// <summary>Test builds only: NetSparkle's steps go to crash.log, for the rehearsal.</summary>
    private sealed class CrashLogWriter : LogWriter
    {
        public override void PrintMessage(string message, params object[]? arguments)
        {
            try { CrashLog.Write("NetSparkle: " + (arguments is { Length: > 0 } ? string.Format(message, arguments) : message)); }
            catch { /* never break an update over a log line */ }
        }
    }
}
