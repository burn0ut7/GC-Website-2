param([Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{32}$')][string]$RequestId)
$ErrorActionPreference = 'Stop'
$directory = Join-Path $env:LOCALAPPDATA "GC Website\mission-launch\$RequestId"
if (Test-Path -LiteralPath (Join-Path $directory 'stop')) { return }
try {
    if (![Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) {
        throw 'The mission launcher requires the host operator desktop.'
    }
    $env:GC_LOBBY_JOB = Join-Path $directory 'parameters.json'
    if (!(Test-Path -LiteralPath $env:GC_LOBBY_JOB -PathType Leaf)) { throw 'Mission parameters are missing.' }
    [IO.File]::WriteAllText((Join-Path $directory 'desktop-started'), '')
    $console = Start-Process -FilePath "$env:SystemRoot\System32\cmd.exe" -WorkingDirectory $directory -WindowStyle Normal -PassThru -ArgumentList '/d /v:off /c C:\ArmAServers\scripts\reforger\Start-GCMission.bat --website-launch'
    $console.WaitForExit()
} finally {
    [IO.File]::WriteAllText((Join-Path $directory 'desktop-exited'), '')
}
