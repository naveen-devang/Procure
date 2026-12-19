using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Procure.Utilities
{
    /// <summary>
    /// Guards <see cref="UpdateInstallRules"/>: which copies may update, which feed and key they trust,
    /// and when the old Velopack copy may be removed. Pure - no files, registry or network.
    /// Run by launching a Debug build with PROCURE_SELFCHECK=1.
    /// </summary>
    internal static class UpdateInstallRulesSelfCheck
    {
        public static void Run()
        {
            try
            {
                InstallKindDetect();
                FeedSelection();
                LegacyRemovalGuard();
                TestBuildSwitch();
                SetupStandDown();
                LeftoverHelpers();
                Debug.WriteLine("UPDATE INSTALL RULES SELF-CHECKS PASSED");
                CrashLog.Write("UPDATE INSTALL RULES SELF-CHECKS PASSED");
            }
            catch (Exception ex)
            {
                CrashLog.Write("UPDATE INSTALL RULES SELF-CHECKS FAILED", ex);
                throw;
            }
        }

        private static void Check(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException("Update install rules: " + what);
        }

        private static Func<string, bool> Files(params string[] present)
        {
            var set = new HashSet<string>(present, StringComparer.OrdinalIgnoreCase);
            return set.Contains;
        }

        private static void InstallKindDetect()
        {
            const string inno = @"C:\U\AppData\Local\Programs\Procure";
            Check(UpdateInstallRules.Detect(inno, Files(inno + @"\unins000.exe"), inno) == InstallKind.Inno,
                "the Inno folder with its uninstaller is an Inno install");
            Check(UpdateInstallRules.Detect(inno, Files(), inno) == InstallKind.None,
                "the Inno folder without unins000.exe is not an install");
            Check(UpdateInstallRules.Detect(@"C:\U\AppData\Local\Programs\procure\", Files(inno + @"\unins000.exe"), inno) == InstallKind.Inno,
                "case and a trailing slash do not matter");
            Check(UpdateInstallRules.Detect(@"C:\U\AppData\Local\Procure\current", Files(@"C:\U\AppData\Local\Procure\Update.exe"), inno) == InstallKind.Velopack,
                "current\\ beside Update.exe is a Velopack install");
            Check(UpdateInstallRules.Detect(@"C:\U\AppData\Local\Procure\current", Files(), inno) == InstallKind.None,
                "current\\ without Update.exe is not an install");
            Check(UpdateInstallRules.Detect(@"E:\Procure\Procure\Procure.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64", Files(inno + @"\unins000.exe"), inno) == InstallKind.None,
                "a build folder is never an install");
            Check(UpdateInstallRules.InnoRoot(@"C:\U\AppData\Local", testBuild: false) == inno, "the real install folder");
            Check(UpdateInstallRules.InnoRoot(@"C:\U\AppData\Local", testBuild: true) == @"C:\U\AppData\Local\Programs\ProcureTest", "the test install folder");
        }

        private static void FeedSelection()
        {
            Func<string, string?> both = n => n switch
            {
                "PROCURE_UPDATE_FEED" => "http://localhost:8765/appcast.xml",
                "PROCURE_UPDATE_PUBKEY" => "TESTKEY",
                _ => null,
            };
            Func<string, string?> feedOnly = n => n == "PROCURE_UPDATE_FEED" ? "http://localhost:8765/appcast.xml" : null;

            Check(UpdateInstallRules.Feed(testBuild: false, both) == (UpdateFeed.Url, UpdateFeed.PublicKey),
                "a release build ignores the test feed and key");
            Check(UpdateInstallRules.Feed(testBuild: true, both) == ("http://localhost:8765/appcast.xml", "TESTKEY"),
                "a test build uses the test feed and key when both are set");
            Check(UpdateInstallRules.Feed(testBuild: true, feedOnly) == (UpdateFeed.Url, UpdateFeed.PublicKey),
                "a test build with only a feed set keeps the real feed and key");
            Check(UpdateFeed.Url == "https://github.com/naveen-devang/Procure/releases/latest/download/appcast.xml",
                "the real feed is the latest release's appcast.xml");
        }

        /// <summary>Only a build made with -p:ProcureTestBuild=true may move its data folder; this build is not one.</summary>
        private static void TestBuildSwitch()
        {
            Func<string, string?> env = n => n == "PROCURE_APPDATA_DIR" ? @"C:\Scratch\appdata" : null;
            const string local = @"C:\U\AppData\Local";
            const string real = @"C:\U\AppData\Local\User Name\com.companyname.procure\Data";
            Check(AppPaths.Resolve(local, env, testBuild: false) == real, "a release build ignores PROCURE_APPDATA_DIR");
            Check(AppPaths.Resolve(local, env, testBuild: true) == @"C:\Scratch\appdata", "a test build uses PROCURE_APPDATA_DIR");
            // A test copy started without the variable (from its own shortcut, say) must never open the real
            // database or settings: it keeps to a folder of its own. An empty value is "not set", never the working folder.
            const string testOwn = @"C:\U\AppData\Local\ProcureTest\Data";
            Check(AppPaths.Resolve(local, _ => null, testBuild: true) == testOwn, "a test build without PROCURE_APPDATA_DIR uses its own folder");
            Check(AppPaths.Resolve(local, _ => "", testBuild: true) == testOwn, "an empty PROCURE_APPDATA_DIR is not set, never the working folder");
            Check(!BuildFlavor.IsTestBuild, "the everyday build is not a test build");
            Check(AppPaths.AppData.EndsWith(@"User Name\com.companyname.procure\Data", StringComparison.OrdinalIgnoreCase),
                "this build's data folder is the real one: " + AppPaths.AppData);
        }

        private static void SetupStandDown()
        {
            Check(UpdateInstallRules.StandDownForSetup(true, new[] { @"C:\P\Procure.exe" }), "a shortcut start while Setup runs leaves");
            Check(!UpdateInstallRules.StandDownForSetup(true, new[] { @"C:\P\Procure.exe", "--after-setup" }), "the copy Setup starts is let through");
            Check(!UpdateInstallRules.StandDownForSetup(true, new[] { @"C:\P\Procure.exe", "--AFTER-SETUP" }), "the flag's case does not matter");
            Check(!UpdateInstallRules.StandDownForSetup(false, new[] { @"C:\P\Procure.exe" }), "no Setup: every start opens");
            Check(UpdateInstallRules.StandDownForSetup(true, new[] { @"C:\P\Procure.exe", "--after-setupX" }), "only the exact flag counts");
        }

        private static void LeftoverHelpers()
        {
            const string dl = @"C:\U\AppData\Local\Temp\Procure-updates";
            const string ours = "@echo off\r\n\"C:\\U\\AppData\\Local\\Temp\\Procure-updates\\Procure-2.7.1-win-x64-Setup.exe\" /SILENT /SP- /NORESTART /PROCUREUPDATE=1\r\n";
            const string guid = "8adc63de-1136-4bc5-8276-fecd9a8d8178.cmd";
            Check(UpdateInstallRules.IsLeftoverInstallHelper(guid, ours, dl), "our update helper is a leftover to delete");
            Check(UpdateInstallRules.IsLeftoverInstallHelper(guid.ToUpperInvariant(), ours, dl + "\\"), "case and a trailing slash do not matter");
            Check(!UpdateInstallRules.IsLeftoverInstallHelper("build.cmd", ours, dl), "a .cmd not named by a GUID is someone else's");
            Check(!UpdateInstallRules.IsLeftoverInstallHelper("8adc63de-1136-4bc5-8276-fecd9a8d8178.bat", ours, dl), "only .cmd");
            Check(!UpdateInstallRules.IsLeftoverInstallHelper(guid, ours.Replace(" /PROCUREUPDATE=1", ""), dl), "a helper that is not a Procure update is left");
            Check(!UpdateInstallRules.IsLeftoverInstallHelper(guid, ours, @"C:\U\AppData\Local\Temp\ProcureTest-updates"),
                "the test build's helpers are not the real build's, and back");
            Check(!UpdateInstallRules.IsLeftoverInstallHelper(guid, ours, @"C:\U\AppData\Local\Temp\Procure"), "a shared name prefix is not our folder");
        }

        private static void LegacyRemovalGuard()
        {
            const string root = @"C:\U\AppData\Local\Procure";
            const string data = @"C:\U\AppData\Local\User Name\com.companyname.procure\Data";
            Check(UpdateInstallRules.MayRemoveLegacy(root, data, data), "data elsewhere: the old copy may go");
            Check(!UpdateInstallRules.MayRemoveLegacy(root, data, root + @"\db"), "a database inside the old copy keeps it");
            Check(!UpdateInstallRules.MayRemoveLegacy(root, root, data), "settings in the old folder keep it");
            Check(!UpdateInstallRules.MayRemoveLegacy(root, data, @"c:\u\appdata\local\procure\current\"), "case and a trailing slash do not matter");
            Check(UpdateInstallRules.MayRemoveLegacy(root, data, @"C:\U\AppData\Local\ProcureData"), "a shared name prefix is not inside");

            Check(UpdateInstallRules.LegacyRoot(@"C:\U\AppData\Local", testBuild: false) == root, "the old copy's folder");
            Check(UpdateInstallRules.LegacyRoot(@"C:\U\AppData\Local", testBuild: true) == @"C:\U\AppData\Local\ProcureMoveTest", "the rehearsal's old copy");
            Check(UpdateInstallRules.LegacyCopyPresent(Files(root + @"\Update.exe", root + @"\current\Procure.exe"), root),
                "Update.exe with current\\Procure.exe is an old copy to remove");
            Check(!UpdateInstallRules.LegacyCopyPresent(Files(root + @"\Update.exe"), root), "Update.exe alone is not");
            Check(!UpdateInstallRules.LegacyCopyPresent(Files(root + @"\current\Procure.exe"), root), "current\\Procure.exe alone is not");
        }
    }
}
