<#
  Writes the signed update list for one release:
    pwsh Tools/Updates/New-AppCast.ps1 -Version 2.6.0 -Installer <Setup.exe> -OutDir <folder> -BaseUrl <download url ending in />
  Produces <OutDir>\appcast.xml and appcast.xml.signature, listing only this installer. The keys come from
  the SPARKLE_PRIVATE_KEY and SPARKLE_PUBLIC_KEY environment variables (GitHub secrets in the workflow);
  they are never passed on a command line or printed. Both signatures are checked before it returns, and
  the public key must be the one built into the app (-AppPublicKey), so a release can't be signed with a
  key the installed copies won't trust.
#>
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$OutDir,
    [Parameter(Mandatory)][string]$BaseUrl,
    [Parameter(Mandatory)][string]$AppPublicKey,
    [string]$Generator = 'netsparkle-generate-appcast'
)
$ErrorActionPreference = 'Stop'

if (-not $env:SPARKLE_PRIVATE_KEY -or -not $env:SPARKLE_PUBLIC_KEY) { throw 'SPARKLE_PRIVATE_KEY and SPARKLE_PUBLIC_KEY must be set.' }
if (-not $AppPublicKey) { throw 'The app has no update key (UpdateFeed.PublicKey is empty); add it before releasing.' }
if ($env:SPARKLE_PUBLIC_KEY.Trim() -ne $AppPublicKey.Trim()) { throw "SPARKLE_PUBLIC_KEY is not the key built into the app (UpdateFeed.PublicKey)." }
if (-not $BaseUrl.EndsWith('/')) { throw 'BaseUrl must end with /.' }
$Installer = (Resolve-Path $Installer).Path

# The generator makes an empty %LOCALAPPDATA%\netsparkle on every run; take it away again if it was not there before.
$nsDir = Join-Path $env:LOCALAPPDATA 'netsparkle'
$nsWasThere = Test-Path $nsDir
function Remove-GeneratorFolder {
    if (-not $nsWasThere -and (Test-Path $nsDir) -and -not (Get-ChildItem $nsDir -Force)) { Remove-Item $nsDir -Force }
}

# The generator lists every installer in a folder; give it a folder holding just this one.
$stage = Join-Path ([IO.Path]::GetTempPath()) "appcast-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    Copy-Item $Installer $stage
    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
    & $Generator --binaries $stage --ext exe --file-version $Version --appcast-output-directory $OutDir `
        --base-url $BaseUrl --product-name 'RWC MM Tracker' --os windows --human-readable `
        --description-tag "RWC MM Tracker $Version" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "The appcast generator failed ($LASTEXITCODE)." }
}
finally {
    Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
    Remove-GeneratorFolder
}

$appcast = Join-Path $OutDir 'appcast.xml'
$appcastSig = "$appcast.signature"
if (-not (Test-Path $appcast) -or -not (Test-Path $appcastSig)) { throw 'appcast.xml or its signature was not written.' }

[xml]$xml = Get-Content $appcast -Raw
$ns = @{ sparkle = 'http://www.andymatuschak.org/xml-namespaces/sparkle' }
$enclosures = @(Select-Xml -Xml $xml -XPath '//item/enclosure' -Namespace $ns)
if ($enclosures.Count -ne 1) { throw "appcast.xml should list exactly one installer, found $($enclosures.Count)." }
$enc = $enclosures[0].Node
$name = Split-Path $Installer -Leaf
if ($enc.url -ne "$BaseUrl$name") { throw "Download link is $($enc.url), expected $BaseUrl$name." }
$itemVersion = $enc.GetAttribute('version', $ns.sparkle)
if ($itemVersion -ne $Version) { throw "appcast.xml lists version '$itemVersion', expected $Version." }
$sig = $enc.GetAttribute('signature', $ns.sparkle)
if (-not $sig) { throw 'The installer has no signature in appcast.xml.' }

# Check both signatures with the public key alone, the way the app will.
function Test-Signature([string]$File, [string]$Signature) {
    $out = & $Generator --verify $File --signature $Signature 2>&1 | Out-String
    $code = $LASTEXITCODE
    Remove-GeneratorFolder
    return ($code -eq 0 -and $out -match 'valid' -and $out -notmatch 'not valid|invalid')
}
if (-not (Test-Signature $Installer $sig)) { throw 'The installer signature in appcast.xml does not verify.' }
if (-not (Test-Signature $appcast ((Get-Content $appcastSig -Raw).Trim()))) { throw 'appcast.xml.signature does not verify.' }
Write-Host "appcast.xml lists $name ($Version); both signatures verify."
