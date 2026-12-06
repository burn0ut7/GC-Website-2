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

function Start-ClusterProcess([int]$StartPort) {
    $options = "-p $StartPort -h 127.0.0.1"
    $argsList = @('-D',('"'+$data+'"'),'-l',('"'+$serverLog+'"'),'-o',('"'+$options+'"'),'-t','60','-w','start')
    $start = Start-Process $ctl -ArgumentList $argsList -WindowStyle Hidden -RedirectStandardError $controlLog -PassThru
    try {
        if (!$start.WaitForExit(65000)) { throw "pg_ctl did not return within 65 seconds. See $controlLog and $serverLog." }
    } finally { $start.Dispose() }
}

function New-StartupLog {
    $folder = [IO.Directory]::CreateDirectory((Join-Path $DataRoot 'postgres-logs'))
    return Join-Path $folder.FullName ('gc-startup-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffffff') + '.log')
}

function Test-FailedStartup {
    $tail = @(Get-Content -LiteralPath $serverLog -Tail 120 -ErrorAction SilentlyContinue)
    # Ignore old failures once a later startup has succeeded.
    $lastStart = ($tail | Select-String 'LOG:  starting PostgreSQL ' | Select-Object -Last 1).LineNumber
    if (!$lastStart) { $lastStart = 1 }
    $lastRun = $tail | Select-Object -Skip ($lastStart-1)
    return ($lastRun -match 'terminated by exception 0xC0000005') -and ($lastRun -match 'shutting down due to startup process failure')
}

function Complete-IsolatedRecovery([int]$Port) {
    # The local Port parameter makes the ownership checks validate the temporary
    # endpoint as well as the data directory, executable and process start time.
    $status = Get-ClusterStatus
    if ($status -eq 3) {
        Write-Host "Recovering the existing website database on isolated loopback port $Port. Log: $serverLog"
        Start-ClusterProcess $Port
        if ((Get-ClusterStatus) -eq 3 -and (Select-String -LiteralPath $controlLog -Quiet -Pattern 'could not open log file')) {
            $serverLog = New-StartupLog
            Write-Host "Retrying isolated recovery with log $serverLog"
            Start-ClusterProcess $Port
        }
        $status = Get-ClusterStatus
    }
    if ($status -ne 0) { throw "Isolated PostgreSQL recovery failed (status $status). See $controlLog and $serverLog." }
    Assert-ClusterOwner
    # Observe the postmaster's startup status without creating client backends.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $marker = @(Get-Content -LiteralPath $pidFile -TotalCount 8 -ErrorAction SilentlyContinue)
        if ($marker.Count -ge 8 -and $marker[7].Trim() -eq 'ready') {
            Assert-ClusterOwner
            & $ctl -D $data -m fast -t 60 -w stop
            if ($LASTEXITCODE -ne 0 -or (Get-ClusterStatus) -ne 3) { throw 'Isolated recovery did not confirm a clean shutdown.' }
            Write-Host 'PostgreSQL completed isolated recovery and a clean shutdown.'
            return
        }
        if ((Get-ClusterStatus) -ne 0) { throw "PostgreSQL exited during isolated recovery. See $serverLog." }
        Start-Sleep -Seconds 1
    } while ($timer.Elapsed.TotalSeconds -lt 60)
    throw 'PostgreSQL is still recovering on its isolated port. The watchdog will check again.'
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
    $recoveryPortFile = Join-Path $DataRoot 'postgres-isolated.port'
    $status = Get-ClusterStatus
    if ($status -eq 3 -and (Test-FailedStartup) -and !(Test-Path -LiteralPath $recoveryPortFile)) {
        $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
        try { $socket.Start(); $freePort = $socket.LocalEndpoint.Port } finally { $socket.Stop() }
        if ($freePort -eq $Port) { throw 'The isolated port matched the website port. Retry recovery.' }
        [IO.File]::WriteAllText($recoveryPortFile,"$freePort")
    }
    if (Test-Path -LiteralPath $recoveryPortFile) {
        $isolatedPort = [int](Get-Content -LiteralPath $recoveryPortFile -Raw)
        if ($isolatedPort -lt 1 -or $isolatedPort -gt 65535 -or $isolatedPort -eq $Port) { throw 'Invalid isolated recovery port.' }
        if ($status -eq 3 -and [IO.Path]::GetDirectoryName($serverLog) -ne (Join-Path $DataRoot 'postgres-logs')) {
            $serverLog = New-StartupLog
        }
        # A previous launcher may have finished the handoff before this run.
        $runningPort = if ($status -eq 0) { (Get-Content -LiteralPath $pidFile -TotalCount 4)[3] }
        if ($runningPort -eq "$Port") { Assert-ClusterOwner } else { Complete-IsolatedRecovery $isolatedPort }
        [IO.File]::Delete($recoveryPortFile)
    }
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
        if ([IO.Path]::GetDirectoryName($serverLog) -eq (Join-Path $data 'log')) {
            $serverLog = New-StartupLog
        }
        Write-Host "Starting the website PostgreSQL cluster (attempt $($attempt+1) of 2)..."
        # pg_ctl redirects the database server to its own log. Capture the controller's
        # stderr separately, including errors that happen before postgres can log.
        Start-ClusterProcess $Port
        if ((Get-ClusterStatus) -eq 3) {
            $detail = (Get-Content -LiteralPath $controlLog -Tail 4) -join ' '
            Write-Warning "Website PostgreSQL exited during startup. $detail"
            if ($attempt -eq 0 -and $detail -match 'could not open log file') {
                # A stale handle or file ACL can prevent pg_ctl from opening the previous log.
                # Keep writable logs outside PGDATA, which crash recovery opens for fsync.
                $serverLog = New-StartupLog
                Write-Host "Retrying with PostgreSQL log $serverLog"
            }
            Start-Sleep -Seconds 2
        }

    }
} catch {
    ('{0:u} {1}' -f (Get-Date), $_.Exception.Message) | Set-Content -LiteralPath $failureLog -ErrorAction SilentlyContinue
    throw
} finally {
    if ($guard) { $guard.Dispose() }
}
