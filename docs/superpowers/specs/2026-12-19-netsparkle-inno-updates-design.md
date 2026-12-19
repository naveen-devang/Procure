# Updates with NetSparkle + Inno Setup (replacing Velopack)

Date: 19 Dec 2026. Status: approved by the owner on 19 Dec 2026.

## Why

Updates through Velopack keep going wrong for the owner and colleagues. Velopack swaps the whole app
folder in one go. Anything holding that folder (the app still closing, antivirus, a viewer) makes the swap
fail, and the user is left on the old version. Procure already works around it: a delayed `Update.exe`
start, then `Environment.Exit(0)`, then a "did not install" message on the next launch. The owner has
decided to replace Velopack with NetSparkle, which finds, downloads and checks updates, and Inno Setup,
which installs them file by file and reports what is holding a file.

## Goals

- Colleagues keep today's update experience, with the same screens:
  - a quiet check at launch and once a day;
  - a background download;
  - the sidebar "Update ready" card;
  - the update window with notes and "Install and restart";
  - a "did not install" notice if it failed;
  - What's New shown once.
- Every installer is signed (Ed25519). Procure refuses to run an installer that fails the check.
- Existing Velopack installs move to the new installer automatically. Colleagues only click
  "Install and restart". The old copy is removed after the new one has opened the data correctly.
- The app closes normally before installing: pending undo is committed and the database is closed
  cleanly. There is no `Environment.Exit`.
- The release pipeline builds the exact tag that was pushed. Today it builds `main`.

## Non-goals

- Small (delta) updates. Each update is a full installer. The owner accepted this.
- A portable zip. It is retired.
- Code signing for Windows (Authenticode / SmartScreen). This is separate and optional, with no change
  from today.
- Telemetry, GitHub Pages, any server of our own.

## Anti-goals: a failure even if it "works"

- Any path that loses or replaces user data. Data lives in
  `%LOCALAPPDATA%\User Name\com.companyname.procure\Data`, or a custom database folder. It is never inside
  either install folder, and nothing in this work moves, renames or deletes it.
- A colleague left with no working app, or with two copies fighting over the database at once.
- A Debug or test build updating itself, or touching the owner's real install.
- Update prompts that loop, steal focus repeatedly or block work.

## Constraints

- WinUI 3 unpackaged app (`WindowsPackageType=None`), self-contained, net10.0-windows10.0.19041.0, x64,
  `Procure.exe`. The display name stays "RWC MM Tracker".
- The current install is Velopack 1.2.0 at `%LOCALAPPDATA%\Procure`. The latest release is v2.5.5.
- NetSparkle core package `NetSparkleUpdater.SparkleUpdater` 3.1.0, with no built-in UI. The tool
  `NetSparkleUpdater.Tools.AppCastGenerator` 2.9.0 makes the update list and signatures.
- Inno Setup version pinned in the pipeline. Owner's decision: no commercial licence is purchased.
- The 40+ uncommitted files (per-line and charges currency work, schema v31) are committed and released
  on their own before this work, so the switch never ships alongside a schema change.

## Approaches considered

**How updates are found and installed.**

| Approach | Verdict |
|---|---|
| Velopack, upgraded | Rejected by the owner after repeated failures |
| WinSparkle + Inno | Its own native dialog replaces Procure's screens, with no background download. Rejected |
| MSIX / Store | Needs a certificate every PC trusts. Windows redirects the app's writes into a private copy, which puts the database at risk. Rejected |
| **NetSparkle + Inno** | Picked. Runs with no UI of its own, so Procure's own screens stay. Signed updates. Inno replaces files one by one |

**How colleagues move off Velopack.**

| Approach | Verdict |
|---|---|
| Manual: send everyone the installer link | Rejected. The owner wants it automatic |
| Separate one-off bridge app with its own downloader and pipeline (the earlier brief) | About twice the code. The move code runs once and is thrown away. Rejected |
| **The move release is the new app itself, shipped once more through Velopack** | Picked. One updater code path, used for the move and for every later update |

## The design

### 1. In the app

**Updater.**
- `UpdateService` keeps the `IUpdateService` shape the screens already use: check, download with progress,
  install, state-changed event, notes for a version.
- Velopack's `UpdateManager` is replaced by NetSparkle, used with no UI:
  - `CheckForUpdatesQuietly()` finds updates;
  - `InitAndBeginDownload(item)` downloads, reporting through `DownloadMadeProgress`,
    `DownloadFinished` and `DownloadHadError`;
  - `InstallUpdate(item, path)` installs.
- `Ed25519Checker(SecurityMode.Strict, publicKey)`. The update list and the installer must both carry
  valid signatures.
- The update list is `https://github.com/naveen-devang/Procure/releases/latest/download/appcast.xml`.
  No GitHub API call is needed to find updates. A missing list (404) counts as "no update", silently. That
  is the normal state while the latest release is the move release.
- The version comes from the running `Procure.exe`, not from Velopack.
- What's New and the update window both get their notes from the existing lookup,
  `GetReleaseNotesForVersionAsync`, which reads a release by its tag.
- Delta wording, `IsDeltaDownload`, the `"velopack-update-ready"` token, `TryStartDelayedApply` and
  `Environment.Exit` all go.

**Which copies may update.**
- Only an installed copy updates: either the Inno install, or the Velopack install during the move
  release.
- A Debug build, a raw publish folder or any other copy reports "Dev build" and never checks. This is
  the same rule as today.
- In test builds only, an environment variable may point the app at a local test feed and test key.
  Release builds ignore it.

**Installing.**
- "Install and restart" runs the existing close path. That commits pending undo, waits for writes and
  closes the window normally.
- NetSparkle's helper waits for Procure to exit (up to 90 s), then runs the installer as
  `/SILENT /SP- /NORESTART` with a Procure-specific switch, which tells the installer this is an update.
- `PendingApplyVersion` is still written before handing over, so a failed install is still reported on
  the next launch, as today.

**One copy at a time.**
- Procure holds a named mutex while running.
- The installer waits for it to be released before changing any file.

### 2. The installer (Inno Setup)

**Where and what.**
- Installs per user, with no admin rights, into `%LOCALAPPDATA%\Programs\Procure`.
- New permanent AppId and its own entry in Installed Apps, named "RWC MM Tracker".
- Start menu shortcut and an optional desktop shortcut, both "RWC MM Tracker", with the working folder
  outside the install folder.

**Before copying files.**
- Waits for Procure's mutex (bounded, about 60 s) before changing anything. If Procure is still
  running, it stops with a clear message and leaves the old files alone.
- Clears the old app files, so DLLs dropped from a new version don't linger. This happens only after
  checking that the folder really is the fixed `...\Programs\Procure` path. The data folder is elsewhere
  and is never touched.

**After copying.**
- Refuses to install an older version over a newer one.
- After a successful update it starts Procure once. A manual install offers "Launch RWC MM Tracker".

**Removal.** Uninstalling removes only the app files. Data, settings and backups stay.

### 3. Moving colleagues off Velopack

**Release order.**
- **vA, the move release:** the new app, packaged one last time with Velopack. Velopack clients
  update to it as normal.
  - It keeps `VelopackApp.Build().Run()` so Velopack's install, update and uninstall hooks still work.
  - Its update checks run through NetSparkle; Velopack's own checks are off.
- **vB, the first Inno release:** published after vA. It has no Velopack files, so Velopack clients
  skip it.
  - Copies already on vA find it through the update list and offer it as a normal update.
  - Holding vB back pauses the move.
  - vB is a higher version than vA.

**Before running the installer from the Velopack copy**, the move release makes a verified backup of the
database, using the existing backup routine (`BackupBeforeMigrationAsync` / `VerifyBackupAsync`). The
installer itself needs nothing extra for the move.

**After the move, on the first start of the new copy:**
- It notices an old Velopack copy at `%LOCALAPPDATA%\Procure`.
- Once the main window has loaded and the first data query has succeeded on the same database, it removes
  the old copy by running that copy's own uninstaller, `Update.exe --uninstall --silent`, directly.
- It never removes the old copy if the database folder or settings resolve to anywhere inside it.
- If anything is off (the health check failed, the old copy is still running, or the uninstaller
  failed), it leaves the old copy in place and shows one Settings notice offering a retry.
- The shortcuts and the Installed Apps entry are checked afterwards.
- A taskbar pin made to the old copy stops working. The colleague notes say to re-pin.

**Stragglers.** Velopack clients look at the 10 newest releases. Anyone who hasn't moved before vA falls
out of that list uses the manual installer link on the release page. The installer works for a fresh
install too, and it finds the existing data on its own.

### 4. Release pipeline

The new `release.yml` runs on `v*` tags:
1. Checks out the **pushed tag**, not `main`.
2. Publishes with the same self-contained flags as today.
3. Builds the installer with the pinned Inno version.
4. Runs `netsparkle-generate-appcast` with the private key from the `SPARKLE_PRIVATE_KEY` secret. The
   download links point at this tag's release assets.
5. Creates the GitHub release with the installer, `appcast.xml`, its signature and the notes.

The move release (vA) is built once by a separate manual-run workflow that keeps today's Velopack steps.

**After the move window closes**, which the owner decides:
- that workflow is deleted;
- the Velopack package and `VelopackApp.Build().Run()` are removed from the app.

### 5. Testing

**Rehearsal on this PC, without touching the owner's real install, settings or data:**
- **Test identities:**
  - Velopack package id `ProcureMoveTest`;
  - Inno test AppId and folder `Programs\ProcureTest`;
  - a local test feed with a test key;
  - `PROCURE_DB_DIR` pointing at a copy of the 20k database;
  - a test-only override for the settings and data folder.
- **The path rehearsed:** an old Velopack test install → move release → Inno install → old copy
  removed → an ordinary Inno→Inno update.
- **The failure cases:** a bad signature, the app still running, the installer cancelled, and a failed
  first start leaving the old copy intact.

**Self-checks** for the new parts that can run headless: version rules, choosing the feed, the "may this
copy update" rule, and the decision to remove the old copy.

**Pilot.** The owner's own PC moves first, for real, before colleagues' PCs pick it up.

## Owner actions

1. Test the pending currency work. It is then committed, pushed and released on its own, before this work
   ships.
2. Create the signing key pair once with the tool. Put the private key in the GitHub secret
   `SPARKLE_PRIVATE_KEY` and keep an offline copy. The public key goes into the app's source.
3. Push the tags for vA, then vB, after testing.

## Left to the builder

- Exact version numbers, mutex name, switch names and the test-override mechanism.
- How the move release's workflow is triggered.
- The Inno `[Code]` details of the mutex wait and the version check.
- Where the public key constant lives.
- The wording of the Settings notices, in the app's existing style.
