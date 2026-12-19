<#
  Makes the update signing key. Run it ONCE, yourself:
    pwsh Tools/Updates/New-UpdateKey.ps1
  It:
    - writes the key pair to %USERPROFILE%\ProcureKeys (outside the repo). Back that folder up offline
      (a USB stick or a password manager). Never share it or commit it;
    - puts the public key into Procure.Core/Utilities/UpdateInstallRules.cs (UpdateFeed.PublicKey);
    - stores both halves as the GitHub secrets SPARKLE_PRIVATE_KEY and SPARKLE_PUBLIC_KEY (needs `gh auth login`).
  The private key is never printed or put on a command line. It refuses to run when a key already exists:
  a new key would stop every installed copy from accepting updates.
#>
param(
    [string]$KeyDir = (Join-Path $env:USERPROFILE 'ProcureKeys'),
    [string]$Repo = 'naveen-devang/Procure',
    [switch]$SkipGitHub,
    [switch]$SkipSource
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$source = Join-Path $root 'Procure.Core\Utilities\UpdateInstallRules.cs'
$KeyDir = [IO.Path]::GetFullPath($KeyDir)
$priv = Join-Path $KeyDir 'NetSparkle_Ed25519.priv'
$pub = Join-Path $KeyDir 'NetSparkle_Ed25519.pub'

if ($KeyDir.StartsWith($root, 'OrdinalIgnoreCase')) { throw "Keep the keys outside the repo, not in $KeyDir." }
if ((Test-Path $priv) -or (Test-Path $pub)) { throw "A key already exists in $KeyDir. Making another would stop installed copies accepting updates." }
$text = [IO.File]::ReadAllText($source)
$slot = [regex]::Match($text, 'public const string PublicKey = "([^"]*)";').Groups[1]
if (-not $slot.Success) { throw "UpdateFeed.PublicKey not found in $source." }
if (-not $SkipSource -and $slot.Value) { throw 'The app already has an update key. Changing it needs a planned key change, not this script.' }

$gen = (Get-Command netsparkle-generate-appcast -ErrorAction SilentlyContinue).Source
if (-not $gen) {
    $tools = Join-Path ([IO.Path]::GetTempPath()) 'procure-appcast-tool'
    dotnet tool install NetSparkleUpdater.Tools.AppCastGenerator --version 2.9.0 --tool-path $tools | Out-Null
    $gen = Join-Path $tools 'netsparkle-generate-appcast.exe'
    if (-not (Test-Path $gen)) { throw 'Could not install the NetSparkle key tool (dotnet tool install failed).' }
}

New-Item -ItemType Directory -Force -Path $KeyDir | Out-Null
# Keys already in these variables would be reported instead of new ones being made.
Remove-Item Env:SPARKLE_PRIVATE_KEY, Env:SPARKLE_PUBLIC_KEY -ErrorAction SilentlyContinue
$nsDir = Join-Path $env:LOCALAPPDATA 'netsparkle'   # the tool makes this, empty, on every run
$nsWasThere = Test-Path $nsDir
& $gen --generate-keys --key-path $KeyDir | Out-Null   # its output is not shown: keep the private key off the screen
if (-not $nsWasThere -and (Test-Path $nsDir) -and -not (Get-ChildItem $nsDir -Force)) { Remove-Item $nsDir -Force }
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $priv) -or -not (Test-Path $pub)) { throw 'Making the key failed.' }
$publicKey = (Get-Content $pub -Raw).Trim()

if (-not $SkipSource) {
    $text = $text.Substring(0, $slot.Index) + $publicKey + $text.Substring($slot.Index + $slot.Length)
    [IO.File]::WriteAllText($source, $text)
}

if (-not $SkipGitHub) {
    (Get-Content $priv -Raw).Trim() | gh secret set SPARKLE_PRIVATE_KEY --repo $Repo
    if ($LASTEXITCODE -ne 0) { throw "Setting SPARKLE_PRIVATE_KEY failed. Run 'gh auth login', then: gh secret set SPARKLE_PRIVATE_KEY --repo $Repo < `"$priv`"" }
    $publicKey | gh secret set SPARKLE_PUBLIC_KEY --repo $Repo
    if ($LASTEXITCODE -ne 0) { throw "Setting SPARKLE_PUBLIC_KEY failed. Run: gh secret set SPARKLE_PUBLIC_KEY --repo $Repo < `"$pub`"" }
}

"Update key made."
"  Key folder - back it up offline, never share it: $KeyDir"
"  Public key (safe to share): $publicKey"
"  Put into UpdateInstallRules.cs: $(-not $SkipSource)"
"  GitHub secrets SPARKLE_PRIVATE_KEY + SPARKLE_PUBLIC_KEY set: $(-not $SkipGitHub)"
