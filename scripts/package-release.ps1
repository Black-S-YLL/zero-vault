#requires -Version 5.1
<#
.SYNOPSIS
Assemble the portable ZERO VAULT folder and a versioned zip from local build output.

.DESCRIPTION
Run restore-dependencies.ps1, build-core.ps1 and build-host.ps1 first.
This script only writes under release\ (or -OutDir). It never touches user data
or the global NuGet cache.

.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\package-release.ps1
#>
[CmdletBinding()]
param(
    [string]$Version = '4.0.1',
    [string]$OutDir = ''
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $Root 'release'
} elseif (-not [System.IO.Path]::IsPathRooted($OutDir)) {
    $OutDir = Join-Path (Get-Location).Path $OutDir
}

$BuildCore = Join-Path $Root 'build'
$BuildHost = Join-Path $Root 'build\host'
$Required = @(
    (Join-Path $BuildHost 'ZeroVault.exe'),
    (Join-Path $BuildHost 'ZeroVault.Core.dll'),
    (Join-Path $BuildHost 'Newtonsoft.Json.dll'),
    (Join-Path $BuildHost 'WebView2Loader.dll'),
    (Join-Path $BuildHost 'Microsoft.Web.WebView2.Core.dll'),
    (Join-Path $BuildHost 'Microsoft.Web.WebView2.WinForms.dll'),
    (Join-Path $BuildHost 'libsodium.dll'),
    (Join-Path $BuildHost 'wwwroot\index.html'),
    (Join-Path $BuildCore 'zvcli.exe'),
    (Join-Path $BuildCore 'ZeroVault.Core.dll'),
    (Join-Path $BuildCore 'Newtonsoft.Json.dll'),
    (Join-Path $BuildCore 'libsodium.dll')
)
foreach ($f in $Required) {
    if (-not (Test-Path -LiteralPath $f)) {
        throw ("Missing build output: {0}. Run build-core.ps1 and build-host.ps1 first." -f $f)
    }
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$AppOut = Join-Path $OutDir 'ZeroVault'
if (Test-Path -LiteralPath $AppOut) {
    Remove-Item -LiteralPath $AppOut -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $AppOut | Out-Null

# Portable app payload produced by build-host.ps1 (host + production Core + wwwroot).
Get-ChildItem -LiteralPath $BuildHost -Force | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $AppOut -Recurse -Force
}

# Bundled zero-zone CLI. It deliberately ships only the files it needs.
$CliDir = Join-Path $AppOut 'cli'
New-Item -ItemType Directory -Force -Path $CliDir | Out-Null
foreach ($name in @('zvcli.exe', 'ZeroVault.Core.dll', 'Newtonsoft.Json.dll', 'libsodium.dll')) {
    Copy-Item -LiteralPath (Join-Path $BuildCore $name) -Destination (Join-Path $CliDir $name) -Force
}
$launcher = "@echo off`r`n`"%~dp0zvcli.exe`" %*`r`nexit /b %ERRORLEVEL%`r`n"
[System.IO.File]::WriteAllText((Join-Path $CliDir 'zerovault.cmd'), $launcher, [System.Text.Encoding]::ASCII)

# Licenses and portable quick-start.
$LicenseOut = Join-Path $AppOut 'licenses'
New-Item -ItemType Directory -Force -Path $LicenseOut | Out-Null
Get-ChildItem -LiteralPath (Join-Path $Root 'licenses') -File | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $LicenseOut $_.Name) -Force
}
Copy-Item -LiteralPath (Join-Path $Root 'LICENSE') -Destination (Join-Path $AppOut 'LICENSE') -Force
if (Test-Path -LiteralPath (Join-Path $Root 'README.md')) {
    Copy-Item -LiteralPath (Join-Path $Root 'README.md') -Destination (Join-Path $AppOut 'README.txt') -Force
}

$ZipName = "ZeroVault-v$Version-win-x64.zip"
$ZipPath = Join-Path $OutDir $ZipName
if (Test-Path -LiteralPath $ZipPath) {
    Remove-Item -LiteralPath $ZipPath -Force
}
[System.IO.Compression.ZipFile]::CreateFromDirectory($AppOut, $ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $true)

$hash = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$bytes = (Get-Item -LiteralPath $ZipPath).Length
Write-Host ("[package] app folder : {0}" -f $AppOut)
Write-Host ("[package] zip        : {0} ({1} bytes)" -f $ZipPath, $bytes)
Write-Host ("[package] sha256     : {0}" -f $hash)
