# ZERO VAULT - Native Host (WinForms + WebView2) build script
# Toolchain: Roslyn csc.exe + .NET Framework 4.8 system assemblies (same as build-core.ps1).
# Usage (production):
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File build-host.ps1
#   (requires build\ZeroVault.Core.dll, produced by build-core.ps1; or pass -CoreDll <path>)
# Usage (UI-only verification against the deterministic stub core, never for release):
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File build-host.ps1 -StubCore
# Output:
#   default      -> build\host\{ZeroVault.exe, ZeroVault.Core.dll, libsodium.dll, Newtonsoft.Json.dll,
#                   Microsoft.Web.WebView2.Core.dll, Microsoft.Web.WebView2.WinForms.dll, WebView2Loader.dll, wwwroot\...}
#   -StubCore    -> tests\ui\stub\bin\host\... (contains the stub ZeroVault.Core.dll; DO NOT SHIP)
param(
    [switch]$StubCore,
    [string]$CoreDll = '',
    [string]$OutDir = '',
    [switch]$NoRuntimeCopy
)
$ErrorActionPreference = 'Stop'

$Slim = Split-Path -Parent $MyInvocation.MyCommand.Path
$Csc = Join-Path $Slim 'packages\nuget\microsoft.net.compilers.toolset.5.13.0\tasks\net472\csc.exe'
$Newtonsoft = Join-Path $Slim 'packages\nuget\newtonsoft.json.13.0.3\lib\net45\Newtonsoft.Json.dll'
$Sodium = Join-Path $Slim 'packages\nuget\libsodium.1.0.23\runtimes\win-x64\native\libsodium.dll'
$Wv2Dir = Join-Path $Slim 'packages\nuget\microsoft.web.webview2.1.0.4402.50\lib\net462'
$Wv2Core = Join-Path $Wv2Dir 'Microsoft.Web.WebView2.Core.dll'
$Wv2WinForms = Join-Path $Wv2Dir 'Microsoft.Web.WebView2.WinForms.dll'
$Wv2Loader = Join-Path $Slim 'packages\nuget\microsoft.web.webview2.1.0.4402.50\runtimes\win-x64\native\WebView2Loader.dll'
$Fx = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$AppSrc = Join-Path $Slim 'src\App'
$WwwRoot = Join-Path $Slim 'wwwroot'
$AppIcon = Join-Path $Slim 'assets\zero-vault.ico'
$StubSrc = Join-Path $Slim 'tests\ui\stub\StubCore.cs'
$StubBin = Join-Path $Slim 'tests\ui\stub\bin'

foreach ($p in @($Csc, $Newtonsoft, $Wv2Core, $Wv2WinForms, $Wv2Loader, $Fx, $AppSrc, $WwwRoot, $AppIcon)) {
    if (-not (Test-Path -LiteralPath $p)) { throw "Missing build dependency: $p" }
}
if (-not (Test-Path -LiteralPath (Join-Path $WwwRoot 'bridge.js'))) { throw "Missing wwwroot\bridge.js" }

$Define = ''
if ($StubCore) {
    # UI test build: compile the stub Core into tests\ui\stub\bin and put the exe next to it.
    if (-not (Test-Path -LiteralPath $StubSrc)) { throw "Missing stub core: $StubSrc" }
    New-Item -ItemType Directory -Force -Path $StubBin | Out-Null
    $coreOut = Join-Path $StubBin 'ZeroVault.Core.dll'
    $stubArgs = @('/nologo', '/noconfig', '/nostdlib+', '/target:library', '/platform:x64', '/optimize+', '/langversion:latest', '/warn:4',
        '/define:STUB_CORE', "/out:$coreOut") +
        @("/r:$Fx\mscorlib.dll", "/r:$Fx\System.dll", "/r:$Fx\System.Core.dll", "/r:$Newtonsoft") +
        @($StubSrc)
    Write-Host "[build-host] compiling stub ZeroVault.Core.dll"
    & $Csc @stubArgs
    if ($LASTEXITCODE -ne 0) { throw "Stub Core compile failed (exit $LASTEXITCODE)" }
    $CoreDll = $coreOut
    $Define = '/define:STUB_CORE'
    if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $StubBin 'host' }
}
else {
    if ([string]::IsNullOrWhiteSpace($CoreDll)) {
        $candidate = Join-Path $Slim 'build\ZeroVault.Core.dll'
        if (Test-Path -LiteralPath $candidate) { $CoreDll = $candidate }
        else { throw "ZeroVault.Core.dll not found. Run build-core.ps1 first, or pass -CoreDll <path>, or use -StubCore for UI-only tests." }
    }
    $CoreDll = (Resolve-Path -LiteralPath $CoreDll).Path
    if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $Slim 'build\host' }
}
if (-not [System.IO.Path]::IsPathRooted($OutDir)) { $OutDir = Join-Path (Get-Location).Path $OutDir }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$appFiles = Get-ChildItem -LiteralPath $AppSrc -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName }
if (-not $appFiles -or $appFiles.Count -eq 0) { throw 'No App sources found' }
$manifest = Join-Path $AppSrc 'app.manifest'

$refs = @(
    "/r:$Fx\mscorlib.dll",
    "/r:$Fx\System.dll",
    "/r:$Fx\System.Core.dll",
    "/r:$Fx\System.Drawing.dll",
    "/r:$Fx\System.Windows.Forms.dll",
    "/r:$Fx\System.Security.dll",
    "/r:$Fx\System.Xml.dll",
    "/r:$Newtonsoft",
    "/r:$Wv2Core",
    "/r:$Wv2WinForms",
    "/r:$CoreDll"
)
$manifestArg = '/win32manifest:' + $manifest
$iconArg = '/win32icon:' + $AppIcon
$iconResourceArg = '/resource:' + $AppIcon + ',ZeroVault.App.app.ico'
$appArgs = @('/nologo', '/noconfig', '/nostdlib+', '/target:winexe', '/platform:x64', '/optimize+', '/langversion:latest', '/warn:4',
    $manifestArg, $iconArg, $iconResourceArg, "/out:$OutDir\ZeroVault.exe") + $refs + $appFiles
if ($Define) { $appArgs += $Define }
Write-Host "[build-host] compiling ZeroVault.exe ($($appFiles.Count) files, stub=$StubCore)"
& $Csc @appArgs
if ($LASTEXITCODE -ne 0) { throw "ZeroVault.exe compile failed (exit $LASTEXITCODE)" }

if (-not $NoRuntimeCopy) {
    Copy-Item -LiteralPath $CoreDll -Destination (Join-Path $OutDir 'ZeroVault.Core.dll') -Force
    Copy-Item -LiteralPath $Newtonsoft -Destination (Join-Path $OutDir 'Newtonsoft.Json.dll') -Force
    Copy-Item -LiteralPath $Wv2Core -Destination (Join-Path $OutDir 'Microsoft.Web.WebView2.Core.dll') -Force
    Copy-Item -LiteralPath $Wv2WinForms -Destination (Join-Path $OutDir 'Microsoft.Web.WebView2.WinForms.dll') -Force
    Copy-Item -LiteralPath $Wv2Loader -Destination (Join-Path $OutDir 'WebView2Loader.dll') -Force
    if (-not $StubCore) {
        if (-not (Test-Path -LiteralPath $Sodium)) { throw "Missing libsodium: $Sodium" }
        Copy-Item -LiteralPath $Sodium -Destination (Join-Path $OutDir 'libsodium.dll') -Force
    }
    $wwwOut = Join-Path $OutDir 'wwwroot'
    if (Test-Path -LiteralPath $wwwOut) { Remove-Item -LiteralPath $wwwOut -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $wwwOut | Out-Null
    Copy-Item -LiteralPath (Join-Path $WwwRoot 'index.html') -Destination $wwwOut -Force
    Copy-Item -LiteralPath (Join-Path $WwwRoot 'app.js') -Destination $wwwOut -Force
    Copy-Item -LiteralPath (Join-Path $WwwRoot 'styles.css') -Destination $wwwOut -Force
    Copy-Item -LiteralPath (Join-Path $WwwRoot 'bridge.js') -Destination $wwwOut -Force
    Copy-Item -LiteralPath (Join-Path $WwwRoot 'assets') -Destination $wwwOut -Recurse -Force
    # Never ship sources or stray files inside wwwroot.
    Get-ChildItem -LiteralPath $OutDir -File | Where-Object { $_.Extension -in @('.cs', '.pdb', '.xml') } | Remove-Item -Force -ErrorAction SilentlyContinue
}

Write-Host '[build-host] OK:'
Get-ChildItem -LiteralPath $OutDir | ForEach-Object {
    if ($_.PSIsContainer) { Write-Host ("  {0}\  (dir)" -f $_.Name) }
    else { Write-Host ("  {0}  {1} bytes" -f $_.Name, $_.Length) }
}
