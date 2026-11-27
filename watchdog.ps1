# UPSGuard watchdog - the fallback launcher for a development checkout.
#
# The installed app registers its own exe instead: UPSGuard.exe --watchdog.
# That is a GUI-subsystem program, so the five-minute check never flashes a
# console window. This script exists for a source checkout, where there is no
# installed exe yet; it is not used by an installed copy.
#
# If the tray app has gone (crash, killed by something else), start it again, so
# outage detection does not silently stop until the next sign-in.
#
# It deliberately does nothing when the user chose Exit in the tray: that writes
# runtime\exit.requested, and the flag is cleared the next time the app really
# starts. "Exit" therefore means exit.
#
# Only the absence of the process is detected. A running-but-frozen app is not
# restarted, because telling "frozen" apart from "asleep" needs more guessing
# than it is worth here.
#
# -DryRun explains what it would do instead of starting anything, so the behaviour
# can be tested without touching a real app.

param(
    [switch]$DryRun,
    [string]$ProcessName = "UPSGuard"
)

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe = Join-Path $here "UPSGuard.exe"
$data = Join-Path $env:LOCALAPPDATA "UPSGuard"
$flag = Join-Path $data "runtime\exit.requested"
$log = Join-Path $data "logs\watchdog.log"

function Write-Note([string]$text) {
    if ($DryRun) { return }
    try {
        $folder = Split-Path -Parent $log
        if (-not (Test-Path $folder)) {
            New-Item -ItemType Directory -Path $folder -Force | Out-Null
        }
        Add-Content -Path $log -Value ("{0}  {1}" -f (Get-Date -Format "yyyy-MM-dd HH:mm:ss"), $text)
    }
    catch {
        # A watchdog must never fail because it could not write a log line.
    }
}

function Stop-With([string]$reason) {
    if ($DryRun) { Write-Output "skip=$reason" }
    exit 0
}

if (-not (Test-Path $exe)) {
    Write-Note "UPSGuard.exe is missing - nothing to start"
    Stop-With "no-exe"
}

if (Test-Path $flag) {
    # The user asked for it to stay closed.
    Stop-With "exit-requested"
}

$running = @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    Stop-With "running"
}

if ($DryRun) {
    Write-Output "would-start"
    exit 0
}

Write-Note "UPSGuard was not running - restarting it"
Start-Process -FilePath $exe -ArgumentList "--tray" -WindowStyle Hidden
