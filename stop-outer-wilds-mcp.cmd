@echo off
setlocal EnableExtensions DisableDelayedExpansion
if /I "%~1"=="--dry-run" (
  echo Would stop the managed connector and tunnel only. Game stays open.
  exit /b 0
)
if not exist "%~dp0.runtime\venv\Scripts\python.exe" (
  echo Missing local Python runtime. Check install.ps1.
  exit /b 1
)
"%~dp0.runtime\venv\Scripts\python.exe" -B -X utf8 "%~dp0service.py" stop
set "RESULT=%ERRORLEVEL%"
if /I not "%~1"=="--no-pause" pause
exit /b %RESULT%
