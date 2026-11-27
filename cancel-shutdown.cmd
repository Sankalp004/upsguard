@echo off
REM Aborts a pending UPSGuard shutdown (and any Windows shutdown already queued).
setlocal
cd /d "%~dp0"
where python >nul 2>&1
if errorlevel 1 (
  echo Python was not found on PATH.
  pause
  exit /b 1
)
python "%~dp0upsguard.py" --cancel
echo.
pause
