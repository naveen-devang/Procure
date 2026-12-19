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
        public const string PublicKey = "";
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

        private static bool Inside(string path, string root)
        {
            var p = Norm(path);
            var r = Norm(root);
            return p.Equals(r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static string Norm(string path) => Path.GetFullPath(path).TrimEnd('\\', '/');
    }
}
