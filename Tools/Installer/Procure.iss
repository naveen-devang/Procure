; Per-user installer for Procure ("RWC MM Tracker"), built by Build-Installer.ps1:
;   ISCC /DAppVersion=2.6.0 /DPublishDir=<dotnet publish output> /DOutDir=<folder> [/DTestBuild=1] Procure.iss
; No admin rights; installs into %LOCALAPPDATA%\Programs\Procure. Data, settings and backups live in
; %LOCALAPPDATA%\User Name\com.companyname.procure\Data (or a custom database folder) and are never touched,
; by install, update or uninstall.
;
; Updates: the app runs this with /SILENT /SP- /NORESTART /PROCUREUPDATE=1 once it has closed. Setup waits
; for every copy of Procure to close (the app holds a named mutex), replaces the files and starts it again.

#ifndef AppVersion
  #error AppVersion is required, e.g. /DAppVersion=2.6.0
#endif
#ifndef PublishDir
  #error PublishDir is required: the dotnet publish output folder
#endif
#ifndef OutDir
  #define OutDir "."
#endif

#ifdef TestBuild
  ; Rehearsal identity: its own entry, folder, shortcuts and mutex, so it can never touch the real install.
  #define AppIdGuid "{{CA1169C9-C2EC-42F3-B41F-124B00B06108}"
  #define AppIdKey "{CA1169C9-C2EC-42F3-B41F-124B00B06108}_is1"
  #define InstallFolder "ProcureTest"
  #define DisplayName "RWC MM Tracker (Test)"
  #define MutexName "RWCMMTracker.Procure.Running.Test"
  #define SetupName "ProcureTest-" + AppVersion + "-win-x64-Setup"
#else
  #define AppIdGuid "{{D28CA17E-7F62-4BB9-ADB2-DA3D97CA9B67}"
  #define AppIdKey "{D28CA17E-7F62-4BB9-ADB2-DA3D97CA9B67}_is1"
  #define InstallFolder "Procure"
  #define DisplayName "RWC MM Tracker"
  #define MutexName "RWCMMTracker.Procure.Running"
  #define SetupName "Procure-" + AppVersion + "-win-x64-Setup"
#endif

[Setup]
AppId={#AppIdGuid}
AppName={#DisplayName}
AppVersion={#AppVersion}
AppVerName={#DisplayName} {#AppVersion}
VersionInfoVersion={#AppVersion}
UninstallDisplayName={#DisplayName}
UninstallDisplayIcon={app}\Procure.exe
DefaultDirName={localappdata}\Programs\{#InstallFolder}
UsePreviousAppDir=no
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutDir}
OutputBaseFilename={#SetupName}
SetupIconFile=..\..\Procure.App\Assets\appicon.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; Procure's own mutex decides when files may change; Windows' Restart Manager is not asked to close it.
; "<mutex>.Setup" is taken in [Code] (InitializeSetup / InitializeUninstall), not with SetupMutex: Inno takes
; that one only after InitializeSetup, too late for a copy opened while Setup is asking.
CloseApplications=no
RestartApplications=no

[Tasks]
; Checked by default, so the move from the old installer keeps a desktop shortcut (it replaces the old one).
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[InstallDelete]
; Old app files go first, so files a new version no longer ships don't linger. Only ever inside the fixed
; install folder (IsExpectedAppDir); the data folder is elsewhere.
Type: filesandordirs; Name: "{app}\*"; Check: IsExpectedAppDir

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\{#DisplayName}"; Filename: "{app}\Procure.exe"; WorkingDir: "{localappdata}"
Name: "{userdesktop}\{#DisplayName}"; Filename: "{app}\Procure.exe"; WorkingDir: "{localappdata}"; Tasks: desktopicon

[Run]
; --after-setup: Setup still holds its mutex here, and a copy started without the flag would leave (App.xaml.cs).
Filename: "{app}\Procure.exe"; Parameters: "--after-setup"; WorkingDir: "{localappdata}"; Flags: nowait; Check: IsUpdate
Filename: "{app}\Procure.exe"; Parameters: "--after-setup"; WorkingDir: "{localappdata}"; Description: "{cm:LaunchProgram,{#DisplayName}}"; Flags: nowait postinstall skipifsilent; Check: not IsUpdate

[Code]
function IsUpdate: Boolean;
begin
  Result := ExpandConstant('{param:PROCUREUPDATE|0}') = '1';
end;

function IsExpectedAppDir: Boolean;
begin
  Result := CompareText(RemoveBackslashUnlessRoot(ExpandConstant('{app}')),
    ExpandConstant('{localappdata}\Programs\{#InstallFolder}')) = 0;
end;

{ Waits for every running copy of Procure to close. An update waits up to a minute (the app is closing);
  after that, or straight away when someone runs Setup or the uninstaller by hand, it asks. Nothing is
  changed until then. Uninstalling shows its own message box (SuppressibleMsgBox is Setup-only). }
function ProcureClosed(Uninstalling: Boolean): Boolean;
var
  Tries: Integer;
  Text: String;
begin
  Tries := 0;
  if (not Uninstalling) and IsUpdate then
    while CheckForMutexes('{#MutexName}') and (Tries < 120) do
    begin
      Sleep(500);
      Tries := Tries + 1;
    end;
  Text := '{#DisplayName} is still open. Close every {#DisplayName} window, then click Retry.' + #13#10#13#10 +
    'Nothing has been changed yet.';
  while CheckForMutexes('{#MutexName}') do
  begin
    Log('Procure is still running.');
    if Uninstalling then
      Result := MsgBox(Text, mbError, MB_RETRYCANCEL) = IDRETRY
    else
      Result := SuppressibleMsgBox(Text, mbError, MB_RETRYCANCEL, IDCANCEL) = IDRETRY;
    if not Result then
      exit;
  end;
  Result := True;
end;

{ Never puts an older version over a newer one. }
function NotADowngrade: Boolean;
var
  Installed: String;
  InstalledPacked, ThisPacked: Int64;
begin
  Result := True;
  if not RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#AppIdKey}', 'DisplayVersion', Installed) then
    exit;
  if StrToVersion(Installed, InstalledPacked) and StrToVersion('{#AppVersion}', ThisPacked)
     and (ComparePackedVersion(InstalledPacked, ThisPacked) > 0) then
  begin
    Log('Version ' + Installed + ' is installed; not replacing it with {#AppVersion}.');
    SuppressibleMsgBox('{#DisplayName} ' + Installed + ' is already installed, which is newer than {#AppVersion}. Nothing was changed.',
      mbInformation, MB_OK, IDOK);
    Result := False;
  end;
end;

{ Setup and the uninstaller hold "<mutex>.Setup" while they run, so a copy opened meanwhile explains and
  leaves (App.xaml.cs), and two of them never run at once. }
function OnlySetupRunning(Uninstalling: Boolean): Boolean;
var
  Text: String;
begin
  Result := not CheckForMutexes('{#MutexName}.Setup');
  if Result then
  begin
    CreateMutex('{#MutexName}.Setup');
    exit;
  end;
  Text := 'Setup for {#DisplayName} is already running. Let it finish, then try again.';
  Log(Text);
  if Uninstalling then
    MsgBox(Text, mbError, MB_OK)
  else
    SuppressibleMsgBox(Text, mbError, MB_OK, IDOK);
end;

function InitializeSetup: Boolean;
begin
  Result := OnlySetupRunning(False) and NotADowngrade and ProcureClosed(False);
end;

{ The uninstaller removes nothing while a copy is open. }
function InitializeUninstall: Boolean;
begin
  Result := OnlySetupRunning(True) and ProcureClosed(True);
end;

{ The install folder is removed at the end, but Windows can still hold it for a moment (error 145), which
  left an empty folder behind. A hidden command waits a few seconds and removes it if, and only if, it is
  empty: rmdir without /s never deletes anything inside. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Dir: String;
  Code: Integer;
begin
  if CurUninstallStep <> usPostUninstall then
    exit;
  Dir := ExpandConstant('{localappdata}\Programs\{#InstallFolder}');
  if DirExists(Dir) and not RemoveDir(Dir) then
    Exec(ExpandConstant('{cmd}'), '/c ping -n 6 127.0.0.1 >nul & rmdir "' + Dir + '"', ExpandConstant('{sys}'),
      SW_HIDE, ewNoWait, Code);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not IsExpectedAppDir then
    Result := 'Setup can only install into ' + ExpandConstant('{localappdata}\Programs\{#InstallFolder}') + '.';
end;
