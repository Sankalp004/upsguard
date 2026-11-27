# Builds dist\UPSGuard\UPSGuard.exe (self-contained, no Python needed on target).
# Then use installer.iss + Inno Setup to produce the setup program.
param(
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$iscc = @(
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe',
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $found = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($found) { $iscc = $found.Source }
}

Push-Location $root
try {
    Write-Host '==> Generating icon' -ForegroundColor Cyan
    python "$root\tools\make_icon.py"

    Write-Host '==> Building UPSGuard.exe with PyInstaller' -ForegroundColor Cyan
    python -m PyInstaller `
        --noconfirm --clean --windowed `
        --name UPSGuard `
        --icon "$root\assets\upsguard.ico" `
        --add-data "$root\notify.ps1;." `
        --add-data "$root\config.json;." `
        --hidden-import pystray._win32 `
        --distpath "$root\dist" `
        --workpath "$root\build" `
        --specpath "$root\build" `
        "$root\app.py"
    if ($LASTEXITCODE -ne 0) { throw "PyInstaller failed with $LASTEXITCODE" }

    $exe = Join-Path $root 'dist\UPSGuard\UPSGuard.exe'
    if (-not (Test-Path $exe)) { throw "Expected $exe" }
    Write-Host "==> Built $exe" -ForegroundColor Green

    if ($SkipInstaller) { return }

    if (-not $iscc) {
        Write-Warning 'Inno Setup (ISCC.exe) not found - skipping the installer.'
        Write-Host 'Install it with: winget install JRSoftware.InnoSetup' -ForegroundColor Yellow
        return
    }

    Write-Host '==> Compiling installer' -ForegroundColor Cyan
    & $iscc "$root\installer.iss"
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed with $LASTEXITCODE" }

    Get-ChildItem "$root\dist\UPSGuard-Setup-*.exe" |
        ForEach-Object { Write-Host "==> Installer: $($_.FullName) ($([math]::Round($_.Length/1MB,1)) MB)" -ForegroundColor Green }
}
finally {
    Pop-Location
}
