# Called only by the managed deployment task. Never run from a web request.
param([Parameter(Mandatory)][string]$DataRoot, [Parameter(Mandatory)][ValidateRange(1,65535)][int]$Port, [switch]$Verify)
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
        if ($Verify) {
            $baseline = Get-Content -LiteralPath (Join-Path $DataRoot 'postgres-probe-threads-v2.json') -Raw | ConvertFrom-Json
            $known = @($baseline.sources | Where-Object { $_.comId } | ForEach-Object comId)
            $matching = @($trace.sources | Where-Object { $_.comId -in $known } | ForEach-Object creator)
            $report.matching = @($trace.threads | Where-Object { $_.creator -in $matching }).Count
        }
    } catch { $report.status = 'trace_unavailable' }
}

if ($Verify) {
    $output = Join-Path $DataRoot 'postgres-protection-check.json'
    if (Test-Path -LiteralPath $output) { return }
    $original = Get-Content -LiteralPath (Join-Path $DataRoot 'postgres-protection.json') -Raw | ConvertFrom-Json
    if ($original.status -ne 'protected' -or !(Test-WebsitePostgresPackage)) { return }
    $report.status = 'sampled'
    $report.scanRequested = $false
    $report.scanCompleted = $false
    $report.guarded = 0
    $report.older = 0
    $report.unconfirmed = 0
    $since = [DateTimeOffset]::Parse($original.utc).UtcDateTime
    # A single, incident-specific quick scan. Use existing Defender policy and
    # never accept commands, scan paths or settings from the web application.
    if ($original.utc -eq '2026-12-13T13:20:40.6560136Z' -and $original.external -gt 0) {
        $marker = Join-Path $DataRoot 'postgres-protection-scan.started'
        if (!(Test-Path -LiteralPath $marker)) {
            [IO.File]::Open($marker,'CreateNew','Write','None').Dispose()
            try {
                $state = Get-MpComputerStatus -ErrorAction Stop
                if ($state.AntivirusEnabled -and $state.AMServiceEnabled -and $state.AMRunningMode -eq 'Normal') {
                    $start = [DateTime]::UtcNow.AddSeconds(-1)
                    $job = Start-MpScan -ScanType QuickScan -AsJob -ErrorAction Stop
                    $report.scanRequested = $true
                    $done = Wait-Job -Job $job -Timeout 180
                    if ($done.State -eq 'Completed') {
                        $end = (Get-MpComputerStatus -ErrorAction Stop).QuickScanEndTime
                        $report.scanCompleted = $end -and $end.ToUniversalTime() -ge $start
                    }
                }
            } catch { Write-Warning 'Quick scan could not be confirmed.' }
        }
    }
    foreach ($process in (Get-Process -Name postgres -ErrorAction SilentlyContinue | Where-Object Path -eq $exe)) {
        try {
            if ($process.StartTime.ToUniversalTime() -lt $since) { $report.older++; continue }
            $policy = Get-ProcessMitigation -Id $process.Id -ErrorAction Stop
            if ($policy.DynamicCode.BlockDynamicCode -eq 'ON' -and !$process.HasExited) { $report.guarded++ }
            else { $report.unconfirmed++ }
        } catch { $report.unconfirmed++ }
    }
    $report.utc = [DateTime]::UtcNow.ToString('o')
    Test-WebsitePostgresTrace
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
