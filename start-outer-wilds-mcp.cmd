@echo off
setlocal
if not exist "%~dp0.runtime\venv\Scripts\python.exe" (
    echo Run install.ps1 in PowerShell 7 first.
    pause
    exit /b 1
)
"%~dp0.runtime\venv\Scripts\python.exe" "%~dp0service.py" play
if errorlevel 1 (
    pause
    exit /b 1
)
exit /b 0
