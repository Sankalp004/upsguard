# Verifies that an uninstall left nothing behind.
#
# This file is a development aid: it is NOT installed and NOT run by the
# uninstaller. Run it after uninstalling UPSGuard:
#
#   powershell -ExecutionPolicy Bypass -File tools\verify_cleanup.ps1
#
# Exit code 0 = clean, 1 = leftovers (listed). It checks the same inventory as
# README.md, section "What the installer changes".

$ErrorActionPreference = "Continue"
$leftovers = @()

$tasks = @(
    "UPSGuard-Boot",
    "UPSGuard-Watchdog",
    "UPSGuard-AutoStart",
    "UPSGuard-StreamFix"
)
foreach ($name in $tasks) {
    $task = Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
    if ($task) { $leftovers += "scheduled task: $name" }
}

$run = Get-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" `
    -Name "UPSGuard" -ErrorAction SilentlyContinue
if ($run) { $leftovers += "Run-key value: HKCU\...\Run\UPSGuard" }

$program = Join-Path $env:LOCALAPPDATA "Programs\UPSGuard"
if (Test-Path $program) { $leftovers += "program folder: $program" }

$data = Join-Path $env:LOCALAPPDATA "UPSGuard"
if (Test-Path $data) { $leftovers += "data folder: $data" }

$running = @(Get-Process -Name "UPSGuard" -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    $leftovers += "running process: UPSGuard (pid $($running.Id -join ', '))"
}

if ($leftovers.Count -eq 0) {
    Write-Host "UPSGuard cleanup verified: no tasks, keys, folders or processes left." -ForegroundColor Green
    exit 0
}

Write-Host "UPSGuard leftovers found:" -ForegroundColor Red
$leftovers | ForEach-Object { Write-Host "  - $_" -ForegroundColor Yellow }
exit 1
