@echo off
setlocal DisableDelayedExpansion
rem The website appends GC-Mod-Updater.ps1 below. Read only this local file.
set "GC_UPDATER_FILE=%~f0"
cd /d "%SystemRoot%\System32" || exit /b 1
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -Command "if ((Get-ExecutionPolicy -Scope MachinePolicy) -ne 'Undefined' -or (Get-ExecutionPolicy -Scope UserPolicy) -ne 'Undefined') { Write-Host 'PowerShell is managed by your organization.'; exit 1 }; $text = [IO.File]::ReadAllText($env:GC_UPDATER_FILE); $body = $text -split '(?m)^rem BEGIN UPDATER\r?$', 2; if ($body.Count -ne 2 -or !$body[1].Trim()) { exit 1 }; & ([scriptblock]::Create($body[1]))"
if errorlevel 1 (
  echo Updater unavailable. Use the browser or manual install at https://new.globalconflicts.net/server-mods
  pause
  exit /b 1
)
exit /b 0
rem BEGIN UPDATER
