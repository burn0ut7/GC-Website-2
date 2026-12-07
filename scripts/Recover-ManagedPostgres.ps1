# Called by both Launch.cmd and the installed database task under the cluster owner's account.
param([Parameter(Mandatory)][string]$Bin, [Parameter(Mandatory)][string]$DataRoot,
      [Parameter(Mandatory)][ValidateRange(1,65535)][int]$Port)
$ErrorActionPreference = 'Stop'
$data = Join-Path $DataRoot 'postgres-data'
$ctl = Join-Path $Bin 'pg_ctl.exe'
$pidFile = Join-Path $data 'postmaster.pid'
$legacyPortFile = Join-Path $DataRoot 'postgres-isolated.port'
$controlLog = Join-Path $DataRoot 'postgres-control.log'
$failureLog = Join-Path $DataRoot 'postgres-recovery-error.log'

function Get-ClusterStatus {
    $ErrorActionPreference = 'Continue'
    & $ctl -D $data status *> $null
    return $LASTEXITCODE
}

function Get-Postmaster {
    $marker = @(Get-Content -LiteralPath $pidFile -TotalCount 8)
    if ($marker.Count -lt 4) { return }
    $process = Get-Process -Id ([int]$marker[0]) -ErrorAction Stop
    if ([IO.Path]::GetFullPath($marker[1]) -ne [IO.Path]::GetFullPath($data) -or
        $process.Path -ne [IO.Path]::GetFullPath((Join-Path $Bin 'postgres.exe')) -or
        [Math]::Abs(([DateTimeOffset]$process.StartTime).ToUnixTimeSeconds() - [long]$marker[2]) -gt 5) {
        throw "Cannot verify the PostgreSQL process for $data."
    }
    return [pscustomobject]@{ Port = [int]$marker[3]; Ready = $marker.Count -ge 8 -and $marker[7].Trim() -eq 'ready' }
}

# An existing postmaster can spend minutes replaying WAL. Observe that process
# through readiness or exit before deciding whether another start is needed.
function Wait-ManagedPostmaster {
    $wait = [Diagnostics.Stopwatch]::StartNew()
    $lastProbe = $null
    $stable = $null
    do {
        $status = Get-ClusterStatus
        if ($status -eq 3) { return }
        if ($status -ne 0) { throw "pg_ctl status exited $status for $data." }
        try { $server = Get-Postmaster } catch {
            if ((Get-ClusterStatus) -eq 3) { return }
            throw
        }
        if ($server -and $server.Ready) {
            & (Join-Path $Bin 'pg_isready.exe') -q -h 127.0.0.1 -p $server.Port -U postgres -d postgres -t 3
            $lastProbe = $LASTEXITCODE
            if ($lastProbe -eq 0) {
                if (!$stable -or ($stable.IsRunning -and $stable.Elapsed.TotalSeconds -ge 3)) { return $server }
                $stable.Start()
            } elseif ($lastProbe -in 1,2) {
                # After a rejection, a crash loop can accept briefly between WAL replays.
                $stable = [Diagnostics.Stopwatch]::new()
            } else { throw "Invalid PostgreSQL readiness probe on port $($server.Port) (exit $lastProbe)." }
        } elseif ($stable) {
            $stable.Reset()
        }
        Start-Sleep -Seconds 1
    } while ($wait.Elapsed.TotalSeconds -lt 120)
    throw "PostgreSQL did not accept connections within 120 seconds for $data (last probe: $lastProbe). See the current server log."
}

function Test-ClusterMapping($name) {
    try {
        $mapping = [IO.MemoryMappedFiles.MemoryMappedFile]::OpenExisting($name,
            [IO.MemoryMappedFiles.MemoryMappedFileRights]::Read)
        $mapping.Dispose()
        return $true
    } catch [IO.FileNotFoundException] { return $false }
}

function Test-ProcessAbsent([int]$processId) {
    try {
        $existing = [Diagnostics.Process]::GetProcessById($processId)
        $existing.Dispose()
        return $false
    } catch [ArgumentException] { return $true }
}

function Test-ClusterOffline([int]$parentId) {
    if ((Get-ClusterStatus) -ne 3) { return $false }
    $marker = $null
    if (Test-Path -LiteralPath $pidFile) {
        $marker = @(Get-Content -LiteralPath $pidFile -TotalCount 4)
        if ($marker.Count -lt 4 -or [IO.Path]::GetFullPath($marker[1]) -ne [IO.Path]::GetFullPath($data) -or
            [int]$marker[0] -le 0 -or !(Test-ProcessAbsent ([int]$marker[0]))) { return $false }
    }
    $ports = @($Port)
    if (Test-Path -LiteralPath $legacyPortFile) { $ports += [int](Get-Content -LiteralPath $legacyPortFile -Raw) }
    # Windows can retain an inherited socket under the dead supervisor's PID.
    # Accept it only when the PID file independently identifies the same parent.
    $listeners = Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object {
        $_.LocalPort -in $ports -and $_.LocalAddress -in '0.0.0.0','127.0.0.1','::'
    }
    foreach ($listener in $listeners) {
        if (!$marker -or $marker[0] -ne "$parentId" -or $listener.OwningProcess -ne $parentId -or
            $listener.LocalAddress -ne '127.0.0.1' -or $listener.LocalPort -ne [int]$marker[3]) { return $false }
    }
    return $true
}

function Repair-ClusterMapping($name) {
    if (!(Test-ClusterMapping $name)) { return }
    $exe = [IO.Path]::GetFullPath((Join-Path $Bin 'postgres.exe'))
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    # PostgreSQL 17 creates every Windows postmaster child with the same command
    # shape. Ownership comes from the named section and process checks below.
    $grace = [Diagnostics.Stopwatch]::StartNew()
    $candidates = Get-CimInstance Win32_Process -Filter "Name='postgres.exe' AND SessionId=$session" |
        Where-Object { $_.ExecutablePath -eq $exe }

    foreach ($candidate in $candidates) {
        if ($candidate.CommandLine -notmatch '^"[^"]+"\s+--forkchild="([^"\r\n]+)"\s+\d+\s*$') { continue }
        $role = $Matches[1]
        if ($candidate.ParentProcessId -le 0 -or !(Test-ProcessAbsent $candidate.ParentProcessId)) { continue }
        $child = Get-Process -Id $candidate.ProcessId -ErrorAction SilentlyContinue
        if (!$child) { continue }
        try {
            # Pin the process object so a recycled PID can never receive termination.
            $handle = $child.Handle
            if ($child.HasExited -or $child.Path -ne $exe -or
                [Math]::Abs(($child.StartTime - $candidate.CreationDate).TotalMilliseconds) -gt 2) { continue }
            if (!('GcPostgresMapping' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'PostgresMapping.cs') }
            if (![GcPostgresMapping]::HoldsClusterSection($handle, $name, $session)) { continue }
            # Give a child already exiting after postmaster death time to finish on its own.
            $remaining = [Math]::Max([long]0, 3000 - $grace.ElapsedMilliseconds)
            if ($child.WaitForExit([int]$remaining)) { continue }
            if (!(Test-ClusterOffline $candidate.ParentProcessId) -or !(Test-ProcessAbsent $candidate.ParentProcessId) -or $child.HasExited) { continue }
            $message = "Stopping verified orphan PostgreSQL $role child $($child.Id) from exited parent $($candidate.ParentProcessId) for $data."
            Write-Host $message
            Add-Content -LiteralPath (Join-Path $DataRoot 'postgres-recovery.log') -Value ("{0:o} {1}" -f [DateTimeOffset]::Now,$message)
            $child.Kill()
            if (!$child.WaitForExit(10000)) { throw "Windows did not confirm exit of orphan $role child $($child.Id)." }
        } catch {
            # The child may exit naturally while we inspect its section.
            if (!$child.HasExited) { throw }
        } finally { $child.Dispose() }
    }
    if (Test-ClusterMapping $name) {
        throw "Waiting for the previous PostgreSQL instance to release $data (pre-existing shared memory block is still in use). See $controlLog and the last startup log."
    }
}

function Start-ManagedCluster([bool]$retryCrash) {
    if ((Get-Content -LiteralPath (Join-Path $data 'PG_VERSION') -TotalCount 1) -eq '17') {
        Repair-ClusterMapping ('Global/PostgreSQL:' + [IO.Path]::GetFullPath($data).Replace('\','/'))
    }
    $folder = [IO.Directory]::CreateDirectory((Join-Path $DataRoot 'postgres-logs'))
    # pg_ctl starts cmd.exe with a restricted token. Grant the individual cluster
    # owner access even when its Administrators group is disabled in that token.
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl = Get-Acl -LiteralPath $folder.FullName
    $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid,'Modify','ContainerInherit,ObjectInherit','None','Allow')
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $folder.FullName -AclObject $acl
    $log = Join-Path $folder.FullName ('gc-startup-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffffff') + '.log')
    Write-Host "Starting website PostgreSQL on 127.0.0.1:$Port. Server log: $log"
    $arguments = @('-D',('"'+$data+'"'),'-l',('"'+$log+'"'),'-o',('"-h 127.0.0.1 -p '+$Port+'"'),'-w','-t','120','start')
    $controller = Start-Process $ctl -ArgumentList $arguments -WindowStyle Hidden -RedirectStandardError $controlLog -PassThru
    try {
        $null = $controller.Handle
        if (!$controller.WaitForExit(125000)) { throw "PostgreSQL startup is still pending. See $controlLog and $log." }
        $code = $controller.ExitCode
    } finally { $controller.Dispose() }
    if ($code -ne 0) {
        $detail = @(Get-Content -LiteralPath $controlLog -Tail 5 -ErrorAction SilentlyContinue)
        $detail += @(Get-Content -LiteralPath $log -Tail 25 -ErrorAction SilentlyContinue |
            Where-Object { $_ -match 'FATAL:|PANIC:|could not|terminated by exception|startup process' } | Select-Object -Last 4)
        $status = Get-ClusterStatus
        if ($status -eq 0) {
            Write-Warning "pg_ctl start exited $code with a live postmaster. Waiting for readiness. See $log."
            return
        }
        if ($retryCrash -and $status -eq 3 -and ($detail -match 'terminated by exception|shutting down due to startup process failure|pre-existing shared memory block is still in use')) {
            Write-Warning "PostgreSQL exited during recovery. Checking the cluster for one more start. See $log."
            Start-ManagedCluster $false
            return
        }
        throw "pg_ctl start exited $code (cluster status $status). $($detail -join ' ') See $controlLog and $log."
    }
}

try {
    if (!(Test-Path -LiteralPath (Join-Path $data 'PG_VERSION'))) { throw "Missing managed cluster at $data." }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try { $guard = [IO.File]::Open((Join-Path $DataRoot 'postgres-recovery.lock'),'OpenOrCreate','Write','None') }
        catch [IO.IOException] {
            if (($_.Exception.HResult -band 0xffff) -ne 32 -or $timer.Elapsed.TotalMinutes -ge 5) { throw }
            Start-Sleep -Seconds 1
        }
    } until ($guard)

    $server = Wait-ManagedPostmaster
    if ($server -and $server.Port -ne $Port) {
        # Finish an owned legacy handoff after recovery completes.
        if (!(Test-Path -LiteralPath $legacyPortFile) -or
            (Get-Content -LiteralPath $legacyPortFile -Raw).Trim() -ne "$($server.Port)") {
            throw "Cluster is on port $($server.Port) (configured $Port). See $pidFile."
        }
        & $ctl -D $data -m fast -w -t 60 stop | Out-Host
        if ($LASTEXITCODE -ne 0 -or (Get-ClusterStatus) -ne 3) { throw 'The legacy temporary-port cluster has not finished shutting down.' }
        $server = $null
    }
    if (!$server) {
        Start-ManagedCluster $true
        $server = Wait-ManagedPostmaster
    }
    if (!$server -or $server.Port -ne $Port) { throw "PostgreSQL did not reach readiness on the configured port $Port. See $controlLog." }
    [IO.File]::Delete($legacyPortFile)
    [IO.File]::Delete($failureLog)
} catch {
    ('{0:u} {1}' -f (Get-Date), $_.Exception.Message) | Set-Content -LiteralPath $failureLog -ErrorAction SilentlyContinue
    throw
} finally { if ($guard) { $guard.Dispose() } }
