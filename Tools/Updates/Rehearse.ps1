<#
  Helpers for rehearsing the update path on one PC without touching the real install, settings or data.
  Dot-source it:   . Tools/Updates/Rehearse.ps1 -Work <scratch folder> -DbSource <a database copy to start from>

  Test identities only: Velopack package "ProcureMoveTest" (%LOCALAPPDATA%\ProcureMoveTest), the Inno test
  build (%LOCALAPPDATA%\Programs\ProcureTest, "RWC MM Tracker (Test)"), a local feed on http://localhost:8765
  signed with a test key, and PROCURE_APPDATA_DIR / PROCURE_DB_DIR pointing into -Work. Builds must be made
  with -p:ProcureTestBuild=true (only those honour the test variables).

  Cases (run in order, see docs/superpowers/plans/2026-12-19-netsparkle-inno-updates.md, Task 7):
    M1 move  9.9.0 (Velopack) -> 9.9.1 (Inno), old copy removed      M2 Inno -> Inno 9.9.1 -> 9.9.2
    M3 old copy kept when the database is inside it                   F1 bad signature
    F2 a second copy open                                             F3 slow close (> 90 s)
    F4 feed down / not published                                      F5 an everyday Debug build never asks
#>
param(
    [Parameter(Mandatory)][string]$Work,
    [string]$DbSource
)
$ErrorActionPreference = 'Stop'

$script:R = [ordered]@{
    Work       = $Work
    Keys       = Join-Path $Work 'keys'
    Feed       = Join-Path $Work 'feed'
    AppData    = Join-Path $Work 'appdata-r'
    Db         = Join-Path $Work 'rdb'
    Port       = 8765
    VeloRoot   = Join-Path $env:LOCALAPPDATA 'ProcureMoveTest'
    InnoRoot   = Join-Path $env:LOCALAPPDATA 'Programs\ProcureTest'
    Generator  = Join-Path $Work 'tools\netsparkle-generate-appcast.exe'
    Repo       = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
}
$R.Log = Join-Path $R.AppData 'crash.log'

function Assert-TestPath([string]$Path) {
    # Never let a helper act on the real install.
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $real = @((Join-Path $env:LOCALAPPDATA 'Procure'), (Join-Path $env:LOCALAPPDATA 'Programs\Procure'),
              (Join-Path $env:LOCALAPPDATA 'User Name')) | ForEach-Object { [IO.Path]::GetFullPath($_).TrimEnd('\') }
    foreach ($r in $real) { if ($full -ieq $r -or $full.StartsWith("$r\", 'OrdinalIgnoreCase')) { throw "Refusing to touch $Path (real install or data)." } }
}

function Set-RehearsalEnv([string]$DbDir = $R.Db) {
    $env:PROCURE_APPDATA_DIR = $R.AppData
    $env:PROCURE_DB_DIR = $DbDir
    $env:PROCURE_UPDATE_FEED = "http://localhost:$($R.Port)/appcast.xml"
    $env:PROCURE_UPDATE_PUBKEY = (Get-Content (Join-Path $R.Keys 'NetSparkle_Ed25519.pub') -Raw).Trim()
    Remove-Item Env:PROCURE_TEST_CLOSE_DELAY_S -ErrorAction SilentlyContinue
}

function Reset-RehearsalData {
    foreach ($d in $R.AppData, $R.Db) { Assert-TestPath $d; Remove-Item -Recurse -Force $d -ErrorAction SilentlyContinue; New-Item -ItemType Directory $d | Out-Null }
    if (-not $DbSource) { throw 'Pass -DbSource (a database copy) when dot-sourcing; a rehearsal on an empty database proves little.' }
    Copy-Item $DbSource (Join-Path $R.Db 'procure_tracker.db3')
}

function Publish-Feed([string]$Installer, [string]$Version) {
    New-Item -ItemType Directory -Force $R.Feed | Out-Null
    Get-ChildItem $R.Feed -File | Where-Object Name -ne 'server.log' | Remove-Item
    Copy-Item $Installer $R.Feed
    $env:SPARKLE_PRIVATE_KEY = (Get-Content (Join-Path $R.Keys 'NetSparkle_Ed25519.priv') -Raw).Trim()
    $env:SPARKLE_PUBLIC_KEY = (Get-Content (Join-Path $R.Keys 'NetSparkle_Ed25519.pub') -Raw).Trim()
    try {
        & (Join-Path $R.Repo 'Tools\Updates\New-AppCast.ps1') -Version $Version -Installer (Join-Path $R.Feed (Split-Path $Installer -Leaf)) `
            -OutDir $R.Feed -BaseUrl "http://localhost:$($R.Port)/" -AppPublicKey $env:SPARKLE_PUBLIC_KEY -Generator $R.Generator | Out-Host
    }
    finally { Remove-Item Env:SPARKLE_PRIVATE_KEY, Env:SPARKLE_PUBLIC_KEY -ErrorAction SilentlyContinue }
}

function Build-TestRelease([string]$Version) {
    # A test-flavour publish of the working tree, plus its Inno test installer.
    $pub = Join-Path $R.Work "pub-$Version"
    Remove-Item -Recurse -Force $pub -ErrorAction SilentlyContinue
    dotnet publish (Join-Path $R.Repo 'Procure.App\Procure.App.csproj') -f net10.0-windows10.0.19041.0 -c Release -p:Version=$Version `
        -p:RuntimeIdentifier=win-x64 --self-contained -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true `
        -p:ProcureTestBuild=true -o $pub -nologo -v q | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Publish $Version failed." }
    & (Join-Path $R.Repo 'Tools\Installer\Build-Installer.ps1') -Version $Version -PublishDir $pub -OutDir (Join-Path $R.Work 'inst') `
        -InnoDir (Join-Path $R.Work 'inno') -Test
}

function Get-FeedServer {
    Get-CimInstance Win32_Process -Filter "Name = 'python.exe'" |
        Where-Object { $_.CommandLine -match 'http\.server' -and $_.CommandLine -match " $($R.Port) " }
}

function Start-Feed {
    if (Get-FeedServer) { return }
    Start-Process python -ArgumentList '-I', '-m', 'http.server', $R.Port, '--bind', '127.0.0.1', '--directory', "`"$($R.Feed)`"" `
        -RedirectStandardError (Join-Path $R.Work 'feed-server.log') -RedirectStandardOutput (Join-Path $R.Work 'feed-server.out') -WindowStyle Hidden | Out-Null
    Start-Sleep 2
    if (-not (Get-FeedServer)) { throw 'The local feed server did not start.' }
}

function Stop-Feed { Get-FeedServer | ForEach-Object { Stop-Process -Id $_.ProcessId -Force } }

function Get-FeedRequests { if (Test-Path (Join-Path $R.Work 'feed-server.log')) { Get-Content (Join-Path $R.Work 'feed-server.log') | Where-Object { $_ -match '"GET ' } } }

function Get-LogSince([int]$Line) { if (Test-Path $R.Log) { @(Get-Content $R.Log | Select-Object -Skip $Line) } else { @() } }
function Get-LogLength { if (Test-Path $R.Log) { @(Get-Content $R.Log).Count } else { 0 } }

function Wait-Log([string]$Pattern, [int]$FromLine = 0, [int]$TimeoutSec = 180) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $hit = Get-LogSince $FromLine | Where-Object { $_ -match $Pattern } | Select-Object -First 1
        if ($hit) { return $hit }
        Start-Sleep 2
    }
    throw "Timed out after $TimeoutSec s waiting for '$Pattern' in $($R.Log)."
}

function Get-TestProcesses {
    Get-Process Procure -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -and ($_.Path.StartsWith($R.VeloRoot + '\', 'OrdinalIgnoreCase') -or $_.Path.StartsWith($R.InnoRoot + '\', 'OrdinalIgnoreCase'))
    }
}

function Stop-TestProcesses { Get-TestProcesses | ForEach-Object { Stop-Process -Id $_.Id -Force }; Start-Sleep 1 }

function Start-TestApp([string]$Exe) {
    Assert-TestPath $Exe
    # Every copy must run on the rehearsal's own folders (each shell starts without them: call Set-RehearsalEnv).
    foreach ($v in 'PROCURE_APPDATA_DIR', 'PROCURE_DB_DIR') {
        $val = [Environment]::GetEnvironmentVariable($v)
        if (-not $val -or -not [IO.Path]::GetFullPath($val).StartsWith([IO.Path]::GetFullPath($R.Work), 'OrdinalIgnoreCase')) {
            throw "$v is not set to a folder under $($R.Work) - call Set-RehearsalEnv first."
        }
    }
    Start-Process $Exe -WorkingDirectory $env:TEMP -PassThru
}

# --- UI Automation: no mouse or keyboard, just the controls' own patterns ---
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$script:UIA = [System.Windows.Automation.AutomationElement]

function Get-AppWindow([int]$ProcessId, [int]$TimeoutSec = 60) {
    $cond = New-Object System.Windows.Automation.PropertyCondition($UIA::ProcessIdProperty, $ProcessId)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $w = $UIA::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
        if ($w) { return $w }
        Start-Sleep 1
    }
    throw "No window for process $ProcessId."
}

function Find-Named($Root, [string]$Name, [int]$TimeoutSec = 30) {
    $cond = New-Object System.Windows.Automation.PropertyCondition($UIA::NameProperty, $Name)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $all = $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
        foreach ($e in $all) { if (-not $e.Current.IsOffscreen -and $e.Current.IsEnabled) { return $e } }
        Start-Sleep 1
    }
    throw "No enabled, visible '$Name' found."
}

function Invoke-Named($Root, [string]$Name, [int]$TimeoutSec = 30) {
    $e = Find-Named $Root $Name $TimeoutSec
    $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Get-VisibleTexts($Root) {
    $cond = New-Object System.Windows.Automation.PropertyCondition($UIA::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond) | Where-Object { -not $_.Current.IsOffscreen } | ForEach-Object { $_.Current.Name }
}

# --- Checks ---
function Get-ShortcutTargets([string]$Name = 'RWC MM Tracker (Test)') {
    $sh = New-Object -ComObject WScript.Shell
    foreach ($p in "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\$Name.lnk", (Join-Path ([Environment]::GetFolderPath('Desktop')) "$Name.lnk")) {
        [pscustomobject]@{ Link = $p; Target = $(if (Test-Path $p) { $sh.CreateShortcut($p).TargetPath } else { $null }) }
    }
}

function Get-RealState {
    $sh = New-Object -ComObject WScript.Shell
    $links = foreach ($p in "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\RWC MM Tracker.lnk", (Join-Path ([Environment]::GetFolderPath('Desktop')) 'RWC MM Tracker.lnk')) {
        if (Test-Path $p) { "$p -> $($sh.CreateShortcut($p).TargetPath) @$((Get-Item $p).LastWriteTime.ToString('s'))" } else { "$p MISSING" } }
    $reg = Get-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Procure -ErrorAction SilentlyContinue
    $data = Join-Path $env:LOCALAPPDATA 'User Name\com.companyname.procure\Data'
    [pscustomobject]@{
        Links = $links -join ' | '
        Velopack = "$($reg.DisplayVersion) $($reg.InstallLocation)"
        Current = (Get-Item (Join-Path $env:LOCALAPPDATA 'Procure\current\Procure.exe')).VersionInfo.FileVersion
        RealInno = Test-Path (Join-Path $env:LOCALAPPDATA 'Programs\Procure')
        DbWritten = (Get-Item (Join-Path $data 'procure_tracker.db3')).LastWriteTime.ToString('s')
        DataFiles = @(Get-ChildItem $data -File | Where-Object Name -notmatch '^crash').Count
    } | ConvertTo-Json -Compress
}

function Get-PrCount([string]$DbFile) {
    python -I -c "import sqlite3,sys; c=sqlite3.connect('file:'+sys.argv[1]+'?mode=ro', uri=True); print(c.execute('select count(*) from PurchaseRequisition').fetchone()[0])" $DbFile
}

function Test-DbIntact([string]$DbFile) {
    python -I -c "import sqlite3,sys; c=sqlite3.connect('file:'+sys.argv[1]+'?mode=ro', uri=True); print(c.execute('pragma quick_check').fetchone()[0])" $DbFile
}

function Remove-TestInstalls {
    Stop-TestProcesses
    if (Test-Path (Join-Path $R.InnoRoot 'unins000.exe')) {
        Start-Process (Join-Path $R.InnoRoot 'unins000.exe') -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait
    }
    if (Test-Path (Join-Path $R.VeloRoot 'Update.exe')) {
        Start-Process (Join-Path $R.VeloRoot 'Update.exe') -ArgumentList '--uninstall', '--silent' -Wait
    }
    Start-Sleep 3
}
