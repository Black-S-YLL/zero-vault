# ZERO VAULT Slim - Core/CLI build script (Roslyn csc.exe + .NET Framework 4.8 system assemblies)
# Usage: powershell.exe -NoProfile -ExecutionPolicy Bypass -File build-core.ps1
# Output: build\ZeroVault.Core.dll, zvcli.exe, Newtonsoft.Json.dll, libsodium.dll
# ASCII only on purpose: Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
$ErrorActionPreference = 'Stop'
$Slim = Split-Path -Parent $MyInvocation.MyCommand.Path
$Csc = Join-Path $Slim 'packages\nuget\microsoft.net.compilers.toolset.5.13.0\tasks\net472\csc.exe'
$Newtonsoft = Join-Path $Slim 'packages\nuget\newtonsoft.json.13.0.3\lib\net45\Newtonsoft.Json.dll'
$Sodium = Join-Path $Slim 'packages\nuget\libsodium.1.0.23\runtimes\win-x64\native\libsodium.dll'
$Fx = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$Out = Join-Path $Slim 'build'
$CoreSrc = Join-Path $Slim 'src\Core'
$CliSrc = Join-Path $Slim 'src\Cli'

foreach ($p in @($Csc, $Newtonsoft, $Sodium, $Fx)) {
    if (-not (Test-Path -LiteralPath $p)) { throw "missing build dependency: $p" }
}
New-Item -ItemType Directory -Force -Path $Out | Out-Null

$coreFiles = @(Get-ChildItem -LiteralPath $CoreSrc -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName })
if ($coreFiles.Count -eq 0) { throw 'no Core sources found' }

$commonRefs = @(
    "/r:$Fx\mscorlib.dll",
    "/r:$Fx\System.dll",
    "/r:$Fx\System.Core.dll",
    "/r:$Fx\System.Security.dll",
    "/r:$Newtonsoft"
)

$coreArgs = @('/nologo', '/noconfig', '/nostdlib+', '/target:library', '/platform:anycpu', '/optimize+', '/langversion:latest', '/warn:4') +
    @("/out:$Out\ZeroVault.Core.dll") + $commonRefs + $coreFiles
Write-Host "[build-core] compiling ZeroVault.Core.dll ($($coreFiles.Count) files)"
& $Csc @coreArgs
if ($LASTEXITCODE -ne 0) { throw "ZeroVault.Core.dll build failed (exit $LASTEXITCODE)" }

$cliFiles = @(Get-ChildItem -LiteralPath $CliSrc -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName })
$cliArgs = @('/nologo', '/noconfig', '/nostdlib+', '/target:exe', '/platform:anycpu', '/optimize+', '/langversion:latest', '/warn:4') +
    @("/out:$Out\zvcli.exe") + $commonRefs + @("/r:$Out\ZeroVault.Core.dll", "/r:$Fx\System.Xml.dll") + $cliFiles
Write-Host "[build-core] compiling zvcli.exe ($($cliFiles.Count) files)"
& $Csc @cliArgs
if ($LASTEXITCODE -ne 0) { throw "zvcli.exe build failed (exit $LASTEXITCODE)" }

Copy-Item -LiteralPath $Newtonsoft -Destination (Join-Path $Out 'Newtonsoft.Json.dll') -Force
Copy-Item -LiteralPath $Sodium -Destination (Join-Path $Out 'libsodium.dll') -Force

Write-Host '[build-core] OK:'
Get-ChildItem -LiteralPath $Out -File | ForEach-Object { Write-Host ("  {0}  {1} bytes" -f $_.Name, $_.Length) }
