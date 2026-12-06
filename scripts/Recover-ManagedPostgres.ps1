# Run as the Windows account that owns this managed cluster.
param([Parameter(Mandatory)][string]$Bin, [Parameter(Mandatory)][string]$DataRoot,
      [Parameter(Mandatory)][ValidateRange(1,65535)][int]$Port)
$ErrorActionPreference = 'Stop'
$data = Join-Path $DataRoot 'postgres-data'
if (!(Test-Path -LiteralPath (Join-Path $data 'PG_VERSION'))) { throw "Missing managed cluster at $data." }
$ctl = Join-Path $Bin 'pg_ctl.exe'
$postgres = [IO.Path]::GetFullPath((Join-Path $Bin 'postgres.exe'))
. (Join-Path $PSScriptRoot 'ManagedPostgresLog.ps1')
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
function Test-CrashLoop {
    $postmaster = Get-Content -LiteralPath $pidFile -TotalCount 1 -ErrorAction SilentlyContinue
    if (!$postmaster) { return $false }
    $crashes = @(Get-Content -LiteralPath $serverLog -Tail 100 -ErrorAction SilentlyContinue |
        Where-Object { $_ -match '^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d).*?\[(\d+)\].*?terminated by exception 0x' -and
            $Matches[2] -eq $postmaster -and
            [Math]::Abs(((Get-Date) - [datetime]::ParseExact($Matches[1],'yyyy-MM-dd HH:mm:ss',$null)).TotalSeconds) -lt 120 })
    return $crashes.Count -ge 2
}

function Wait-ForCluster {
    # An accepting listener can briefly reappear between two backend crashes.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $accepted = 0
    do {
        if ((Get-ClusterStatus) -ne 0) { return 'stopped' }
        try { Assert-ClusterOwner } catch {
            if ((Get-ClusterStatus) -eq 3) { return 'stopped' }
            throw
        }
        if (Test-CrashLoop) { return 'crashing' }
        $response = Get-ListenerStatus
        if ($response -eq 0) {
            if (++$accepted -ge 3) { return 'ready' }
        } else {
            $accepted = 0
            if ($response -notin 1,2) { throw "Invalid PostgreSQL readiness result ($response)." }
        }
        Start-Sleep -Seconds 1
    } while ($timer.Elapsed.TotalSeconds -lt 60)
    if ($response -eq 1) { return 'recovering' }
    return 'unresponsive'
}

function Stop-OwnedCluster {
    Assert-ClusterOwner
    Write-Host 'Stopping the unhealthy website PostgreSQL cluster...'
    & $ctl -D $data -m fast -t 30 -w stop
    if ((Get-ClusterStatus) -eq 3) { return }
    Assert-ClusterOwner
    Write-Host 'Fast shutdown did not finish. Requesting an immediate PostgreSQL shutdown...'
    & $ctl -D $data -m immediate -t 15 -w stop
    if ((Get-ClusterStatus) -ne 3) { throw 'PostgreSQL could not confirm shutdown of the website cluster.' }
}

$failureLog = Join-Path $DataRoot 'postgres-recovery-error.log'
$controlLog = Join-Path $DataRoot 'postgres-control.log'
try {
    $lockTimer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try { $guard = [IO.File]::Open((Join-Path $DataRoot 'postgres-recovery.lock'),'OpenOrCreate','Write','None') }
        catch [IO.IOException] {
            if (($_.Exception.HResult -band 0xffff) -ne 32 -or $lockTimer.Elapsed.TotalSeconds -ge 300) { throw }
            Start-Sleep -Seconds 1
        }
    } until ($guard)
    $serverLog = Get-ManagedPostgresLog $DataRoot
    for ($attempt=0; $attempt -le 2; $attempt++) {
        $status = Get-ClusterStatus
        if ($status -eq 0) {
            $state = Wait-ForCluster
            if ($state -eq 'ready') { return }
            if ($state -eq 'recovering') { throw 'PostgreSQL is still performing crash recovery. The watchdog will check again.' }
            if ($state -ne 'stopped' -and $attempt -lt 2) { Stop-OwnedCluster }
            $status = Get-ClusterStatus
        }
        if ($attempt -eq 2) {
            $reason = Get-Content -LiteralPath $controlLog -Tail 4 -ErrorAction SilentlyContinue
            throw "Website PostgreSQL failed two startup attempts (status $status). $reason See $controlLog and $serverLog."
        }
        if ($status -ne 3) { throw "PostgreSQL did not confirm the cluster is stopped (status $status)." }
        if (Test-PortOccupied) {
            Clear-OrphanedListener
            if (Test-PortOccupied) { throw "Port $Port is occupied. Check the listening process on the game host." }
        }
        Write-Host "Starting the website PostgreSQL cluster (attempt $($attempt+1) of 2)..."
        # pg_ctl redirects the database server to its own log. Capture the controller's
        # stderr separately, including errors that happen before postgres can log.
        $argsList = @('-D',('"'+$data+'"'),'-l',('"'+$serverLog+'"'),'-o',('"-p '+$Port+' -h 127.0.0.1"'),'-t','60','-w','start')
        # In Windows PowerShell 5.1 the returned ExitCode can be null even after
        # pg_ctl succeeds. Decide by observing this cluster on the next pass.
        $start = Start-Process $ctl -ArgumentList $argsList -WindowStyle Hidden -RedirectStandardError $controlLog -PassThru
        try {
            if (!$start.WaitForExit(65000)) { throw "pg_ctl did not return within 65 seconds. See $controlLog and $serverLog." }
            if ((Get-ClusterStatus) -eq 3) {
                $detail = (Get-Content -LiteralPath $controlLog -Tail 4) -join ' '
                Write-Warning "Website PostgreSQL exited during startup. $detail"
                if ($attempt -eq 0 -and $detail -match 'could not open log file') {
                    # A stale handle or file ACL can prevent pg_ctl from opening the previous log.
                    # Use the cluster's private log directory and retain the old file for diagnostics.
                    $folder = [IO.Directory]::CreateDirectory((Join-Path $data 'log'))
                    $name = 'gc-startup-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffffff') + '.log'
                    $serverLog = Join-Path $folder.FullName $name
                    Write-Host "Retrying with PostgreSQL log $serverLog"
                }
                Start-Sleep -Seconds 2
            }
        } finally { $start.Dispose() }
    }
} catch {
    ('{0:u} {1}' -f (Get-Date), $_.Exception.Message) | Set-Content -LiteralPath $failureLog -ErrorAction SilentlyContinue
    throw
} finally {
    if ($guard) { $guard.Dispose() }
}
