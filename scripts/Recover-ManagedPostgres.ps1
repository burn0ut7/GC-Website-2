# Run as the Windows account that owns this managed cluster.
param([Parameter(Mandatory)][string]$Bin, [Parameter(Mandatory)][string]$DataRoot,
      [Parameter(Mandatory)][ValidateRange(1,65535)][int]$Port)
$ErrorActionPreference = 'Stop'
$data = Join-Path $DataRoot 'postgres-data'
if (!(Test-Path -LiteralPath (Join-Path $data 'PG_VERSION'))) { throw "Missing managed cluster at $data." }
$ctl = Join-Path $Bin 'pg_ctl.exe'
$postgres = [IO.Path]::GetFullPath((Join-Path $Bin 'postgres.exe'))
$serverLog = Join-Path $DataRoot 'postgres.log'
$pidFile = Join-Path $data 'postmaster.pid'
function Get-ClusterStatus {
    $ErrorActionPreference = 'Continue'
    & $ctl -D $data status *> $null
    return $LASTEXITCODE
}
function Get-ListenerStatus {
    $ErrorActionPreference = 'Continue'
    & (Join-Path $Bin 'pg_isready.exe') -h 127.0.0.1 -p $Port -U postgres -d postgres -t 1 *> $null
    return $LASTEXITCODE
}
function Assert-ClusterOwner {
    $marker = @(Get-Content -LiteralPath $pidFile -TotalCount 4)
    $ownerProcess = Get-Process -Id ([int]$marker[0]) -ErrorAction Stop
    if ($marker.Count -lt 4 -or [IO.Path]::GetFullPath($marker[1]) -ne [IO.Path]::GetFullPath($data) -or
        [int]$marker[3] -ne $Port -or $ownerProcess.Path -ne $postgres -or
        [Math]::Abs(([DateTimeOffset]$ownerProcess.StartTime).ToUnixTimeSeconds() - [long]$marker[2]) -gt 5) {
        throw 'Cannot verify the process, data directory and port for this website cluster.'
    }
}
function Test-PortOccupied {
    [bool]([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
        Where-Object { $_.Port -eq $Port -and $_.Address.ToString() -in '127.0.0.1','0.0.0.0','::' })
}
function Get-OrphanedPostmasterStart($ownerId) {
    if (Test-Path -LiteralPath $pidFile) {
        $marker = @(Get-Content -LiteralPath $pidFile -TotalCount 4)
        if ($marker.Count -eq 4 -and $marker[0] -eq "$ownerId" -and $marker[1] -and
            [IO.Path]::GetFullPath($marker[1]) -eq [IO.Path]::GetFullPath($data) -and
            $marker[2] -match '^\d{1,10}$' -and $marker[3] -eq "$Port") {
            return [DateTimeOffset]::FromUnixTimeSeconds([long]$marker[2]).LocalDateTime
        }
        return
    }
    # The postmaster can remove its PID file on exit while an inherited socket is still open.
    $pattern = '^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)(?:\.\d+)? .*? \[' + $ownerId +
        '\] LOG:  listening on IPv4 address "127\.0\.0\.1", port ' + $Port + '$'
    $bind = Get-Content -LiteralPath $serverLog -Tail 200 -ErrorAction SilentlyContinue |
        Where-Object { $_ -match $pattern } | Select-Object -Last 1
    if ($bind -and $bind -match $pattern) {
        $boundAt = [datetime]::ParseExact($Matches[1],'yyyy-MM-dd HH:mm:ss',[Globalization.CultureInfo]::InvariantCulture)
        # Without a PID file, only children from the logged startup are eligible.
        if ($boundAt -ge (Get-CimInstance Win32_OperatingSystem).LastBootUpTime) { return $boundAt }
    }
}
function Clear-OrphanedListener {
    $listeners = @(Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue |
        Where-Object LocalAddress -in '127.0.0.1','0.0.0.0','::')
    if ($listeners.Count -ne 1 -or $listeners[0].LocalAddress -ne '127.0.0.1') { return }
    $ownerId = $listeners[0].OwningProcess
    if (!$ownerId -or (Get-Process -Id $ownerId -ErrorAction SilentlyContinue)) { return }
    $started = Get-OrphanedPostmasterStart $ownerId
    if (!$started) { return }

    $children = Get-CimInstance Win32_Process -Filter "ParentProcessId=$ownerId AND Name='postgres.exe'" |
        Where-Object { $_.ExecutablePath -eq $postgres -and $_.CommandLine -match '\s--fork' -and
            $_.CreationDate -ge $started.AddSeconds(-1) -and $_.CreationDate -le $started.AddSeconds(10) }
    foreach ($child in $children) {
        if ((Get-ClusterStatus) -ne 3 -or (Get-Process -Id $ownerId -ErrorAction SilentlyContinue)) { return }
        $process = Get-Process -Id $child.ProcessId -ErrorAction SilentlyContinue
        if (!$process) { continue }
        try {
            # Open the original process handle and recheck identity before terminating it.
            $null = $process.Handle
            if (!$process.HasExited -and $process.Path -eq $postgres -and
                [Math]::Abs(($process.StartTime - $child.CreationDate).TotalSeconds) -lt 0.1) {
                Write-Host "Stopping orphaned website PostgreSQL child $($child.ProcessId) from postmaster $ownerId..."
                $process.Kill()
                $null = $process.WaitForExit(2000)
            }
        } finally { $process.Dispose() }
    }
}
$failureLog = Join-Path $DataRoot 'postgres-recovery-error.log'
try {
    $guard = [IO.File]::Open((Join-Path $DataRoot 'postgres-recovery.lock'),'OpenOrCreate','Write','None')
    $status = Get-ClusterStatus
    if ($status -eq 0) {
        Assert-ClusterOwner
        $response = Get-ListenerStatus
        if ($response -eq 0) { return }
        # Give ordinary crash recovery a chance to finish before considering a stop.
        for ($i=0; $i -lt 3; $i++) {
            Start-Sleep -Milliseconds 600
            $status = Get-ClusterStatus
            if ($status -ne 0) { break }
            $response = Get-ListenerStatus
            if ($response -eq 0) { return }
        }
        if ($status -eq 0) {
            if ($response -eq 1) {
                $postmaster = Get-Content -LiteralPath $pidFile -TotalCount 1
                $crashes = @(Get-Content -LiteralPath $serverLog -Tail 100 -ErrorAction SilentlyContinue |
                    Where-Object { $_ -match '^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d).*?\[(\d+)\].*?terminated by exception 0x' -and
                        $Matches[2] -eq $postmaster -and
                        [Math]::Abs(((Get-Date) - [datetime]::ParseExact($Matches[1],'yyyy-MM-dd HH:mm:ss',$null)).TotalSeconds) -lt 60 })
                if ($crashes.Count -lt 2) { throw 'PostgreSQL is starting or recovering. Recovery continues in place.' }
            } elseif ($response -ne 2) { throw "Invalid PostgreSQL readiness result ($response)." }
            Assert-ClusterOwner
            Write-Host 'Stopping the unresponsive website PostgreSQL cluster...'
            & $ctl -D $data -m fast -t 5 -w stop
            if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL did not confirm a clean stop within five seconds.' }
            $status = Get-ClusterStatus
        }
    }
    if ($status -ne 3) { throw "PostgreSQL did not confirm the cluster is stopped (status $status)." }
    if (Test-PortOccupied) {
        Clear-OrphanedListener
        if (Test-PortOccupied) { throw "Port $Port is still occupied. The managed cluster was not started." }
    }
    Write-Host 'Starting the website PostgreSQL cluster...'
    $argsList = @('-D',('"'+$data+'"'),'-l',('"'+$serverLog+'"'),'-o',('"-p '+$Port+' -h 127.0.0.1"'),'-t','8','-w','start')
    $start = Start-Process $ctl -ArgumentList $argsList -WindowStyle Hidden -PassThru
    try {
        if (!$start.WaitForExit(10000) -or $start.ExitCode -ne 0) { throw 'PostgreSQL startup did not confirm readiness. See postgres.log.' }
    } finally { $start.Dispose() }
    Assert-ClusterOwner
    if ((Get-ListenerStatus) -ne 0) { throw 'PostgreSQL started but is not accepting connections.' }
} catch {
    ('{0:u} {1}' -f (Get-Date), $_.Exception.Message) | Set-Content -LiteralPath $failureLog -ErrorAction SilentlyContinue
    throw
} finally {
    if ($guard) { $guard.Dispose() }
}
