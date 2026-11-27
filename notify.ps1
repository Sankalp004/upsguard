# UPSGuard notification: tray balloon (shows in the Action Center) plus a beep.
# Kept dependency-free on purpose - no modules to install.
param(
    [Parameter(Mandatory = $true)][string]$Title,
    [Parameter(Mandatory = $true)][string]$Message,
    [ValidateSet('Info', 'Warning', 'Error')][string]$Level = 'Warning',
    [int]$BeepSeconds = 0,
    [int]$LifetimeSeconds = 15
)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$icon = switch ($Level) {
    'Error' { [System.Drawing.SystemIcons]::Error }
    'Warning' { [System.Drawing.SystemIcons]::Warning }
    default { [System.Drawing.SystemIcons]::Information }
}

$balloon = switch ($Level) {
    'Error' { [System.Windows.Forms.ToolTipIcon]::Error }
    'Warning' { [System.Windows.Forms.ToolTipIcon]::Warning }
    default { [System.Windows.Forms.ToolTipIcon]::Info }
}

$notifier = New-Object System.Windows.Forms.NotifyIcon
$notifier.Icon = $icon
$notifier.Visible = $true
$notifier.BalloonTipTitle = $Title
$notifier.BalloonTipText = $Message
$notifier.BalloonTipIcon = $balloon
$notifier.ShowBalloonTip([Math]::Max(5000, $LifetimeSeconds * 1000))

if ($BeepSeconds -gt 0) {
    $until = (Get-Date).AddSeconds($BeepSeconds)
    while ((Get-Date) -lt $until) {
        try { [console]::Beep(880, 250) } catch { }
        Start-Sleep -Milliseconds 350
        try { [console]::Beep(660, 250) } catch { }
        Start-Sleep -Milliseconds 500
    }
}

Start-Sleep -Seconds ([Math]::Max(6, $LifetimeSeconds))
$notifier.Visible = $false
$notifier.Dispose()
