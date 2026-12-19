# NetSparkle + Inno Updates Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace Velopack with NetSparkle (find, download and check updates) and Inno Setup (install), keep
today's update screens, and move existing Velopack installs over automatically.

**Architecture:**
- `UpdateService` keeps the `IUpdateService` shape. Inside, it uses NetSparkle with no UI of its own,
  reading a signed `appcast.xml` attached to the latest GitHub release.
- A pure `UpdateInstallRules` class in Core decides which copies may update, which feed and key they use,
  and whether an old Velopack copy may be removed.
- An Inno script builds a per-user installer.
- Two workflows:
  - `release.yml`: Inno, for every tag;
  - `release-move.yml`: Velopack, run once, for the move release.
- The move release is this same app, packaged once more through Velopack.

**Tech Stack:**
- WinUI 3 unpackaged, .NET 10, x64.
- NetSparkleUpdater.SparkleUpdater 3.1.0 and NetSparkleUpdater.Tools.AppCastGenerator 2.9.0.
- Inno Setup, the latest stable release, with the version and SHA-256 pinned in `Get-Inno.ps1` (Task 5).
- GitHub Actions.
- Velopack 1.2.0 stays only until the move is over.

**Spec:** `docs/superpowers/specs/2026-12-19-netsparkle-inno-updates-design.md`

## Global Constraints

- **Precondition:** the owner tests the pending per-line/charges currency work, then it is committed and
  released on its own. This plan starts on a fresh branch `netsparkle-inno` cut from that commit. Never
  mix the two.
- **Data:**
  - Data stays in `%LOCALAPPDATA%\User Name\com.companyname.procure\Data` (or a custom DB folder).
    Nothing here moves, renames or deletes it.
  - Never touch the owner's real install (`%LOCALAPPDATA%\Procure`), real settings or real database
    during testing.
- **Identity:**
  - Display name "RWC MM Tracker"; exe `Procure.exe`.
  - Install folder `%LOCALAPPDATA%\Programs\Procure`; per user, no admin.
- **Signing:**
  - Every update list and installer is Ed25519-signed and checked with `SecurityMode.Strict`.
  - The private key never enters the repo, logs or chat.
- **Closing:** the app closes through its normal close path before installing. No `Environment.Exit`.
- **What may update:** Debug builds and loose folders never update. Test-only overrides exist only in
  builds made with `-p:ProcureTestBuild=true`.
- **Pipeline:** both workflows check out the pushed tag, never `main`.
- **No commercial Inno licence** (owner's decision).
- Release notes stay user-only. Commit only when the owner says. Push tags only after testing.
- After every code change: kill the running Procure.exe, build and launch.

## Review Focus

1. **The app takes longer than 90 s to close** (a long undo commit), so NetSparkle's helper gives up and the
   installer never runs. Expected: the next launch shows the existing "did not install" notice with a
   Retry. Test: Task 7, case F3.
2. **No update list, or offline** (a 404 while the move release is latest, no network). Expected:
   - a background check stays silent;
   - a Settings check shows the existing failure text;
   - it is never reported as "up to date".

   Test: Task 3 self-check `FeedResultMapping`, and Task 7, case F4.
3. **A second Procure is still open when the installer starts.** Expected: the installer waits about 60 s,
   then stops with a clear message, and the old files are intact. Test: Task 7, case F2.
4. **The database or settings folder sits inside the old Velopack folder.** Expected: the old copy is never
   removed, and one notice is shown. Test: Task 1 self-check `LegacyRemovalGuard`.
5. **A Debug or loose copy, or a release build given test environment variables.** Expected: it never
   checks, and never uses a test feed or key. Test: Task 1 self-checks `InstallKindDetect` and
   `FeedSelection`.

---

### Task 1: Install rules (pure, Core)

**Files:**
- Create: `Procure.Core/Utilities/UpdateInstallRules.cs`
- Create: `Procure.Core/Utilities/UpdateInstallRulesSelfCheck.cs`
- Modify: `Procure.Core/Data/SelfCheckSuite.cs`. Run it in the PROCURE_SELFCHECK chain, just before
  `UpdateDownloadCoordinatorSelfCheck.Run()`, so the last-line PASS marker still gates everything.

**Interfaces:**
- Produces:
  - `enum InstallKind { None, Inno, Velopack }`.
  - `static InstallKind UpdateInstallRules.Detect(string exeDir, Func<string,bool> fileExists, string innoRoot)`.
    - Inno: `exeDir` equals `innoRoot` (case-insensitive, trailing slash ignored) and `unins000.exe`
      exists there.
    - Velopack: `exeDir` ends in `\current`, and its parent holds `Update.exe`.
    - Otherwise None.
  - `static string UpdateInstallRules.InnoRoot(string localAppData, bool testBuild)`, giving
    `...\Programs\Procure`, or `...\Programs\ProcureTest` in a test build.
  - `static (string FeedUrl, string PublicKey) UpdateInstallRules.Feed(bool testBuild, Func<string,string?> env)`.
    - Release builds always return `UpdateFeed.Url` and `UpdateFeed.PublicKey`.
    - A test build uses `PROCURE_UPDATE_FEED` / `PROCURE_UPDATE_PUBKEY` when both are set.
  - `static bool UpdateInstallRules.MayRemoveLegacy(string legacyRoot, string dataDir, string dbDir)`.
    It is false when either folder equals or sits inside `legacyRoot`.
  - `static class UpdateFeed { const string Url = "https://github.com/naveen-devang/Procure/releases/latest/download/appcast.xml"; const string PublicKey = "<filled in Task 8>"; }`.

- [ ] **Step 1: Write the failing self-check.**

  `UpdateInstallRulesSelfCheck.Run()` has these asserts, each with a plain message:
  - **InstallKindDetect:**
    - `C:\U\AppData\Local\Programs\Procure` with `unins000.exe` → Inno;
    - same folder without `unins000.exe` → None;
    - `C:\U\AppData\Local\Procure\current` with `C:\U\AppData\Local\Procure\Update.exe` → Velopack;
    - `E:\Procure\Procure\Procure.App\bin\Debug\...\win-x64` → None;
    - `...\Programs\procure\` (case and trailing slash differ) → Inno.
  - **FeedSelection:**
    - release build with both env vars set → production values;
    - test build with both set → env values;
    - test build with one set → production values.
  - **LegacyRemovalGuard:**
    - root `C:\U\AppData\Local\Procure`, data `C:\U\AppData\Local\User Name\com.companyname.procure\Data`,
      db the same → true;
    - db `C:\U\AppData\Local\Procure\db` → false;
    - data `C:\U\AppData\Local\Procure` → false;
    - db `C:\U\AppData\Local\ProcureData` (a shared prefix but not inside) → true.
  - It ends with `CrashLog.Write("UPDATE INSTALL RULES SELF-CHECKS PASSED")`.

- [ ] **Step 2: Run and confirm it fails.**
  - Run: `sh <workspace>/quick.sh <workspace>/t1-red.log`, a copy of the currency plan's quick runner,
    pointing at this plan's workspace.
  - Expected: BUILD FAILED, `UpdateInstallRules` does not exist.

- [ ] **Step 3: Implement `UpdateInstallRules` and `UpdateFeed`.** Compare paths with
  `Path.GetFullPath(...).TrimEnd('\\')`, ignoring case. "Inside" means the full path starts with
  `root + "\\"`.

- [ ] **Step 4: Run.**
  - Run: `sh <workspace>/quick.sh <workspace>/t1-green.log`
  - Expected: `PASS quick self-checks`, and the log contains `UPDATE INSTALL RULES SELF-CHECKS PASSED`.

### Task 2: Test-build switch and the data-folder override

**Files:**
- Modify: `Procure.App/Procure.App.csproj`. When `$(ProcureTestBuild)` is `true`, add
  `PROCURE_TEST_BUILD` to `DefineConstants`.
- Modify: `Procure.Core/Procure.Core.csproj`. Same condition.
- Modify: `Procure.Core/AppPaths.cs`. Under `#if PROCURE_TEST_BUILD` only, a non-empty
  `PROCURE_APPDATA_DIR` replaces `AppData`.
- Create: `Procure.Core/Utilities/BuildFlavor.cs`. Holds `static bool IsTestBuild`, which is true only
  under `PROCURE_TEST_BUILD`.

**Interfaces:**
- Consumes: none.
- Produces: `BuildFlavor.IsTestBuild`, which Tasks 1, 3 and 4 pass as `testBuild`.

- [ ] **Step 1: Add the check to `UpdateInstallRulesSelfCheck`.** In a normal Debug build,
  `BuildFlavor.IsTestBuild == false`, and `AppPaths.AppData` still ends with
  `User Name\com.companyname.procure\Data` even when `PROCURE_APPDATA_DIR` is set in the process.
- [ ] **Step 2: Run quick.**
  - Run: `sh <workspace>/quick.sh <workspace>/t2-red.log`
  - Expected: BUILD FAILED, `BuildFlavor` does not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run quick, then the test build.**
  - Run `sh <workspace>/quick.sh <workspace>/t2-green.log`. Expected: PASS.
  - Then run `dotnet build Procure.App/Procure.App.csproj -c Debug -p:ProcureTestBuild=true -v q`.
    Expected: `Build succeeded`.

### Task 3: NetSparkle inside `UpdateService`

**Files:**
- Modify: `Procure.App/Procure.App.csproj`. Add `<PackageReference Include="NetSparkleUpdater.SparkleUpdater" Version="3.1.0" />`.
  Velopack stays until the move is over.
- Modify: `Procure.App/Platform/UpdateService.cs`. Replace `UpdateManager`/`GithubSource`,
  `TryStartDelayedApply` and `Environment.Exit`.
- Modify: `Procure.Core/Models/UpdateInfo.cs`. Remove `IsDeltaDownload` and its comment.
- Modify: `Procure.Core/PageModels/SettingsPageModel.cs`:
  - use the path `DownloadUpdateAsync` returns, instead of `"velopack-update-ready"`;
  - remove any delta wording.
- Modify: `Procure.App/MainWindow.Updates.cs`. Pass the downloaded path to `LaunchInstaller`, instead of
  `string.Empty`.
- Modify: `Procure.App/MainWindow.UndoToast.cs`. Add `public async Task CloseForUpdateAsync()`. It
  commits pending undo the same way `OnAppWindowClosing` does, sets `_closeAfterDeletes = true`, then
  calls `Close()`. Under `#if PROCURE_TEST_BUILD` only, a non-empty `PROCURE_TEST_CLOSE_DELAY_S` waits
  that many seconds first, for rehearsal case F3.
- Modify: `Procure.App/App.xaml.cs`:
  - keep `VelopackApp.Build().Run()`;
  - add a single-instance mutex `RWCMMTracker.Procure.Running` (`RWCMMTracker.Procure.Running.Test` in
    a test build), held for the process lifetime. If it can't be taken, the second launch still starts,
    as today; the mutex is only for the installer.
- Create: `Procure.Core/Utilities/UpdateFeedResult.cs`. Holds
  `static string? Map(NetSparkleStatus status, bool userAsked)`, where `NetSparkleStatus` is a Core enum
  mirroring `UpdateAvailable`, `UpdateNotAvailable`, `CouldNotDetermine`, `UserSkipped`. It is pure, so it
  can be self-checked without NetSparkle.

**Interfaces:**
- Consumes:
  - `UpdateInstallRules.Detect`, `.InnoRoot` and `.Feed` (Task 1);
  - `BuildFlavor.IsTestBuild` (Task 2).
- Produces:
  - `IUpdateService` is unchanged, except that `DownloadUpdateAsync` returns the installer path, and
    `LaunchInstaller(path)` hands it to NetSparkle and returns `true` once close has been requested.
  - `UpdateService.Kind` is an `InstallKind` (Task 4 reads it).
  - `MainWindow.CloseForUpdateAsync()`.

**NetSparkle use.** These are the 3.1.0 names; confirm them against the package before writing the code.
- Construction: `new SparkleUpdater(feedUrl, new Ed25519Checker(SecurityMode.Strict, publicKey))` with:
  - `UIFactory = null`;
  - `RelaunchAfterUpdate = false`;
  - `CustomInstallerArguments = "/SILENT /SP- /NORESTART /PROCUREUPDATE=1"`;
  - a `Configuration` that does not write to the registry.
  - Created on the UI thread, and never `StartLoop`: Procure's own scheduler stays in charge.
- Check: `CheckForUpdatesQuietly()`. Its result maps through `UpdateFeedResult.Map`.
  `CouldNotDetermine` is treated as a failure, never as "up to date".
- Download: `InitAndBeginDownload(item)`, with `DownloadMadeProgress`, `DownloadFinished` and
  `DownloadHadError` feeding the existing `UpdateDownloadCoordinator`. The size comes from the update list.
- Install: `InstallUpdate(item, path)`. Its `CloseApplication` handler runs
  `MainWindow.CloseForUpdateAsync()` on the UI thread.
  - When `Kind == Velopack` (the move release), first run the existing verified database backup.
  - `PendingApplyVersion` is set before handing over, as today.
- Version: the entry assembly's version, shown as `Major.Minor.Build`. When `Kind == None` it reports
  "Dev build", and every check returns "not installed" without any network call, as today.

- [ ] **Step 1: Add the failing self-check.**

  `UpdateFeedResultSelfCheck` (**FeedResultMapping**) has these cases:
  - `CouldNotDetermine` with `userAsked = true` → the existing failure text;
  - with `userAsked = false` → null, so it stays silent;
  - `UpdateNotAvailable` → null;
  - `UpdateAvailable` → null;
  - `UserSkipped` → treated as not available.

  Register it in the quick chain next to Task 1's check.
- [ ] **Step 2: Run quick.** Expected: BUILD FAILED (`UpdateFeedResult` does not exist).
- [ ] **Step 3: Implement the files above.**
- [ ] **Step 4: Run quick.** Expected: PASS.
- [ ] **Step 5: Confirm the Debug build still behaves as today.** Kill, build and launch the Debug build on
  the owner's real data, as is standing practice. Expected:
  - Settings shows "Dev build";
  - "Check for updates" says it isn't an installed copy;
  - nothing new appears in `crash.log`.

### Task 4: Removing the old Velopack copy (on the Inno copy)

**Files:**
- Create: `Procure.App/Platform/LegacyInstallCleanup.cs`.
- Modify: `Procure.App/MainWindow.xaml.cs`. After `board.PreloadDataAsync()` completes without throwing,
  call `LegacyInstallCleanup.RunIfDueAsync()` when `UpdateService.Kind == Inno`.
- Modify: `Procure.Core/PageModels/SettingsPageModel.cs` and `Procure.App/Views/SettingsPage.xaml`. One
  notice row is shown only when cleanup failed: "The old copy of Procure could not be removed." with a
  "Try again" button.

**Interfaces:**
- Consumes: `UpdateInstallRules.MayRemoveLegacy`, `UpdateService.Kind`, `AppPaths.AppData` and
  `DatabaseConstants.DatabaseDirectory`.
- Produces: `static Task<bool> LegacyInstallCleanup.RunIfDueAsync()`.

**Rules:**
- The legacy root is `%LOCALAPPDATA%\Procure`, or `%LOCALAPPDATA%\ProcureMoveTest` in a test build.
- It is "due" when `Update.exe` and `current\Procure.exe` both exist there.
- **Health check:** the board's preload succeeded, and a PR count read through the repository succeeds.
- **Skip removal (and log it) when:**
  - the health check fails;
  - `MayRemoveLegacy` is false;
  - any running `Procure` process's image path is under the legacy root.
- **Removal:** run `<root>\Update.exe` directly, with the argument list `--uninstall --silent`. Use
  `UseShellExecute = false`, no shell, and a 120 s bounded wait.
- **Success** means the root's `Update.exe` and the HKCU `...\Uninstall\Procure` key are both gone. Log
  `LEGACY COPY REMOVED`. Anything else is a failure: log `LEGACY COPY NOT REMOVED: <reason>` and show the
  Settings notice.

- [ ] **Step 1: Run the rule tests.** The removal guard rules are already covered in Task 1. Here, check
  that the "is it due" decision has a pure seam, `LegacyInstallCleanup.IsDue(Func<string,bool> fileExists, string root)`,
  covered by asserts in `UpdateInstallRulesSelfCheck`:
  - both files → true;
  - only `Update.exe` → false.

  Run quick. Expected: BUILD FAILED.
- [ ] **Step 2: Implement.** Run quick. Expected: PASS.
- [ ] **Step 3: End-to-end proof is Task 7, cases M1–M3.**

### Task 5: Inno installer script

**Files:**
- Create: `Tools/Installer/Procure.iss`.
- Create: `Tools/Installer/Build-Installer.ps1`. Parameters `-Version`, `-PublishDir`, `-OutDir`, `-Test`.
  It finds `ISCC.exe`, fails if it is missing or not the pinned version, and passes everything as `/D`
  defines.
- Create: `Tools/Installer/Get-Inno.ps1`. Downloads the latest stable Inno Setup installer from jrsoftware.org
  and checks it against a pinned SHA-256, then installs it per user into a given folder. Used locally and
  in CI. The version and hash are read from the official download at implementation time and written into
  the script; they are never guessed.

**Script content (fixed values):**
- `[Setup]`:
  - `AppId`: production `{D28CA17E-7F62-4BB9-ADB2-DA3D97CA9B67}`; test build: a different fixed GUID,
    generated once.
  - `AppName=RWC MM Tracker`; `AppVersion={#AppVersion}`; `VersionInfoVersion={#AppVersion}.0`.
  - `DefaultDirName={localappdata}\Programs\Procure` (or `ProcureTest`); `DisableDirPage=yes`.
  - `PrivilegesRequired=lowest`; `ArchitecturesAllowed` and `ArchitecturesInstallIn64BitMode` both
    `x64compatible`; `MinVersion=10.0.17763`.
  - `OutputBaseFilename=Procure-{#AppVersion}-win-x64-Setup`; `Compression=lzma2`; `SolidCompression=yes`.
  - `CloseApplications=no`; `RestartApplications=no`; `SetupIconFile` is the app icon;
    `UninstallDisplayIcon={app}\Procure.exe`.
- `[InstallDelete]`: `Type: filesandordirs; Name: "{app}\*"`. It is guarded by `[Code]` (below).
- `[Files]`: everything in the publish folder, recursively.
- `[Icons]`:
  - `{userprograms}\RWC MM Tracker`;
  - an optional `{userdesktop}\RWC MM Tracker` via a `desktopicon` task;
  - both with `WorkingDir: {localappdata}`.
- `[Run]`:
  - with `/PROCUREUPDATE=1`: run `{app}\Procure.exe` once, `nowait`;
  - otherwise: a `postinstall skipifsilent` "Launch RWC MM Tracker" checkbox.
- `[Code]`:
  - `InitializeSetup`:
    - polls `CheckForMutexes` for the same mutex name as the app (`...Running`, or `...Running.Test` in a
      test build) every 500 ms for up to 60 s;
    - still held → on a silent run, write to the log and return False; otherwise ask the user to close
      Procure, with Retry/Cancel;
    - refuses when the installed version (from the uninstall key `DisplayVersion`) is higher than
      `{#AppVersion}`.
  - `CurStepChanged(ssInstall)`: before `[InstallDelete]` runs, abort if `ExpandConstant('{app}')` does
    not end with `\Programs\Procure` (or `ProcureTest`).

- [ ] **Step 1: Get Inno and compile.** Run `pwsh Tools/Installer/Get-Inno.ps1` (into the scratchpad),
  then `dotnet publish` with the release flags into scratchpad `pub-test`, then
  `pwsh Tools/Installer/Build-Installer.ps1 -Version 9.9.1 -PublishDir <pub-test> -OutDir <scratch>\inst -Test`.
  Expected: `Procure-9.9.1-win-x64-Setup.exe` exists.
- [ ] **Step 2: Install the test build as the user would.** Run the test installer `/SILENT`. Expected:
  - `%LOCALAPPDATA%\Programs\ProcureTest\Procure.exe` and `unins000.exe` exist;
  - the Start menu has "RWC MM Tracker" pointing there;
  - the owner's real install and shortcuts are unchanged.

  (The test build's shortcut name gets a " (Test)" suffix so it never overwrites the real one.)
- [ ] **Step 3: Uninstall the test copy.** Run `unins000.exe /SILENT`. Expected: the folder and shortcut
  are gone, and the real install and data are untouched.

### Task 6: Release workflows

**Files:**
- Replace: `.github/workflows/release.yml` (Inno).
- Create: `.github/workflows/release-move.yml` (Velopack, run once).
- Create: `Tools/Updates/New-AppCast.ps1`.

**`release.yml`** runs on `push: tags: ['v*']`:
- `MOVE_TAG` is set in the workflow `env`. When the tag equals it, the workflow exits successfully with a
  notice.
- `actions/checkout@v5` with `ref: ${{ github.ref }}` and `fetch-depth: 0`. Then verify that
  `git rev-parse HEAD` equals the tag's commit.
- Publish with today's flags.
- `Get-Inno.ps1`, then `Build-Installer.ps1`.
- `dotnet tool install -g NetSparkleUpdater.Tools.AppCastGenerator --version 2.9.0`. Its command-line
  flags (key generation, signing, verifying) are confirmed from `--help` before use.
- `New-AppCast.ps1`:
  - runs `netsparkle-generate-appcast` over the installer folder;
  - download links use `https://github.com/naveen-devang/Procure/releases/download/<tag>/`;
  - keys come from the `SPARKLE_PRIVATE_KEY` / `SPARKLE_PUBLIC_KEY` secrets as environment variables;
  - outputs `appcast.xml` and `appcast.xml.signature`;
  - verifies the installer signature with the tool before upload.
- `gh release create <tag> --verify-tag`, with the installer, `appcast.xml`, `appcast.xml.signature`,
  and the notes from the commit subjects.

**`release-move.yml`** runs on `workflow_dispatch` with a `tag` input. It refuses to run unless the tag
equals `MOVE_TAG`. It checks out that tag and runs today's Velopack steps, full package only (no delta
download).

- [ ] **Step 1: Lint.** Run `actionlint .github/workflows/release.yml .github/workflows/release-move.yml`
  (fetch actionlint into the scratchpad). Expected: no errors.
- [ ] **Step 2: Rehearse `New-AppCast.ps1` locally** with the test key from Task 7, against the Task 5
  installer. Expected:
  - `appcast.xml` lists 9.9.1 with a `sparkle:edSignature`;
  - `netsparkle-generate-appcast --verify` passes;
  - changing one byte of the installer makes the verify fail.

### Task 7: Local rehearsal, end to end

**Files:**
- Create: `Tools/Updates/Rehearse.ps1`, a scripted rehearsal, test identities only.

**Setup:**
- a test key pair in scratchpad `keys` (via `netsparkle-generate-appcast --generate-keys --key-path`);
- a local feed served by `python -m http.server 8765` from scratchpad `feed`;
- test builds made with `-p:ProcureTestBuild=true`;
- environment for every test launch:
  - `PROCURE_APPDATA_DIR` = scratchpad `appdata`;
  - `PROCURE_DB_DIR` = a fresh copy of the 20k DB;
  - `PROCURE_UPDATE_FEED` = `http://localhost:8765/appcast.xml`;
  - `PROCURE_UPDATE_PUBKEY` = the test public key.

**Cases.** Each one is recorded in `<workspace>/rehearsal.md` with the evidence: log lines, file listings,
registry checks.

- **M1, the move:**
  1. Velopack-pack test build 9.8.0 as package id `ProcureMoveTest` with
     `--packTitle "RWC MM Tracker (Test)"`, so its shortcuts never replace the real ones. Then install it
     with its Setup.
  2. Publish test 9.9.0 as the move release (Velopack `ProcureMoveTest`).
  3. Publish test Inno 9.9.1 to the local feed.

  Expected:
  - 9.8.0 → 9.9.0 via Velopack;
  - 9.9.0 finds 9.9.1, backs up the DB, closes normally and runs the installer;
  - 9.9.1 starts from `Programs\ProcureTest`, removes `%LOCALAPPDATA%\ProcureMoveTest`, and logs
    `LEGACY COPY REMOVED`;
  - same DB row count before and after.
- **M2, Inno→Inno:** publish 9.9.2. Expected:
  - the card shows, the download runs and the app closes;
  - the installer replaces the files and starts 9.9.2 once;
  - What's New shows once, and Settings shows 9.9.2.
- **M3, cleanup refused:** set `PROCURE_DB_DIR` inside the legacy test root and redo M1. Expected: the old
  copy stays, and the Settings notice and the log line show.
- **F1, bad signature:** flip a byte in the 9.9.2 installer on the feed. Expected: the download fails with
  an error, the installer never runs, and the app stays usable.
- **F2, second instance:** open a second test copy, then start the update. Expected: the installer waits,
  then logs and stops, the files stay intact, and the next launch shows "did not install".
- **F3, slow close:** hold the close with a test-build-only delay of 120 s. Expected: the helper gives up,
  the next launch shows "did not install" with Retry, and Retry works.
- **F4, feed missing:** stop the server. Expected: the background check is silent, and Settings shows the
  failure text, never "up to date".
- **F5, Debug build:** the normal Debug build makes no update request (no log line, no network call).

- [ ] **Step 1:** Write `Rehearse.ps1` to automate M1–M3 and F1–F5 as far as possible. The clicks are
  driven through UI Automation, and only while the owner is idle (standing rule).
- [ ] **Step 2:** Run every case. Expected: every case matches its expected outcome in `rehearsal.md`. A
  mismatch goes to systematic debugging, not to a changed expectation.
- [ ] **Step 3:** Clean up the test installs, the test shortcuts and the HKCU test keys. Confirm the
  owner's real install is still 2.5.x, and that their shortcuts and data are unchanged.

### Task 8: Production key, docs and the handover

**Files:**
- Modify: `Procure.Core/Utilities/UpdateInstallRules.cs`. Set `UpdateFeed.PublicKey`.
- Modify: `HANDOVER.md`. Replace the release section with:
  - tag → Inno release;
  - the move-release steps and `MOVE_TAG`;
  - the manual installer link for stragglers;
  - key backup and recovery;
  - what happens after the move window closes.
- Create: `docs/updates/colleague-move-note.md`, two short paragraphs for colleagues: what they'll see,
  and that taskbar pins need re-pinning.

- [ ] **Step 1: Generate the production key.** With the owner present, run the generator into a folder
  outside the repo (`%USERPROFILE%\ProcureKeys`). Show the owner how to:
  - paste the private key into the GitHub secret `SPARKLE_PRIVATE_KEY`;
  - add the public key as `SPARKLE_PUBLIC_KEY`;
  - keep an offline copy.

  The private key never goes into chat or into the repo.
- [ ] **Step 2: Put the public key in the source.** Run quick. Expected: PASS.
- [ ] **Step 3: Final checks.**
  - quick plus the full flow on a fresh 20k copy;
  - a Release publish plus `Build-Installer.ps1` for the real identity, to prove it compiles; it is not
    installed;
  - the owner reviews the diff.
- [ ] **Step 4: Rollout.** The owner commits and pushes tags only after testing:
  1. vA through `release-move.yml`;
  2. the owner's own PC moves first;
  3. vB through `release.yml`;
  4. colleagues follow.
