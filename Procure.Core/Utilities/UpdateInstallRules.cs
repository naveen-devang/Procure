using System;
using System.IO;

namespace Procure.Utilities
{
    /// <summary>How this copy of Procure was installed. Only an installed copy may update itself.</summary>
    public enum InstallKind { None, Inno, Velopack }

    /// <summary>Where updates are listed, and the key every update list and installer must be signed with.</summary>
    public static class UpdateFeed
    {
        public const string Url = "https://github.com/naveen-devang/Procure/releases/latest/download/appcast.xml";

        /// <summary>Ed25519 public key (base64). Empty until the owner creates the signing key; while empty no
        /// update is ever trusted, and the release workflow refuses to build.</summary>
        public const string PublicKey = "xJh/EjdoqmICtfNWc1rRvX0rMcFlEqL3tdH8ZB3kblM=";
    }

    /// <summary>
    /// The decisions around updating, kept free of files, registry and network so they can be checked:
    /// which copies may update, which feed and key they trust, and when the old Velopack copy may go.
    /// </summary>
    public static class UpdateInstallRules
    {
        public static InstallKind Detect(string exeDir, Func<string, bool> fileExists, string innoRoot)
        {
            var dir = Norm(exeDir);
            if (dir.Equals(Norm(innoRoot), StringComparison.OrdinalIgnoreCase) && fileExists(Path.Combine(dir, "unins000.exe")))
                return InstallKind.Inno;
            if (Path.GetFileName(dir).Equals("current", StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(dir) is { } root && fileExists(Path.Combine(root, "Update.exe")))
                return InstallKind.Velopack;
            return InstallKind.None;
        }

        public static string InnoRoot(string localAppData, bool testBuild) =>
            Path.Combine(localAppData, "Programs", testBuild ? "ProcureTest" : "Procure");

        /// <summary>A test build may point at a local feed and test key, but only with both set; a release
        /// build always uses the real ones.</summary>
        public static (string FeedUrl, string PublicKey) Feed(bool testBuild, Func<string, string?> env)
        {
            if (testBuild && env("PROCURE_UPDATE_FEED") is { Length: > 0 } feed && env("PROCURE_UPDATE_PUBKEY") is { Length: > 0 } key)
                return (feed, key);
            return (UpdateFeed.Url, UpdateFeed.PublicKey);
        }

        /// <summary>The old copy is removed only when neither the settings nor the database live inside it.</summary>
        public static bool MayRemoveLegacy(string legacyRoot, string dataDir, string dbDir) =>
            !Inside(dataDir, legacyRoot) && !Inside(dbDir, legacyRoot);

        /// <summary>Where the old Velopack copy lives (a rehearsal build's is ProcureMoveTest).</summary>
        public static string LegacyRoot(string localAppData, bool testBuild) =>
            Path.Combine(localAppData, testBuild ? "ProcureMoveTest" : "Procure");

        /// <summary>An old copy is there to remove only if both its updater and its app are.</summary>
        public static bool LegacyCopyPresent(Func<string, bool> fileExists, string legacyRoot) =>
            fileExists(Path.Combine(legacyRoot, "Update.exe")) && fileExists(Path.Combine(legacyRoot, "current", "Procure.exe"));

        /// <summary>What Setup passes to the copy it starts once it has finished.</summary>
        public const string AfterSetupArg = "--after-setup";

        /// <summary>While Setup (or the uninstaller) is running, a copy started from a shortcut must not run on
        /// files that are being replaced: it leaves. The copy Setup itself starts at the end is let through.</summary>
        public static bool StandDownForSetup(bool setupRunning, string[] args) =>
            setupRunning && Array.FindIndex(args, a => string.Equals(a, AfterSetupArg, StringComparison.OrdinalIgnoreCase)) < 0;

        /// <summary>NetSparkle hands each update to a &lt;guid&gt;.cmd it writes in %TEMP% and never deletes. One is
        /// ours only if it is named that way and runs an installer from our download folder as an update.</summary>
        public static bool IsLeftoverInstallHelper(string fileName, string content, string downloadsDir) =>
            string.Equals(Path.GetExtension(fileName), ".cmd", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(Path.GetFileNameWithoutExtension(fileName), "D", out _)
            && content.Contains("/PROCUREUPDATE=1", StringComparison.OrdinalIgnoreCase)
            && content.Contains(Norm(downloadsDir) + "\\", StringComparison.OrdinalIgnoreCase);

        private static bool Inside(string path, string root)
        {
            var p = Norm(path);
            var r = Norm(root);
            return p.Equals(r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static string Norm(string path) => Path.GetFullPath(path).TrimEnd('\\', '/');
    }
}
