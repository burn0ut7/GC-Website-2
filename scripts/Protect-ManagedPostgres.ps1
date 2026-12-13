# Called only by the managed deployment task. Never run from a web request.
param([Parameter(Mandatory)][string]$DataRoot, [Parameter(Mandatory)][ValidateRange(1,65535)][int]$Port,
    [switch]$Verify)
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

function Measure-WebsitePostgresBlocks($processStarts, [DateTime]$from) {
    # Event 2 is enforcement. Event 1 is audit-only. Never save event text,
    # command lines, paths or process IDs in the deployment report.
    $filter = @{
        LogName = 'Microsoft-Windows-Security-Mitigations/KernelMode'
        ProviderName = 'Microsoft-Windows-Security-Mitigations'
        Id = 2
        StartTime = $from
    }
    try {
        $events = @(Get-WinEvent -FilterHashtable $filter -MaxEvents 513 -ErrorAction Stop)
    } catch {
        if ($_.FullyQualifiedErrorId -notlike 'NoMatchingEventsFound,*') { throw }
        $events = @()
    }
    $blocks = 0
    $live = 0
    $last = $null
    foreach ($event in ($events | Select-Object -First 512)) {
        $fields = ([xml]$event.ToXml()).Event.EventData.Data
        $path = ($fields | Where-Object Name -eq 'ProcessPath').'#text'
        if (!$path -or [IO.Path]::GetFileName($path) -ne 'postgres.exe') { continue }
        $caller = [int]($fields | Where-Object Name -eq 'CallingProcessId').'#text'
        $time = $event.TimeCreated.ToUniversalTime()
        # Windows may use a native device path. Bind those events to a
        # verified member of this cluster and rule out recycled process IDs.
        $current = $processStarts.ContainsKey($caller) -and $time -ge $processStarts[$caller]
        if (!$current -and $path -ne $exe) { continue }
        if ($current) { $live++ }
        $blocks++
        if (!$last) { $last = $time.ToString('o') }
    }
    $report.codeBlocks = $blocks
    $report.servingCodeBlocks = $live
    $report.lastBlockUtc = $last
    $report.blockSampleLimited = $events.Count -gt 512
}

function Measure-WebsitePostgresProtection {
    # A crashed or unrelated cluster can leave processes with the same executable
    # path. Count only this verified supervisor and its current children.
    $report.status = 'cluster_mismatch'
    $data = Join-Path $DataRoot 'postgres-data'
    $pidFile = Join-Path $data 'postmaster.pid'
    $marker = @(Get-Content -LiteralPath $pidFile -TotalCount 8)
    if ($marker.Count -lt 8 -or [IO.Path]::GetFullPath($marker[1]) -ne $data -or $marker[3] -ne "$Port") { return }
    $server = Get-Process -Id ([int]$marker[0])
    if ($server.Path -ne $exe -or [Math]::Abs(([DateTimeOffset]$server.StartTime).ToUnixTimeSeconds() - [long]$marker[2]) -gt 5) { return }
    $report.status = 'sampling'
    $report.guarded = 0
    $report.older = 0
    $report.unconfirmed = 0
    $processStarts = @{}
    $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($server.Id) AND Name='postgres.exe'" -ErrorAction Stop)
    foreach ($processId in @($server.Id) + @($children | ForEach-Object ProcessId)) {
        $process = Get-Process -Id $processId -ErrorAction SilentlyContinue
        if (!$process) { continue }
        try {
            if ($process.Path -ne $exe -or $process.StartTime -lt $server.StartTime) { continue }
            $policy = Get-ProcessMitigation -Id $process.Id -ErrorAction Stop
            if ($process.HasExited) { continue }
            $processStarts[[int]$process.Id] = $process.StartTime.ToUniversalTime()
            if ($process.StartTime.ToUniversalTime() -lt $since) { $report.older++ }
            if ($policy.DynamicCode.BlockDynamicCode -eq 'ON') { $report.guarded++ }
            else { $report.unconfirmed++ }
        } catch { if (!$process.HasExited) { $report.unconfirmed++ } }
    }
    if (!$server.HasExited -and (Get-Content -LiteralPath $pidFile -TotalCount 1) -eq $marker[0]) {
        $report.status = 'sampled'
        try { Measure-WebsitePostgresBlocks $processStarts $server.StartTime }
        catch { Write-Warning 'Windows enforcement events were unavailable.' }
    }
}

if ($Verify) {
    $trial = Join-Path $DataRoot 'postgres-protection-workload.json'
    $output = Join-Path $DataRoot 'postgres-protection-serving.json'
    $original = Get-Content -LiteralPath (Join-Path $DataRoot 'postgres-protection.json') -Raw | ConvertFrom-Json
    if ($original.status -ne 'protected') { return }
    $since = [DateTimeOffset]::Parse($original.utc).UtcDateTime
    try { Measure-WebsitePostgresProtection } catch { Write-Warning 'Could not sample managed PostgreSQL processes.' }
    $temp = "$output.$([guid]::NewGuid()).tmp"
    $report | ConvertTo-Json | Set-Content -LiteralPath $temp -Encoding UTF8
    if ([IO.File]::Exists($output)) { [IO.File]::Replace($temp,$output,[System.Management.Automation.Language.NullString]::Value) }
    else { [IO.File]::Move($temp,$output) }

    if (!(Test-Path -LiteralPath $trial) -and $report.status -eq 'sampled' -and (Test-WebsitePostgresPackage)) {
        $report.status = 'sampled'
        try { Test-WebsitePostgresWorkload } catch { Write-Warning 'Isolated PostgreSQL check did not complete.' }
        $report.utc = [DateTime]::UtcNow.ToString('o')
        $temp = "$trial.$([guid]::NewGuid()).tmp"
        $report | ConvertTo-Json | Set-Content -LiteralPath $temp -Encoding UTF8
        [IO.File]::Move($temp,$trial)
    }
    return
}
try { Enable-WebsitePostgresProtection }
finally {
    $output = Join-Path $DataRoot 'postgres-protection.json'
    $temp = "$output.$([guid]::NewGuid()).tmp"
    $report | ConvertTo-Json | Set-Content -LiteralPath $temp -Encoding UTF8
    [IO.File]::Move($temp,$output)
}
