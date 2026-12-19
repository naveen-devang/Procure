using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Procure.Data;
using Procure.Utilities;

namespace Procure.App.Platform;

/// <summary>
/// After the move to the new installer, removes the old Velopack copy (%LOCALAPPDATA%\Procure) - but only
/// once this copy has read the database, never while the old one is open, and never if the data or the
/// database lives inside it. It runs the old copy's own uninstaller, which takes its files, shortcuts and
/// Installed Apps entry; data, settings and backups live elsewhere and are not touched.
/// </summary>
public static class LegacyInstallCleanup
{
    /// <summary>Why the last attempt left the old copy in place; null once it is gone, or if there was none.</summary>
    public static string? LastFailure { get; private set; }

    public static event EventHandler? Changed;

    private static readonly SemaphoreSlim _once = new(1, 1);

    public static async Task<bool> RunIfDueAsync()
    {
        if (!await _once.WaitAsync(0)) return false;   // already running (startup and a Retry click)
        try
        {
            var root = UpdateInstallRules.LegacyRoot(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), BuildFlavor.IsTestBuild);
            if (!UpdateInstallRules.LegacyCopyPresent(File.Exists, root))
            {
                LastFailure = null;
                return true;
            }

            LastFailure = await TryRemoveAsync(root);
            CrashLog.Write(LastFailure is null ? "LEGACY COPY REMOVED" : "LEGACY COPY NOT REMOVED: " + LastFailure);
            return LastFailure is null;
        }
        catch (Exception ex)
        {
            LastFailure = "something went wrong: " + ex.Message;
            CrashLog.Write("LEGACY COPY NOT REMOVED", ex);
            return false;
        }
        finally
        {
            _once.Release();
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    private static async Task<string?> TryRemoveAsync(string root)
    {
        if (!UpdateInstallRules.MayRemoveLegacy(root, AppPaths.AppData, DatabaseConstants.DatabaseDirectory))
            return "the data or database folder is inside it";

        try
        {
            using var connection = App.Services.GetRequiredService<SqliteDatabase>().CreateConnection();
            await connection.OpenAsync();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM PurchaseRequisition;";
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception ex)
        {
            return "this copy could not read the database (" + ex.Message + ")";
        }

        if (RunsFrom(root)) return "the old copy is still open";

        var updateExe = Path.Combine(root, "Update.exe");
        var start = new ProcessStartInfo(updateExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),   // not inside the folder being removed
        };
        start.ArgumentList.Add("--uninstall");
        start.ArgumentList.Add("--silent");
        using var uninstall = Process.Start(start) ?? throw new InvalidOperationException("the old uninstaller did not start");
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120)))
        {
            try { await uninstall.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { return "the old uninstaller did not finish within 2 minutes"; }
        }

        // The uninstaller clears its own Update.exe a moment after it exits; the app and its entry go first.
        var key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Path.GetFileName(root);
        for (var i = 0; i < 20; i++)
        {
            using var entry = Registry.CurrentUser.OpenSubKey(key);
            if (entry is null && !Directory.Exists(Path.Combine(root, "current"))) return null;
            await Task.Delay(500);
        }
        return $"the old uninstaller finished (code {uninstall.ExitCode}) but left the old copy behind";
    }

    private static bool RunsFrom(string root)
    {
        var prefix = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        var found = false;
        foreach (var p in Process.GetProcessesByName("Procure").Concat(Process.GetProcessesByName("Update")))
        {
            try
            {
                if (!found && p.MainModule?.FileName is { } exe && exe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) found = true;
            }
            catch { /* not ours to read */ }
            finally { p.Dispose(); }   // every handle, not just the ones looked at before a match
        }
        return found;
    }
}
