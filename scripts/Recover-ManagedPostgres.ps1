# Run as the Windows account that owns this managed cluster.
param([Parameter(Mandatory)][string]$Bin, [Parameter(Mandatory)][string]$DataRoot,
      [Parameter(Mandatory)][ValidateRange(1,65535)][int]$Port)
$ErrorActionPreference = 'Stop'
$data = Join-Path $DataRoot 'postgres-data'
if (!(Test-Path -LiteralPath (Join-Path $data 'PG_VERSION'))) { throw "Missing managed cluster at $data." }
$ctl = Join-Path $Bin 'pg_ctl.exe'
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
    $marker = @(Get-Content -LiteralPath (Join-Path $data 'postmaster.pid') -TotalCount 4)
    $ownerProcess = Get-Process -Id ([int]$marker[0]) -ErrorAction Stop
    if ($marker.Count -lt 4 -or [IO.Path]::GetFullPath($marker[1]) -ne [IO.Path]::GetFullPath($data) -or
        [int]$marker[3] -ne $Port -or $ownerProcess.Path -ne (Join-Path $Bin 'postgres.exe') -or
        [Math]::Abs(([DateTimeOffset]$ownerProcess.StartTime).ToUnixTimeSeconds() - [long]$marker[2]) -gt 5) {
        throw 'Cannot verify the process, data directory and port for this website cluster.'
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
                $postmaster = Get-Content -LiteralPath (Join-Path $data 'postmaster.pid') -TotalCount 1
                $crashes = @(Get-Content -LiteralPath (Join-Path $DataRoot 'postgres.log') -Tail 100 -ErrorAction SilentlyContinue |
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
    if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
        Where-Object { $_.Port -eq $Port -and $_.Address.ToString() -in '127.0.0.1','0.0.0.0','::' }) {
        throw "Port $Port is still occupied. The managed cluster was not started."
    }
    Write-Host 'Starting the website PostgreSQL cluster...'
    $argsList = @('-D',('"'+$data+'"'),'-l',('"'+(Join-Path $DataRoot 'postgres.log')+'"'),'-o',('"-p '+$Port+' -h 127.0.0.1"'),'-t','8','-w','start')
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
