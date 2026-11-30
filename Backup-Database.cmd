@echo off
setlocal
set "PSModulePath="
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Backup-Database.ps1" %*
if errorlevel 1 (pause & exit /b 1)
pause
