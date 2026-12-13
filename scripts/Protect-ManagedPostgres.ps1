# Called only by the managed deployment task. Never run from a web request.
param([Parameter(Mandatory)][string]$DataRoot, [Parameter(Mandatory)][ValidateRange(1,65535)][int]$Port,
    [switch]$Verify, [string]$ActivationTask, [Security.SecureString]$OwnerPassword)
$ErrorActionPreference = 'Stop'
$bin = Join-Path $DataRoot 'tools\pgsql\bin'
$exe = Join-Path $bin 'postgres.exe'
$report = [ordered]@{ status='checking'; utc=[DateTime]::UtcNow.ToString('o'); probes=0; failures=0; traced=0; external=0; connections=0 }

function Test-WebsitePostgresListener {
    & (Join-Path $bin 'pg_isready.exe') -h 127.0.0.1 -p $Port -U postgres -d postgres -q -t 3
    return $LASTEXITCODE -eq 0
}

function Test-WebsitePostgresPackage {
    # Only the non-JIT Windows distribution exercised in CI is supported.
    $report.status = 'package_mismatch'
    $entries = @(Get-ChildItem -LiteralPath $bin -File | Where-Object Extension -in '.exe','.dll' | ForEach-Object {
        $_.Name.ToLowerInvariant() + '=' + (Get-FileHash -LiteralPath $_.FullName).Hash
    })
    [Array]::Sort($entries,[StringComparer]::Ordinal)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($entries -join "`n")))).Replace('-','') }
    finally { $sha.Dispose() }
    return $hash -eq '6AC737CC5A961F73946AB5807F3C397681B95FF2C19976EB0BB22FC44DD429FB'
}

function Enable-WebsitePostgresProtection {
    if (!(Test-WebsitePostgresPackage)) { return }
    $report.status = 'cluster_mismatch'
    $data = Join-Path $DataRoot 'postgres-data'
    $marker = @(Get-Content -LiteralPath (Join-Path $data 'postmaster.pid') -TotalCount 8)
    if ($marker.Count -lt 8 -or [IO.Path]::GetFullPath($marker[1]) -ne $data -or $marker[3] -ne "$Port") { return }
    $server = Get-Process -Id ([int]$marker[0])
    if ($server.Path -ne $exe -or [Math]::Abs(([DateTimeOffset]$server.StartTime).ToUnixTimeSeconds() - [long]$marker[2]) -gt 5) { return }
    $report.status = 'unavailable'
    if (!(Test-WebsitePostgresListener)) { return }
    $report.status = 'policy_check'
    $existing = @(Get-ProcessMitigation -Name 'postgres.exe')
    if ($existing.Count -or (Get-ProcessMitigation -System).DynamicCode.BlockDynamicCode -ne 'NOTSET') {
        $report.status = 'existing_policy'
        return
    }
    $report.status = 'policy_install'
    Set-ProcessMitigation -Name $exe -Enable BlockDynamicCode
    $policy = Get-ProcessMitigation -Name $exe
    if ($policy.ProcessName -ne $exe -or $policy.DynamicCode.BlockDynamicCode -ne 'ON') { return }
    $report.utc = [DateTime]::UtcNow.ToString('o')
    $report.status = 'protected'
    Test-WebsitePostgresTrace
    for ($i=0; $i -lt 8; $i++) {
        if (Test-WebsitePostgresListener) { $report.connections++ }
        if ($i -eq 2 -and !$report.connections) { break }
        Start-Sleep -Milliseconds 200
    }
    if (!$report.connections -or ($report.probes -and $report.failures -eq $report.probes)) {
        $report.status = 'rollback_pending'
        Set-ProcessMitigation -Name $exe -Disable BlockDynamicCode
        if ((Get-ProcessMitigation -Name $exe).DynamicCode.BlockDynamicCode -ne 'ON') { $report.status = 'rolled_back' }
    }
}

function Test-WebsitePostgresTrace {
    try {
        $trace = & (Join-Path $PSScriptRoot 'Trace-PostgresStartup.ps1') -Bin $bin
        $report.probes = $trace.probes
        $report.failures = $trace.failures
        $report.traced = @($trace.threads | Where-Object image -eq 'probe-launcher' | Select-Object -ExpandProperty target -Unique).Count
        $report.external = @($trace.threads | Where-Object { $_.creator -ne $_.target -and $_.image -ne 'probe-launcher' }).Count
    } catch { $report.status = 'trace_unavailable' }
}

# Exercise newly created processes on the same host without connecting to
# the serving cluster or reading any website backups or configuration.
function Test-WebsitePostgresWorkload {
    $folder = Join-Path $DataRoot ('postgres-check-' + [guid]::NewGuid().ToString('N'))
    $cluster = Join-Path $folder 'cluster'
    $password = Join-Path $folder 'password.tmp'
    $log = Join-Path $folder 'server.log'
    $ctl = Join-Path $bin 'pg_ctl.exe'
    $saved = $env:PGPASSWORD
    $timeout = $env:PGCONNECT_TIMEOUT
    $report.isolation = 'initializing'
    $report.faults = 0
    $report.stopped = $false
    $started = $false
    New-Item -ItemType Directory -Path $folder -ErrorAction Stop | Out-Null
    try {
        $env:PGPASSWORD = [guid]::NewGuid().ToString('N')
        $env:PGCONNECT_TIMEOUT = '4'
        [IO.File]::WriteAllText($password, $env:PGPASSWORD)
        & (Join-Path $bin 'initdb.exe') -D $cluster -U postgres -A scram-sha-256 -E UTF8 --locale=C "--pwfile=$password" *> $null
        if ($LASTEXITCODE) { return }
        [IO.File]::Delete($password)
        $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
        try { $socket.Start(); $testPort = $socket.LocalEndpoint.Port } finally { $socket.Stop() }
        if ($testPort -eq $Port) { return }
        $report.isolation = 'starting'
        $started = $true
        $controller = Start-Process $ctl -ArgumentList @('-D',('"'+$cluster+'"'),'-l',('"'+$log+'"'),'-o',('"-h 127.0.0.1 -p '+$testPort+'"'),'-w','-t','30','start') -WindowStyle Hidden -PassThru
        $null = $controller.Handle
        if (!$controller.WaitForExit(35000) -or $controller.ExitCode) { return }
        $marker = @(Get-Content -LiteralPath (Join-Path $cluster 'postmaster.pid') -TotalCount 4)
        if ([IO.Path]::GetFullPath($marker[1]) -ne $cluster -or $marker[3] -ne "$testPort") { return }
        $report.isolation = 'policy_check'
        if ((Get-ProcessMitigation -Id ([int]$marker[0])).DynamicCode.BlockDynamicCode -ne 'ON') { return }
        $report.isolation = 'testing'
        $timer = [Diagnostics.Stopwatch]::StartNew()
        for ($i=0; $i -lt 64; $i++) {
            if ($timer.Elapsed.TotalSeconds -gt 75) { return }
            $value = & (Join-Path $bin 'psql.exe') -h 127.0.0.1 -p $testPort -U postgres -d postgres -X -w -qAt -v ON_ERROR_STOP=1 -c 'SELECT sum(i) FROM generate_series(1,1000) i'
            if ($LASTEXITCODE -or $value -ne '500500') { return }
            $report.connections++
            Start-Sleep -Milliseconds 250
        }
        $report.isolation = 'completed'
    } finally {
        $env:PGPASSWORD = $saved
        $env:PGCONNECT_TIMEOUT = $timeout
        if (Test-Path -LiteralPath $password) { [IO.File]::Delete($password) }
        $report.stopped = !$started -or (& {
            $ErrorActionPreference = 'Continue'
            & $ctl -D $cluster status *> $null
            if (!$LASTEXITCODE) { & $ctl -D $cluster -m fast -w -t 30 stop *> $null }
            & $ctl -D $cluster status *> $null
            $LASTEXITCODE -eq 3
        })
        if (Test-Path -LiteralPath $log) {
            $report.faults = @(Select-String -LiteralPath $log -Pattern 'terminated by exception|PANIC:|reinitializing').Count
        }
        if ($report.stopped -and $report.isolation -eq 'completed' -and !$report.faults -and
            [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($folder)) -eq $DataRoot -and
            !((Get-Item -LiteralPath $folder).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $folder -Recurse -Force
        }
    }
}

function Complete-WebsitePostgresProtection {
    # One transition from the verified test release. Require a recent matching
    # snapshot, an idle dedicated cluster and a healthy enrolled startup task.
    $trial = Get-Content -LiteralPath (Join-Path $DataRoot 'postgres-protection-workload.json') -Raw | ConvertFrom-Json
    $report.status = 'preflight'
    if ($trial.isolation -ne 'completed' -or $trial.connections -ne 64 -or $trial.faults -ne 0 -or !$trial.stopped -or
        !$trial.guarded -or $trial.unconfirmed -or !$OwnerPassword -or
        [DateTimeOffset]::Parse($trial.utc).UtcDateTime -lt [DateTime]::UtcNow.AddHours(-2)) { return }
    if ((Get-ProcessMitigation -Name $exe).DynamicCode.BlockDynamicCode -ne 'ON') { return }
    $task = Get-ScheduledTask -TaskPath '\' -TaskName $ActivationTask -ErrorAction Stop
    if ($task.State -notin 'Ready','Running') { return }
    $manifest = Get-ChildItem -LiteralPath (Join-Path $DataRoot 'backups') -Filter 'website-*.dump.manifest' -File |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if (!$manifest -or $manifest.LastWriteTimeUtc -lt [DateTime]::UtcNow.AddHours(-24)) { return }
    $dump = $manifest.FullName.Substring(0,$manifest.FullName.Length - '.manifest'.Length)
    if ((Get-Content -LiteralPath $manifest.FullName -TotalCount 1) -ne ('dump-sha256 ' + (Get-FileHash -LiteralPath $dump).Hash)) { return }
    $data = Join-Path $DataRoot 'postgres-data'
    $pidFile = Join-Path $data 'postmaster.pid'
    $ctl = Join-Path $bin 'pg_ctl.exe'
    $restart = $false
    Start-WebsiteDatabase $bin $DataRoot $Port $ActivationTask
    $guard = [IO.File]::Open((Join-Path $DataRoot 'postgres-recovery.lock'),'OpenOrCreate','Write','None')
    try {
        $marker = @(Get-Content -LiteralPath $pidFile -TotalCount 8)
        if ($marker.Count -lt 8 -or [IO.Path]::GetFullPath($marker[1]) -ne $data -or $marker[3] -ne "$Port" -or $marker[7].Trim() -ne 'ready') { return }
        $server = Get-Process -Id ([int]$marker[0])
        if ($server.Path -ne $exe -or [Math]::Abs(([DateTimeOffset]$server.StartTime).ToUnixTimeSeconds() - [long]$marker[2]) -gt 5) { return }
        $oldStart = $server.StartTime
        if ($oldStart.ToUniversalTime() -ge $since) { $report.status = 'already_started'; return }
        $report.status = 'busy'
        $query = @'
SELECT NOT pg_is_in_recovery() AND NOT EXISTS (SELECT FROM pg_prepared_xacts)
 AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE pid <> pg_backend_pid()
 AND (backend_type IN ('walsender','parallel worker') OR (backend_type='client backend'
 AND (datname IS DISTINCT FROM 'gc_website2' OR usename NOT IN ('gc_worker','gc_web')
 OR state IS DISTINCT FROM 'idle' OR xact_start IS NOT NULL))))
'@
        $prior = $env:PGPASSWORD
        $timeout = $env:PGCONNECT_TIMEOUT
        try {
            $env:PGPASSWORD = Read-LocalSecret $OwnerPassword
            $env:PGCONNECT_TIMEOUT = '3'
            for ($i=0;$i -lt 10;$i++) {
                $idle = & (Join-Path $bin 'psql.exe') -X -w -qAt -h 127.0.0.1 -p $Port -U postgres -d gc_website2 -v ON_ERROR_STOP=1 -c $query
                if ($LASTEXITCODE) { return }
                if ($idle -ceq 't') { break }
                Start-Sleep -Seconds 1
            }
        } finally { $env:PGPASSWORD = $prior; $env:PGCONNECT_TIMEOUT = $timeout }
        if ($idle -cne 't' -or $server.HasExited -or (Get-Content -LiteralPath $pidFile -TotalCount 1) -ne $marker[0]) { return }
        $report.status = 'restarting'
        [IO.File]::Open((Join-Path $DataRoot 'postgres-activation.started'),'CreateNew','Write','None').Dispose()
        $restart = $true
        & $ctl -D $data -m fast -w -t 60 stop | Out-Host
    } finally {
        $guard.Dispose()
        if ($restart) { Start-WebsiteDatabase $bin $DataRoot $Port $ActivationTask }
    }
    $next = Get-Process -Id ([int](Get-Content -LiteralPath $pidFile -TotalCount 1))
    if ($next.Path -eq $exe -and $next.StartTime -gt $oldStart -and
        (Get-ProcessMitigation -Id $next.Id).DynamicCode.BlockDynamicCode -eq 'ON' -and (Test-WebsitePostgresListener)) {
        $report.status = 'activated'
    }
}

if ($Verify -or $ActivationTask) {
    $output = Join-Path $DataRoot $(if ($ActivationTask) { 'postgres-activation.json' } else { 'postgres-protection-workload.json' })
    if (Test-Path -LiteralPath $output) { return }
    $original = Get-Content -LiteralPath (Join-Path $DataRoot 'postgres-protection.json') -Raw | ConvertFrom-Json
    if ($original.status -ne 'protected' -or !(Test-WebsitePostgresPackage)) { return }
    $report.status = 'sampled'
    $report.guarded = 0
    $report.older = 0
    $report.unconfirmed = 0
    $since = [DateTimeOffset]::Parse($original.utc).UtcDateTime
    if ($ActivationTask) {
        try { Complete-WebsitePostgresProtection } catch { Write-Warning 'Could not confirm activation. Check the database task.' }
    }
    foreach ($process in (Get-Process -Name postgres -ErrorAction SilentlyContinue | Where-Object Path -eq $exe)) {
        try {
            if ($process.StartTime.ToUniversalTime() -lt $since) { $report.older++; continue }
            $policy = Get-ProcessMitigation -Id $process.Id -ErrorAction Stop
            if ($policy.DynamicCode.BlockDynamicCode -eq 'ON' -and !$process.HasExited) { $report.guarded++ }
            else { $report.unconfirmed++ }
        } catch { $report.unconfirmed++ }
    }
    if ($Verify) {
        try { Test-WebsitePostgresWorkload } catch { Write-Warning 'Isolated PostgreSQL check did not complete.' }
    }
    $report.utc = [DateTime]::UtcNow.ToString('o')
    $temp = "$output.$([guid]::NewGuid()).tmp"
    $report | ConvertTo-Json | Set-Content -LiteralPath $temp -Encoding UTF8
    [IO.File]::Move($temp,$output)
    return
}
try { Enable-WebsitePostgresProtection }
finally {
    $output = Join-Path $DataRoot 'postgres-protection.json'
    $temp = "$output.$([guid]::NewGuid()).tmp"
    $report | ConvertTo-Json | Set-Content -LiteralPath $temp -Encoding UTF8
    [IO.File]::Move($temp,$output)
}
