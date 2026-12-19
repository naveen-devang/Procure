using System;
using System.IO;

namespace Procure;

/// <summary>
/// The app's per-user data directory. During the MAUI era this was
/// <c>Microsoft.Maui.Storage.FileSystem.AppDataDirectory</c>, which resolved to the
/// path below. It is hard-coded here so an installed copy keeps finding its existing
/// database, settings and update-state files after the move off MAUI - changing it
/// would look like total data loss to every colleague. See MIGRATION-PLAN.md Risk 1.
/// </summary>
public static class AppPaths
{
    public static string AppData { get; } = Resolve(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetEnvironmentVariable, Utilities.BuildFlavor.IsTestBuild);

    /// <summary>A test build never uses the real data folder (settings, database, update state): it takes
    /// PROCURE_APPDATA_DIR, or a folder of its own when that is not set. Every other build ignores it.</summary>
    internal static string Resolve(string localAppData, Func<string, string?> env, bool testBuild) =>
        !testBuild ? Path.Combine(localAppData, "User Name", "com.companyname.procure", "Data")
        : env("PROCURE_APPDATA_DIR") is { Length: > 0 } dir ? Path.GetFullPath(dir)
        : Path.Combine(localAppData, "ProcureTest", "Data");

    static AppPaths() => Directory.CreateDirectory(AppData);
}
