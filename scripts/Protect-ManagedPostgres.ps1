# Called only by the managed deployment task. Never run from a web request.
param([Parameter(Mandatory)][string]$DataRoot, [Parameter(Mandatory)][ValidateRange(1,65535)][int]$Port)
$ErrorActionPreference = 'Stop'
$bin = Join-Path $DataRoot 'tools\pgsql\bin'
$exe = Join-Path $bin 'postgres.exe'
$report = [ordered]@{ status='checking'; utc=[DateTime]::UtcNow.ToString('o'); probes=0; failures=0; traced=0; external=0; connections=0 }

function Test-WebsitePostgresListener {
    & (Join-Path $bin 'pg_isready.exe') -h 127.0.0.1 -p $Port -U postgres -d postgres -q -t 3
    return $LASTEXITCODE -eq 0
}

function Enable-WebsitePostgresProtection {
    # Only the non-JIT Windows distribution exercised in CI is supported.
    $report.status = 'package_mismatch'
    $entries = @(Get-ChildItem -LiteralPath $bin -File | Where-Object Extension -in '.exe','.dll' | ForEach-Object {
        $_.Name.ToLowerInvariant() + '=' + (Get-FileHash -LiteralPath $_.FullName).Hash
    })
    [Array]::Sort($entries,[StringComparer]::Ordinal)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($entries -join "`n")))).Replace('-','') }
    finally { $sha.Dispose() }
    if ($hash -ne '6AC737CC5A961F73946AB5807F3C397681B95FF2C19976EB0BB22FC44DD429FB') { return }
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
    try {
        $trace = & (Join-Path $PSScriptRoot 'Trace-PostgresStartup.ps1') -Bin $bin
        $report.probes = $trace.probes
        $report.failures = $trace.failures
        $report.traced = @($trace.threads | Where-Object image -eq 'probe-launcher' | Select-Object -ExpandProperty target -Unique).Count
        $report.external = @($trace.threads | Where-Object { $_.creator -ne $_.target -and $_.image -ne 'probe-launcher' }).Count
    } catch { $report.status = 'trace_unavailable' }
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
try { Enable-WebsitePostgresProtection }
finally {
    $output = Join-Path $DataRoot 'postgres-protection.json'
    $temp = "$output.$([guid]::NewGuid()).tmp"
    $report | ConvertTo-Json | Set-Content -LiteralPath $temp -Encoding UTF8
    [IO.File]::Move($temp,$output)
}
