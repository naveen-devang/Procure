<#
  Puts Inno Setup's compiler in -Dir (portable mode: no registry, no uninstaller, no shortcuts) and prints
  the path to ISCC.exe. The download is checked against the SHA-256 GitHub publishes for that release
  (and the installer is signed by Pyrsys B.V., Inno Setup's publisher). Used locally and by the release workflow.
#>
param([Parameter(Mandatory)][string]$Dir)
$ErrorActionPreference = 'Stop'

$version = '7.1.1'
$sha256 = '8a5a6711c3766a6e5fb74f280ba0e3551e719ce94538d901fdbd1f8f9920b3f0'
$url = "https://github.com/jrsoftware/issrc/releases/download/is-$($version -replace '\.', '_')/innosetup-$version-x64.exe"

$iscc = Join-Path $Dir 'ISCC.exe'
# Inno's own files carry no version number, so the version installed here is recorded beside them.
$marker = Join-Path $Dir 'procure-inno-version.txt'
if (Test-Path $iscc) {
    if ((Test-Path $marker) -and (Get-Content $marker -Raw).Trim() -eq "$version $sha256") { return $iscc }
    throw "$Dir holds an Inno Setup that is not the pinned $version - empty it and run again."
}

$work = Join-Path ([IO.Path]::GetTempPath()) "inno-$version-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $setup = Join-Path $work "innosetup-$version-x64.exe"
    Invoke-WebRequest -Uri $url -OutFile $setup -UseBasicParsing
    $actual = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $sha256) { throw "Inno Setup download does not match the pinned SHA-256 (got $actual)." }

    New-Item -ItemType Directory -Force -Path $Dir | Out-Null
    $p = Start-Process -FilePath $setup -Wait -PassThru -ArgumentList @(
        '/PORTABLE=1', '/CURRENTUSER', '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOICONS', "/DIR=`"$Dir`"")
    if ($p.ExitCode -ne 0) { throw "Inno Setup's installer exited with $($p.ExitCode)." }
    if (-not (Test-Path $iscc)) { throw "ISCC.exe was not found in $Dir after installing." }
    Set-Content -Path $marker -Value "$version $sha256" -NoNewline
    return $iscc
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
