# Integration check against disposable data. Run with Windows PowerShell.
param([Parameter(Mandatory)][string]$Bin)
$ErrorActionPreference = 'Stop'
$root = [IO.Directory]::CreateDirectory((Join-Path $env:TEMP ("GC startup " + [guid]::NewGuid()))).FullName
$data = Join-Path $root 'postgres-data'
$ctl = Join-Path $Bin 'pg_ctl.exe'
function Get-FreePort {
    $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    try { $socket.Start(); return $socket.LocalEndpoint.Port } finally { $socket.Stop() }
}
$port = Get-FreePort
function Start-WebsiteDatabase { & "$PSScriptRoot/../Recover-ManagedPostgres.ps1" -DataRoot $root -Bin $Bin -Port $port }
function Invoke-Query($sql) {
    $row = & (Join-Path $Bin 'psql.exe') -X -w -h 127.0.0.1 -p $port -U postgres -d postgres -Atc $sql
    if ($LASTEXITCODE) { throw 'Database query failed.' }
    return $row
}
try {
    $init = Start-Process (Join-Path $Bin 'initdb.exe') -ArgumentList @('-D',('"'+$data+'"'),'-U','postgres','-A','trust','--locale=C') -WindowStyle Hidden -Wait -PassThru
    if ($init.ExitCode) { throw "initdb exited $($init.ExitCode)" }
    Start-WebsiteDatabase
    Invoke-Query 'CREATE TABLE startup_test AS SELECT 42 AS value'
    $first = Get-Content "$data/postmaster.pid" -TotalCount 1
    Start-WebsiteDatabase
    if ((Get-Content "$data/postmaster.pid" -TotalCount 1) -ne $first) { throw 'Healthy server was restarted.' }
    & $ctl -D $data -m immediate -w stop
    if ($LASTEXITCODE) { throw 'Could not simulate an interrupted database.' }
    $oldPort = Get-FreePort
    Set-Content "$root/postgres-isolated.port" $oldPort
    $log = Get-ChildItem "$root/postgres-logs/*.log" | Select-Object -First 1
    $locked = [IO.File]::Open($log.FullName,'Open','Read','None')
    try { Start-WebsiteDatabase } finally { $locked.Dispose() }
    if (Test-Path "$root/postgres-isolated.port") { throw 'Legacy port marker remained after readiness.' }
    if ((Invoke-Query 'SELECT value FROM startup_test') -ne '42') { throw 'WAL recovery lost the committed row.' }
    & $ctl -D $data -m fast -w stop
    if ($LASTEXITCODE) { throw 'Test shutdown failed.' }
    # Keep the real PG17 mapping alive across shutdown, just like a surviving child.
    Start-WebsiteDatabase
    $mapping = [IO.MemoryMappedFiles.MemoryMappedFile]::OpenExisting(
        ('Global/PostgreSQL:' + $data.Replace('\','/')), [IO.MemoryMappedFiles.MemoryMappedFileRights]::Read)
    try {
        & $ctl -D $data -m fast -w stop
        if ($LASTEXITCODE) { throw 'Test shutdown with retained mapping failed.' }
        try { Start-WebsiteDatabase; throw 'Started while a previous mapping was in use.' }
        catch { if ($_.Exception.Message -notlike '*pg_ctl start exited*pre-existing shared memory block is still in use*') { throw } }
        $attempts = @(Get-ChildItem "$root/postgres-logs/*.log").Count
        try { Start-WebsiteDatabase; throw 'Retried while the mapping was still held.' }
        catch { if ($_.Exception.Message -notlike 'Waiting for the previous PostgreSQL instance*') { throw } }
        if (@(Get-ChildItem "$root/postgres-logs/*.log").Count -ne $attempts) { throw 'Unexpected PostgreSQL restart attempt.' }
    } finally { $mapping.Dispose() }
    $occupied = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,$port)
    $occupied.Server.ExclusiveAddressUse = $true
    $occupied.Start()
    try {
        try { Start-WebsiteDatabase; throw 'Occupied port accepted.' }
        catch { if ($_.Exception.Message -notlike '*pg_ctl start exited*') { throw } }
    } finally { $occupied.Stop() }
    Set-Content "$root/postgres-isolated.port" $oldPort
    $argsList = @('-D',('"'+$data+'"'),'-l',('"'+$root+'\legacy.log"'),'-o',('"-h 127.0.0.1 -p '+$oldPort+'"'),'-w','start')
    $legacy = Start-Process $ctl -ArgumentList $argsList -WindowStyle Hidden -PassThru
    $null = $legacy.Handle
    if (!$legacy.WaitForExit(65000)) { throw 'Legacy startup timed out.' }
    if ($legacy.ExitCode) { throw 'Legacy test setup failed.' }
    Start-WebsiteDatabase
    if ((Invoke-Query 'SELECT value FROM startup_test') -ne '42') { throw 'Legacy handoff failed.' }
    Write-Host 'Passed cold start, healthy reuse, interrupted shutdown, stale marker, locked log, retained shared memory, occupied port and live legacy handoff.'
} finally {
    $ErrorActionPreference = 'Continue'
    & $ctl -D $data status *> $null
    if ($LASTEXITCODE -eq 0) { & $ctl -D $data -m fast -w stop }
    & $ctl -D $data status *> $null
    if ($LASTEXITCODE -eq 3 -and [IO.Path]::GetDirectoryName($root) -eq [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\')) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
