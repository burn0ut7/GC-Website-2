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
    # Reproduce the production failure in this disposable cluster. Hold its own
    # bgwriter still while the postmaster exits, leaving the real section open.
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class StartupTestThreads {
    [DllImport("kernel32.dll", SetLastError=true)] public static extern IntPtr OpenThread(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError=true)] public static extern uint SuspendThread(IntPtr thread);
    [DllImport("kernel32.dll")] public static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
}
"@
    foreach ($role in 'bgwriter','startup','checkpointer','wal_writer') {
        if ($role -eq 'startup') {
            & $ctl -D $data -m fast -w stop
            if ($LASTEXITCODE) { throw 'Unable to prepare the disposable recovery target.' }
            [IO.File]::WriteAllText((Join-Path $data 'standby.signal'),'')
            $standby = Start-Process $ctl -ArgumentList @('-D',('"'+$data+'"'),'-l',('"'+$root+'\standby.log"'),'-o',('"-h 127.0.0.1 -p '+$port+'"'),'-w','start') -WindowStyle Hidden -PassThru
            $null = $standby.Handle
            if (!$standby.WaitForExit(65000) -or $standby.ExitCode) { throw 'Disposable standby startup failed.' }
            if ((Invoke-Query 'SELECT pg_is_in_recovery()') -ne 't') { throw 'Fixture did not enter WAL recovery.' }
        }
        $marker = @(Get-Content "$data/postmaster.pid" -TotalCount 4)
        if ([IO.Path]::GetFullPath($marker[1]) -ne $data -or $marker[3] -ne "$port") { throw 'Unexpected test cluster.' }
        $parent = Get-Process -Id ([int]$marker[0])
        $null = $parent.Handle
        $candidate = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($parent.Id) AND Name='postgres.exe'" |
            Where-Object { $_.CommandLine.Contains(('--forkchild="{0}"' -f $role)) })
        if ($candidate.Count -ne 1) { throw 'Disposable cluster has no unique target child.' }
        $child = Get-Process -Id $candidate[0].ProcessId
        $null = $child.Handle
        $threads = @()
        try {
            foreach ($thread in $child.Threads) {
                $handle = [StartupTestThreads]::OpenThread(2,$false,$thread.Id)
                if ($handle -eq [IntPtr]::Zero) { throw 'Cannot open fixture thread.' }
                $threads += $handle
                if ([StartupTestThreads]::SuspendThread($handle) -eq [uint32]::MaxValue) { throw 'Cannot suspend fixture writer.' }
            }
            $parent.Kill()
            if (!$parent.WaitForExit(5000)) { throw 'Fixture supervisor did not exit.' }
            $parent.Dispose()
            Start-Sleep -Seconds 2
            # A second cluster using the same binary has an unrelated retained section.
            # Its recovery check must leave the first cluster's orphan alone.
            $otherRoot = Join-Path $root 'other'
            $otherData = [IO.Directory]::CreateDirectory((Join-Path $otherRoot 'postgres-data')).FullName
            Set-Content -LiteralPath (Join-Path $otherData 'PG_VERSION') -Value '17'
            $unrelated = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateNew(('Global/PostgreSQL:' + $otherData.Replace('\','/')),4096)
            try {
                try { & "$PSScriptRoot/../Recover-ManagedPostgres.ps1" -DataRoot $otherRoot -Bin $Bin -Port (Get-FreePort); throw 'Unexpected startup.' }
                catch { if ($_.Exception.Message -notlike 'Waiting for the previous PostgreSQL instance*') { throw } }
                if ($child.HasExited) { throw 'Recovery terminated a different cluster writer.' }
            } finally { $unrelated.Dispose() }
            if ($role -eq 'startup') { [IO.File]::Delete((Join-Path $data 'standby.signal')) }
            Start-WebsiteDatabase
            if (!$child.HasExited -or (Invoke-Query 'SELECT value FROM startup_test') -ne '42') { throw 'Orphan recovery failed.' }
            if (!(Select-String -LiteralPath "$root/postgres-recovery.log" -SimpleMatch "$role child $($child.Id) " -Quiet)) { throw 'Recovery audit missing.' }
        } finally {
            foreach ($handle in $threads) {
                [void][StartupTestThreads]::ResumeThread($handle)
                [void][StartupTestThreads]::CloseHandle($handle)
            }
            $child.Dispose()
            $parent.Dispose()
        }
    }
    # An already-running supervisor with hot standby disabled becomes ready
    # only after promotion. The fixture promotes it while the launcher waits.
    & $ctl -D $data -m fast -w stop
    if ($LASTEXITCODE) { throw 'Could not stop the readiness fixture.' }
    [IO.File]::WriteAllText((Join-Path $data 'standby.signal'),'')
    $standbyLog = Join-Path $root 'waiting.log'
    $argsList = @('-D',('"'+$data+'"'),'-l',('"'+$standbyLog+'"'),'-o',('"-h 127.0.0.1 -p '+$port+' -c hot_standby=off"'),'-W','start')
    $standby = Start-Process $ctl -ArgumentList $argsList -WindowStyle Hidden -PassThru
    $null = $standby.Handle
    if (!$standby.WaitForExit(5000) -or $standby.ExitCode) { throw 'Delayed readiness fixture failed to start.' }
    $wait = [Diagnostics.Stopwatch]::StartNew()
    while (!(Select-String -LiteralPath $standbyLog -SimpleMatch 'entering standby mode' -Quiet -ErrorAction SilentlyContinue)) {
        if ($wait.Elapsed.TotalSeconds -gt 20) { throw 'Fixture did not enter standby.' }
        Start-Sleep -Milliseconds 200
    }
    # Reproduce the stale ready marker seen by pg_ctl during postmaster crash
    # recovery. The disposable standby continues to reject real connections.
    $markerPath = Join-Path $data 'postmaster.pid'
    $lines = [IO.File]::ReadAllLines($markerPath)
    $lines[7] = 'ready   '
    [IO.File]::WriteAllLines($markerPath, $lines)
    & (Join-Path $Bin 'pg_isready.exe') -q -h 127.0.0.1 -p $port -t 2
    if ($LASTEXITCODE -ne 1) { throw 'Fixture should reject connections despite its ready marker.' }
    $startingPid = Get-Content "$data/postmaster.pid" -TotalCount 1
    $promotion = Start-Job -ArgumentList $ctl,$data -ScriptBlock {
        param($control,$cluster)
        Start-Sleep -Seconds 3
        & $control -D $cluster -w -t 30 promote
        if ($LASTEXITCODE) { throw 'Fixture promotion failed.' }
    }
    try {
        Start-WebsiteDatabase
        $null = Receive-Job $promotion -Wait -ErrorAction Stop
        if ((Get-Content "$data/postmaster.pid" -TotalCount 1) -ne $startingPid -or
            (Invoke-Query 'SELECT value FROM startup_test') -ne '42') { throw 'Launcher did not wait for the existing supervisor.' }
    } finally { Remove-Job $promotion -Force }
    & {
        . (Join-Path $PSScriptRoot '../Local-Database.ps1')
        $fixture = @{ Attempts = 0; Repairs = 0 }
        Invoke-DatabaseSetupStep 'interrupted migration' -Recover { $fixture.Repairs++ } -operation {
            $fixture.Attempts++
            if ($fixture.Attempts -le 2) { cmd.exe /d /c 'echo server closed the connection & exit /b 1' }
            else { cmd.exe /d /c 'exit /b 0' }
        }
        if ($fixture.Attempts -ne 3 -or $fixture.Repairs -ne 2) { throw 'Migration recovery missed a second interruption.' }
    }
    Write-Host 'Passed cold start, healthy reuse, interrupted shutdown, stale marker, locked log, retained shared memory, occupied port, live legacy handoff, orphan recovery and foreign-cluster protection.'
} finally {
    $ErrorActionPreference = 'Continue'
    & $ctl -D $data status *> $null
    if ($LASTEXITCODE -eq 0) { & $ctl -D $data -m fast -w stop }
    & $ctl -D $data status *> $null
    if ($LASTEXITCODE -eq 3 -and [IO.Path]::GetDirectoryName($root) -eq [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\')) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
