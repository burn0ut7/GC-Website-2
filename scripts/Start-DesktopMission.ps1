param(
    [Parameter(Mandatory,ParameterSetName='Launch')][ValidatePattern('^[0-9a-f]{32}$')][string]$RequestId,
    [Parameter(Mandatory,ParameterSetName='Host')][switch]$ConsoleHost
)
$ErrorActionPreference = 'Stop'
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
if (![Environment]::UserInteractive -or !$session) { throw 'The mission launcher requires the host operator desktop.' }
$root = Join-Path $env:LOCALAPPDATA 'GC Website\mission-launch'
$owner = Join-Path $root "console-$session.pid"
$pending = Join-Path $root "console-$session.next"

if ($ConsoleHost) {
    # Only one console can hold the write handle. Windows releases it on close.
    $lease = [IO.File]::Open($owner,'Create','Write','Read')
    try {
        $bytes = [Text.Encoding]::ASCII.GetBytes("$PID")
        $lease.Write($bytes,0,$bytes.Length)
        $lease.Flush()
        $Host.UI.RawUI.WindowTitle = 'GC Lobby mission'
        $running = @{}
        while ($true) {
            foreach ($dir in @($running.Keys)) {
                if ($running[$dir].HasExited) {
                    $running[$dir].Dispose()
                    $running.Remove($dir)
                    [IO.File]::WriteAllText("$dir\desktop-exited",'')
                }
            }
            # The next batch must be able to plan while the old server is still running.
            # The worker authorizes replacement only after receiving plan.json.
            if ([IO.File]::Exists($pending)) {
                $id = [IO.File]::ReadAllText($pending)
                [IO.File]::Delete($pending)
                if ($id -match '^[0-9a-f]{32}$') {
                    $dir = Join-Path $root $id
                    if (![IO.File]::Exists("$dir\stop") -and ![IO.File]::Exists("$dir\desktop-started")) {
                        try {
                            $info = New-Object Diagnostics.ProcessStartInfo "$env:SystemRoot\System32\cmd.exe"
                            $info.UseShellExecute = $false
                            $info.WorkingDirectory = $dir
                            $info.EnvironmentVariables['GC_LOBBY_JOB'] = "$dir\parameters.json"
                            $info.Arguments = '/d /v:off /c cls & .\mission.bat --website-launch'
                            $running[$dir] = [Diagnostics.Process]::Start($info)
                            [IO.File]::WriteAllText("$dir\desktop-started",'')
                        } catch {
                            Write-Host $_ -ForegroundColor Red
                            [IO.File]::WriteAllText("$dir\desktop-exited",'')
                        }
                    }
                }
            }
            Start-Sleep -Milliseconds 250
        }
    } finally { $lease.Dispose() }
    return
}

function Get-MissionConsole {
    # A stale PID file with no open writer is never a live console.
    try {
        $probe = [IO.File]::Open($owner,'OpenOrCreate','Write','Read')
        $probe.Dispose()
        return
    } catch [IO.IOException] {
        if (($_.Exception.HResult -band 65535) -ne 32) { throw }
    }
    $file = [IO.File]::Open($owner,'Open','Read','ReadWrite')
    try {
        $reader = New-Object IO.StreamReader $file
        $number = $reader.ReadToEnd()
        if ($number -match '^\d+$') { Get-Process -Id $number -ErrorAction SilentlyContinue }
    } finally { $file.Dispose() }
}

$directory = Join-Path $root $RequestId
if ([IO.File]::Exists("$directory\stop")) { return }
try {
    if (![IO.File]::Exists("$directory\parameters.json")) { throw 'Mission parameters are missing.' }
    # MissionLaunchQueue serializes handoffs. Never replay a pending job after a console crash.
    $console = Get-MissionConsole
    if (!$console) {
        [IO.File]::Delete($pending)
        $console = Start-Process -FilePath "$PSHOME\powershell.exe" -WorkingDirectory $root -WindowStyle Normal -PassThru -ArgumentList ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -ConsoleHost' -f $PSCommandPath)
    }
    $temp = "$directory\desktop-request"
    [IO.File]::WriteAllText($temp,$RequestId)
    [IO.File]::Move($temp,$pending)
    while (!$console.WaitForExit(500)) {
        if ([IO.File]::Exists("$directory\desktop-exited")) { return }
    }
} finally {
    [IO.File]::WriteAllText("$directory\desktop-exited",'')
}
