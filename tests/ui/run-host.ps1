# KEYCOFFER - UI 测试：后台启动宿主（默认隐藏窗口，不抢占桌面）。
# 用法: powershell -NoProfile -ExecutionPolicy Bypass -File tests\ui\run-host.ps1 -Exe <KeyCoffer.exe> -RunDir <dir> [-Port 9333] [-AutoLockMs 600000] ...
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$RunDir,
    [int]$Port = 9333,
    [double]$AutoLockMs = 600000,
    [int]$DialogMs = 0,
    [string]$DialogPath = '',
    [switch]$Visible,
    [switch]$DevTools
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $RunDir)) { New-Item -ItemType Directory -Force -Path $RunDir | Out-Null }
$run = (Resolve-Path -LiteralPath $RunDir).Path
$exePath = (Resolve-Path -LiteralPath $Exe).Path
foreach ($sub in @('data', 'backup', 'wv', 'logs')) {
    $p = Join-Path $run $sub
    if (-not (Test-Path -LiteralPath $p)) { New-Item -ItemType Directory -Force -Path $p | Out-Null }
}
$env:KEYCOFFER_DATA_DIR = Join-Path $run 'data'
$env:KEYCOFFER_BACKUP_DIR = Join-Path $run 'backup'
$env:KEYCOFFER_WEBVIEW_DIR = Join-Path $run 'wv'
$env:KEYCOFFER_LOG_FILE = Join-Path $run 'logs\host.log'
$env:KEYCOFFER_AUTO_LOCK_MS = [string]([long]$AutoLockMs)
if ($Port -gt 0) { $env:KEYCOFFER_DEBUG_PORT = [string]$Port } else { Remove-Item Env:\KEYCOFFER_DEBUG_PORT -ErrorAction SilentlyContinue }
if ($DialogMs -gt 0) { $env:KEYCOFFER_TEST_DIALOG_MS = [string]$DialogMs } else { Remove-Item Env:\KEYCOFFER_TEST_DIALOG_MS -ErrorAction SilentlyContinue }
if ($DialogPath) { $env:KEYCOFFER_TEST_DIALOG_PATH = $DialogPath } else { Remove-Item Env:\KEYCOFFER_TEST_DIALOG_PATH -ErrorAction SilentlyContinue }
if ($Visible) { Remove-Item Env:\KEYCOFFER_HIDE_WINDOW -ErrorAction SilentlyContinue } else { $env:KEYCOFFER_HIDE_WINDOW = '1' }
if ($DevTools) { $env:KEYCOFFER_DEVTOOLS = '1' } else { Remove-Item Env:\KEYCOFFER_DEVTOOLS -ErrorAction SilentlyContinue }
$proc = Start-Process -FilePath $exePath -WorkingDirectory (Split-Path -Parent $exePath) -PassThru `
    -RedirectStandardOutput (Join-Path $run 'logs\stdout.txt') -RedirectStandardError (Join-Path $run 'logs\stderr.txt')
$proc.Id | Out-File -Encoding ascii (Join-Path $run 'pid.txt')
Write-Output ("STARTED pid={0} run={1} port={2}" -f $proc.Id, $run, $Port)
