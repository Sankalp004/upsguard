@echo off
REM Runs UPSGuard in the foreground so you can watch the log while testing.
setlocal
cd /d "%~dp0"
python "%~dp0upsguard.py"
pause
