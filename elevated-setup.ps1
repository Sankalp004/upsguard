# UPSGuard elevated setup - run elevated (the tray menu triggers this through
# a UAC prompt). Registers or removes the scheduled tasks:
#
#   UPSGuard-StreamFix  - runs streamfix.ps1 on demand so the Telegram bot can
#                         kill misplaced stream helpers without UPSGuard itself
#                         needing to be elevated
#   UPSGuard-AutoStart  - launches UPSGuard --tray at logon with highest
#                         privileges (silent elevation: no UAC per logon)
#   UPSGuard-Boot       - launches UPSGuard --boot-check at startup and every
#                         five minutes, as SYSTEM, so the plug is watched before
#                         anyone signs in. --boot-check starts the long-lived
#                         --boot monitor only when the tray is not running.
#
# --Mode remove-all is also the uninstaller's cleanup path: it removes every
# task this app can create, the Run-key value, and the runtime request files.
# It self-elevates when needed because deleting a SYSTEM task requires admin.
#
# Everything created by the installer/app is listed in README.md under
# "What the installer changes". Keep that list and installer.iss in step.

param(
    [ValidateSet(
        "install-streamfix", "remove-streamfix",
        "install-autostart", "remove-autostart",
        "install-watchdog", "remove-watchdog",
        "install-boot", "remove-boot",
        "install-all", "remove-all"
    )]
    [string]$Mode = "install-streamfix",
    [string]$DataDir = "",
    [switch]$NoElevate
)

$ErrorActionPreference = "Continue"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe = Join-Path $here "UPSGuard.exe"
$worker = Join-Path $here "streamfix.ps1"
$result = Join-Path $here "elevated-setup-result.txt"
if (-not $DataDir) { $DataDir = Join-Path $env:LOCALAPPDATA "UPSGuard" }

function Test-Admin {
    # IsInRole(Administrator) can be true for a UAC-filtered token on some
    # systems, so trust the integrity SID instead: High (12288) is elevated.
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $high = $identity.Groups | Where-Object { $_.Value -eq "S-1-16-12288" }
    return [bool]$high
}

# Removing a SYSTEM task (and killing the SYSTEM monitor) needs admin. The
# uninstaller runs as the original user, so re-launch once through UAC and wait.
$needsAdmin = $Mode -in @("install-boot", "remove-boot", "install-all", "remove-all")
if ($needsAdmin -and -not (Test-Admin) -and -not $NoElevate) {
    $arguments = @(
        "-NoProfile", "-ExecutionPolicy", "Bypass",
        "-File", "`"$PSCommandPath`"",
        "-Mode", $Mode,
        "-DataDir", "`"$DataDir`"",
        "-NoElevate"
    )
    try {
        Remove-Item $result -Force -ErrorAction SilentlyContinue
        $child = Start-Process -FilePath "powershell.exe" -ArgumentList $arguments `
            -Verb RunAs -PassThru -Wait -WindowStyle Hidden
        $childCode = $child.ExitCode
        $childResult = if (Test-Path $result) { (Get-Content $result -Raw).Trim() } else { "" }
        # The child is the only one that can verify a SYSTEM task: a normal
        # token cannot even read its ACL-protected entry (schtasks says
        # "Access is denied", not "cannot find"). So trust the child's own
        # verification, and treat a missing result or any "=failed" as failure.
        if (-not $childResult) {
            "elevation-failed: no result from elevated child (exit $childCode)" |
                Set-Content $result
            exit 1
        }
        if ($childCode -ne 0 -or $childResult -match "=failed") {
            Set-Content -Path $result -Value $childResult
            exit 1
        }
        Set-Content -Path $result -Value $childResult
        exit 0
    }
    catch {
        "elevation-declined: $($_.Exception.Message)" | Set-Content $result
        exit 1
    }
}

$tasks = @()

function Install-StreamFix {
    if (-not (Test-Path $worker)) { return "StreamFix=skipped(no script)" }
    $action = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$worker`""
    & schtasks.exe /Create /TN "UPSGuard-StreamFix" /TR $action /SC ONCE /ST 00:00 /RL HIGHEST /F | Out-Null
    return "StreamFix=$LASTEXITCODE"
}

function Remove-StreamFix {
    & schtasks.exe /Delete /TN "UPSGuard-StreamFix" /F | Out-Null
    return "DelStreamFix=$LASTEXITCODE"
}

function Install-AutoStart {
    if (-not (Test-Path $exe)) { return "AutoStart=skipped(no exe)" }
    $action = "`"$exe`" --tray"
    & schtasks.exe /Create /TN "UPSGuard-AutoStart" /TR $action /SC ONLOGON /RL HIGHEST /F | Out-Null
    $code = $LASTEXITCODE
    # The task replaces the plain Run-key entry so the app does not start twice.
    Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" `
        -Name "UPSGuard" -ErrorAction SilentlyContinue
    return "AutoStart=$code"
}

function Remove-AutoStart {
    & schtasks.exe /Delete /TN "UPSGuard-AutoStart" /F | Out-Null
    return "DelAutoStart=$LASTEXITCODE"
}

function Install-Watchdog {
    if (-not (Test-Path $exe)) { return "Watchdog=skipped(no exe)" }
    $action = "`"$exe`" --watchdog"
    & schtasks.exe /Create /TN "UPSGuard-Watchdog" /TR $action /SC MINUTE /MO 5 /IT /F | Out-Null
    return "Watchdog=$LASTEXITCODE"
}

function Remove-Watchdog {
    & schtasks.exe /Delete /TN "UPSGuard-Watchdog" /F | Out-Null
    return "DelWatchdog=$LASTEXITCODE"
}

function Stop-SessionZeroMonitors {
    # A headless monitor left by an earlier build can hold the exe and the
    # per-session mutex, which blocks upgrades and hides the real owner. Only
    # session 0 (SYSTEM) is touched; the signed-in tray is left running.
    Get-Process -Name "UPSGuard" -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq 0 } |
        Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
    return "StoppedSession0"
}

function Install-Boot {
    if (-not (Test-Path $exe)) { return "Boot=skipped(no exe)" }
    if (-not (Test-Path $DataDir)) {
        New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
    }
    try {
        $action = New-ScheduledTaskAction -Execute $exe `
            -Argument "--boot-check --data `"$DataDir`"" -WorkingDirectory $here `
            -ErrorAction Stop
        $trigger = New-ScheduledTaskTrigger -AtStartup -ErrorAction Stop
        # No -RepetitionDuration: an empty duration means "repeat indefinitely",
        # which Task Scheduler accepts. [TimeSpan]::MaxValue serialises to
        # P99999999DT... and is rejected as out of range.
        $repeater = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5) `
            -RepetitionInterval (New-TimeSpan -Minutes 5) -ErrorAction Stop
        $trigger.Repetition = $repeater.Repetition
        $principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" `
            -LogonType ServiceAccount -RunLevel Highest -ErrorAction Stop
        $settings = New-ScheduledTaskSettingsSet `
            -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
            -StartWhenAvailable -MultipleInstances IgnoreNew `
            -ExecutionTimeLimit ([TimeSpan]::Zero) `
            -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) `
            -ErrorAction Stop
        Register-ScheduledTask -TaskName "UPSGuard-Boot" -Action $action `
            -Trigger $trigger -Principal $principal -Settings $settings `
            -Description "Watches the UPS plug before anyone signs in." `
            -Force -ErrorAction Stop | Out-Null
        # Clear a monitor from an older build; the task is already re-armed, so
        # it cannot be revived behind our back during the upgrade.
        Stop-SessionZeroMonitors | Out-Null
        if (-not (Get-ScheduledTask -TaskName "UPSGuard-Boot" -ErrorAction SilentlyContinue)) {
            return "Boot=failed: not registered"
        }
        return "Boot=ok"
    }
    catch {
        return "Boot=failed: $($_.Exception.Message)"
    }
}

function Remove-Boot {
    # Delete the trigger first so the five-minute check cannot revive the
    # monitor between these two steps.
    & schtasks.exe /Delete /TN "UPSGuard-Boot" /F | Out-Null
    Stop-SessionZeroMonitors | Out-Null
    $pidFile = Join-Path $DataDir "runtime\boot-monitor.json"
    if (Test-Path $pidFile) {
        try {
            $monitor = Get-Content $pidFile -Raw | ConvertFrom-Json
            if ($monitor.pid) {
                Stop-Process -Id ([int]$monitor.pid) -Force -ErrorAction SilentlyContinue
            }
        }
        catch { }
        Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
    }
    # Verify from this elevated context: a normal token cannot see the task.
    # Absent is the success condition here, including on a machine that never
    # installed it.
    if (Get-ScheduledTask -TaskName "UPSGuard-Boot" -ErrorAction SilentlyContinue) {
        return "DelBoot=failed: still registered"
    }
    return "DelBoot=ok"
}

function Stop-UPSGuard {
    # Includes the SYSTEM boot monitor when this script is elevated.
    Get-Process -Name "UPSGuard" -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
    return "Stopped"
}

function Remove-All {
    $done = @()
    $done += Remove-Boot
    $done += Remove-StreamFix
    $done += Remove-AutoStart
    $done += Remove-Watchdog
    Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" `
        -Name "UPSGuard" -ErrorAction SilentlyContinue
    $done += "RunKey=removed"
    $done += Stop-UPSGuard
    # Stale ownership files would otherwise confuse a later reinstall.
    $runtime = Join-Path $DataDir "runtime"
    foreach ($name in @(
        "boot-monitor.json", "tray-app.json", "takeover.request",
        "exit.requested", "show.request", "reload.request", "last-version.txt"
    )) {
        Remove-Item (Join-Path $runtime $name) -Force -ErrorAction SilentlyContinue
    }
    return $done
}

switch -Wildcard ($Mode) {
    "install-streamfix" { $tasks += Install-StreamFix }
    "remove-streamfix"  { $tasks += Remove-StreamFix }
    "install-autostart" { $tasks += Install-AutoStart }
    "remove-autostart"  { $tasks += Remove-AutoStart }
    "install-watchdog"  { $tasks += Install-Watchdog }
    "remove-watchdog"   { $tasks += Remove-Watchdog }
    "install-boot"      { $tasks += Install-Boot }
    "remove-boot"       { $tasks += Remove-Boot }
    "install-all"       { $tasks += Install-StreamFix; $tasks += Install-AutoStart; $tasks += Install-Boot }
    "remove-all"        { $tasks += Remove-All }
}

$tasks -join " " | Set-Content $result
$tasks -join " "
# A nonzero exit lets the caller fail loudly even if it only reads the code.
if (($tasks -join " ") -match "=failed") { exit 1 }
exit 0
