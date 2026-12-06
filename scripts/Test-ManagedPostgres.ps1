param([Parameter(Mandatory)][string]$Bin,[Parameter(Mandatory)][string]$DataRoot,[switch]$IsolationTest)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Local-Database.ps1')
try { $lock = [IO.File]::Open((Join-Path $DataRoot 'postgres-diagnostic.lock'),'OpenOrCreate','Write','None') }
catch [IO.IOException] { return }
try { Write-PostgresCrashDiagnostic $Bin $DataRoot -IsolationTest:$IsolationTest *> (Join-Path $DataRoot 'postgres-diagnostic.log') }
finally { $lock.Dispose() }
