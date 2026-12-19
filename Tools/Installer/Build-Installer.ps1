<#
  Builds the installer from a dotnet publish folder:
    pwsh Tools/Installer/Build-Installer.ps1 -Version 2.6.0 -PublishDir <publish> -OutDir <out> [-InnoDir <dir>] [-Test]
  -Test makes the rehearsal installer ("RWC MM Tracker (Test)", Programs\ProcureTest), for a test build only.
  Prints the installer's path.
#>
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory)][string]$OutDir,
    [string]$InnoDir = (Join-Path ([IO.Path]::GetTempPath()) 'inno-setup-7.1.1'),
    [switch]$Test
)
$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must look like 2.6.0 (got '$Version')." }
$PublishDir = (Resolve-Path $PublishDir).Path
if (-not (Test-Path (Join-Path $PublishDir 'Procure.exe'))) { throw "No Procure.exe in $PublishDir." }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path

$iscc = & (Join-Path $PSScriptRoot 'Get-Inno.ps1') -Dir $InnoDir
$defines = @("/DAppVersion=$Version", "/DPublishDir=$PublishDir", "/DOutDir=$OutDir")
if ($Test) { $defines += '/DTestBuild=1' }

& $iscc /Qp @defines (Join-Path $PSScriptRoot 'Procure.iss') | Out-Host   # keep the compiler's text out of the return value
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE." }

$name = if ($Test) { "ProcureTest-$Version-win-x64-Setup.exe" } else { "Procure-$Version-win-x64-Setup.exe" }
$installer = Join-Path $OutDir $name
if (-not (Test-Path $installer)) { throw "Expected $installer was not produced." }
return $installer
