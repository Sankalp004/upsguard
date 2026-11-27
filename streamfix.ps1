# Runs as the installing user with highest privileges via the
# UPSGuard-StreamFix scheduled task (registered by elevated-setup.ps1).
# Kills sunshine*helper processes that are NOT in the console session and
# writes what it did to streamfix-result.txt next to this script.

$ErrorActionPreference = "SilentlyContinue"
$ResultFile = Join-Path $PSScriptRoot "streamfix-result.txt"

function Get-ConsoleSessionId {
    foreach ($line in (qwinsta 2>$null)) {
        if ($line -notmatch "console") { continue }
        $parts = ($line -replace ">", " ") -split "\s+" | Where-Object { $_ }
        foreach ($token in $parts) {
            if ($token -match "^\d+$") { return [int]$token }
        }
    }
    # Fallback: the session sunshine.exe itself lives in.
    $sun = Get-Process -Name "sunshine" -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($sun) { return [int]$sun.SessionId }
    return $null
}

$consoleId = Get-ConsoleSessionId
$killed = New-Object System.Collections.Generic.List[string]

Get-CimInstance Win32_Process -Filter "Name LIKE 'sunshine%helper%'" |
    ForEach-Object {
        if ($null -ne $consoleId -and $_.SessionId -ne $consoleId) {
            Stop-Process -Id $_.ProcessId -Force
            $killed.Add("$($_.Name) pid $($_.ProcessId) session $($_.SessionId)")
        }
    }

if ($killed.Count -gt 0) {
    $killed -join "`n" | Set-Content $ResultFile
} else {
    "none" | Set-Content $ResultFile
}
exit 0
