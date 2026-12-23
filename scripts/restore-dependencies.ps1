#requires -Version 5.1
<#
.SYNOPSIS
Download the pinned NuGet packages needed by build-core.ps1 and build-host.ps1.

.DESCRIPTION
Fetches packages from nuget.org into packages\nuget\<id>.<version> and does not
modify the global NuGet cache or any system configuration. Requires internet
access for the first run only; build afterwards is offline.

.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\restore-dependencies.ps1
#>
[CmdletBinding()]
param(
    [string]$Destination = ''
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $Root 'packages\nuget'
} elseif (-not [System.IO.Path]::IsPathRooted($Destination)) {
    $Destination = Join-Path (Get-Location).Path $Destination
}
New-Item -ItemType Directory -Force -Path $Destination | Out-Null

$Packages = @(
    @{ Id = 'microsoft.net.compilers.toolset'; Version = '5.13.0';     Check = 'tasks\net472\csc.exe' },
    @{ Id = 'microsoft.web.webview2';          Version = '1.0.4402.50'; Check = 'lib\net462\Microsoft.Web.WebView2.Core.dll' },
    @{ Id = 'newtonsoft.json';                 Version = '13.0.3';     Check = 'lib\net45\Newtonsoft.Json.dll' },
    @{ Id = 'libsodium';                       Version = '1.0.23';     Check = 'runtimes\win-x64\native\libsodium.dll' }
)

$Cache = Join-Path $Destination '_cache'
New-Item -ItemType Directory -Force -Path $Cache | Out-Null
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

foreach ($p in $Packages) {
    $name = '{0}.{1}' -f $p.Id, $p.Version
    $target = Join-Path $Destination $name
    $check = Join-Path $target $p.Check
    if (Test-Path -LiteralPath $check) {
        Write-Host ("[deps] present  {0}" -f $name)
        continue
    }
    if (Test-Path -LiteralPath $target) {
        # Incomplete extraction from an earlier attempt; only this dependency's build folder is replaced.
        Remove-Item -LiteralPath $target -Recurse -Force
    }
    $zip = Join-Path $Cache ($name + '.zip')
    if (-not (Test-Path -LiteralPath $zip)) {
        $url = 'https://api.nuget.org/v3-flatcontainer/{0}/{1}/{0}.{1}.nupkg' -f $p.Id, $p.Version
        Write-Host ("[deps] download {0}" -f $url)
        $oldProgress = $ProgressPreference
        $ProgressPreference = 'SilentlyContinue'
        try {
            Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing -TimeoutSec 180
        } finally {
            $ProgressPreference = $oldProgress
        }
    }
    Write-Host ("[deps] extract  {0}" -f $name)
    [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, $target)
    if (-not (Test-Path -LiteralPath $check)) {
        throw ("Package {0} is missing expected file {1}" -f $name, $p.Check)
    }
}

Write-Host ("[deps] OK -> {0}" -f $Destination)
