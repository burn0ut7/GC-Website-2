# Older enrolled tasks pass their existing checkout lock during the transition to manual updates.
param([IO.FileStream]$ReleaseLock, [string]$ExpectedSha, [string]$ReleasePackage, [hashtable]$DatabaseSettings)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $root
. (Join-Path $PSScriptRoot 'Local-Database.ps1')
try {
    . (Join-Path $PSScriptRoot 'Ensure-Dotnet.ps1')
    # Existing Launch.cmd calls this script even on the first pull of the IIS bootstrap.
    if ($root -eq 'C:\www\GC-Website-2' -and (Test-Path "$env:windir\System32\inetsrv\appcmd.exe")) {
        $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
        if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Run Launch.cmd from an already elevated Administrator command prompt.'
        }
    }
    . (Join-Path $PSScriptRoot 'Checkout-Iis.ps1')
    $iisTarget = Get-CheckoutIisSite $root
    if ($ExpectedSha -and (!$iisTarget -or !$ReleaseLock -or (git rev-parse HEAD) -ne $ExpectedSha)) { throw 'Checkout release mismatch.' }
    if ($iisTarget) {
        $locks = New-Item -ItemType Directory -Force -Path (Join-Path $root '.local')
        if (!$ReleaseLock) { $iisLock = [IO.File]::Open((Join-Path $locks.FullName 'iis-launch.lock'),'OpenOrCreate','Write','None') }
        $iisTarget = Get-CheckoutIisSite $root
        if (!$iisTarget) { throw 'The IIS site changed during startup.' }
        # Collect a short standalone trace once per cluster after a recorded native crash.
        # This runs under the enrolled launch identity. IIS only reads the resulting summary.
        $traceRoot = Get-WebsiteDataRoot
        $traceReport = Join-Path $traceRoot 'postgres-probe-threads-v2.json'
        $traceBin = Join-Path $traceRoot 'tools\pgsql\bin'
        $needsTrace = !(Test-Path -LiteralPath $traceReport)
        # Only the enrolled package updater can opt the affected installation into
        # per-image exploit protection. Never grant the IIS pool policy access.
        $needsProtection = $ReleasePackage -and $DatabaseSettings.Port -and $env:GC_POSTGRES_BIN -and
            [IO.Path]::GetFullPath($env:GC_POSTGRES_BIN).TrimEnd('\') -eq $traceBin -and
            !(Test-Path -LiteralPath (Join-Path $traceRoot 'postgres-protection.json'))
        if (($needsTrace -or $needsProtection) -and (Test-Path -LiteralPath (Join-Path $traceRoot 'setup.xml')) -and
            (Test-Path -LiteralPath (Join-Path $traceBin 'postgres.exe'))) {
            try {
                $recentFault = Get-WinEvent -LogName Application -FilterXPath "*[System[Provider[@Name='Application Error'] and EventID=1000 and TimeCreated[timediff(@SystemTime) <= 86400000]] and EventData[Data='postgres.exe' and Data='c0000005']]" -MaxEvents 1 -ErrorAction SilentlyContinue
                if ($recentFault -and $needsTrace) {
                    $result = & (Join-Path $PSScriptRoot 'Trace-PostgresStartup.ps1') -Bin $traceBin
                    $result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$traceReport.tmp" -Encoding UTF8
                    [IO.File]::Move("$traceReport.tmp",$traceReport)
                }
                if ($recentFault -and $needsProtection) {
                    & (Join-Path $PSScriptRoot 'Protect-ManagedPostgres.ps1') -DataRoot $traceRoot -Port $DatabaseSettings.Port
                }
            } catch { Write-Warning "PostgreSQL application protection: $($_.Exception.Message)" }
        }
        if ($ReleasePackage -and $DatabaseSettings.Port -and (Test-Path -LiteralPath (Join-Path $traceRoot 'postgres-protection.json'))) {
            try {
                & (Join-Path $PSScriptRoot 'Protect-ManagedPostgres.ps1') -DataRoot $traceRoot -Port $DatabaseSettings.Port -Verify
            } catch { Write-Warning "Could not complete PostgreSQL protection verification." }
        }
        if ($ReleasePackage -and $iisTarget.Path -in @("$root\artifacts\iis\blue","$root\artifacts\iis\green")) {
            $liveDll = Join-Path $iisTarget.Path 'GC.Web.dll'
            $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($liveDll).ProductVersion
            if ($version -match '\+([0-9a-f]{40})$') {
                $liveSha = $Matches[1]
                if (Test-WebOnlyRelease $root $liveSha $ExpectedSha) {
                    $direct = @('--noproxy','*','--resolve',"new.globalconflicts.net:443:$($iisTarget.Address)")
                    if (!(Test-CheckoutRelease 'https://new.globalconflicts.net' $liveSha $direct)) {
                        throw 'The serving website or its database is unavailable. The website-only deployment stopped before the IIS switch.'
                    }
                    # Bind the single cutover to the successful host trial. Other web
                    # releases can legitimately change the serving SHA between these steps.
                    $trialPath = Join-Path $traceRoot 'postgres-protection-workload.json'
                    if ($DatabaseSettings.Port -and [DateTimeOffset]::UtcNow -lt [DateTimeOffset]'2026-12-13T15:37:18Z' -and
                        (Test-Path -LiteralPath $trialPath) -and
                        !(Test-Path -LiteralPath (Join-Path $traceRoot 'postgres-activation.json')) -and
                        !(Test-Path -LiteralPath (Join-Path $traceRoot 'postgres-activation.started')) -and
                        (Get-Content -LiteralPath $trialPath -Raw | ConvertFrom-Json).utc -eq '2026-12-13T13:37:18.1282939Z') {
                        $gameRunning = @(Get-Process -Name ArmaReforgerServer -ErrorAction SilentlyContinue).Count -gt 0
                        Write-Host "Game server running before website protection activation: $gameRunning"
                        $maintenance = [IO.FileStream]::new((Join-Path $root 'artifacts\maintenance-state\active'),[IO.FileMode]::CreateNew,
                            [IO.FileAccess]::Write,([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete),4096,[IO.FileOptions]::DeleteOnClose)
                        try {
                            & (Join-Path $PSScriptRoot 'Protect-ManagedPostgres.ps1') -DataRoot $traceRoot -Port $DatabaseSettings.Port -ActivationTask "GC Website Database - $($iisTarget.Name)" -OwnerPassword $DatabaseSettings.postgres
                        } finally { $maintenance.Dispose() }
                    }
                    Write-Host 'Installing website-only package. Keeping the worker running.'
                    Publish-CheckoutIisSite $iisTarget $root $false $ExpectedSha $ReleasePackage -ReuseSlotSettings
                    $workerTask = Get-ScheduledTask -TaskPath '\' -TaskName "GC Website Worker - $($iisTarget.Name)" -ErrorAction Stop
                    if ($workerTask.State -eq 'Ready') { $workerTask | Start-ScheduledTask -ErrorAction Stop }
                    exit 0
                }
            }
        }
        Install-IisHostingBundle
    }
    Ensure-WebsiteDotnet
    if ((Test-Path -LiteralPath 'C:\ArmAServers\scripts\reforger' -PathType Container) -or
        (Test-Path -LiteralPath 'C:\steamCMD\steamapps\common\Arma Reforger Server\ArmaReforgerServer.exe' -PathType Leaf)) {
        # Install on the game host even if the database is offline. Keep the serving worker's binaries untouched.
        $preflight = Join-Path $root 'artifacts\launcher-preflight'
        & dotnet build (Join-Path $root 'src\GC.Worker\GC.Worker.csproj') -c Release -o $preflight
        if ($LASTEXITCODE -eq 0) { & dotnet (Join-Path $preflight 'GC.Worker.dll') --prepare-lobby-launcher }
        if ($LASTEXITCODE) { Write-Warning 'GC Lobby launcher preparation failed. The worker will retry before launching a mission.' }
    }
    $config = $null
    $localConfig = Join-Path $root 'appsettings.json'
    if (Test-Path -LiteralPath $localConfig) {
        $config = Get-Content -LiteralPath $localConfig -Raw | ConvertFrom-Json
        $pgRoot = $config.LocalPostgresRoot
        if ($pgRoot -and !$env:ConnectionStrings__Gc) {
            $pgCtl = Join-Path $pgRoot 'postgres\bin\pg_ctl.exe'
            $pgData = Join-Path $pgRoot 'data'
            & $pgCtl -D $pgData status *> $null
            if ($LASTEXITCODE -eq 3) {
                Write-Host 'Starting the website database...'
                & $pgCtl -D $pgData -l (Join-Path $pgRoot 'logs\postgres.log') -w start
            }
            if ($LASTEXITCODE -ne 0) { throw 'The website database could not start.' }
        }
    }
    $managed = !$env:ConnectionStrings__Gc -and !$config.LocalPostgresRoot -and ($config.Storage.Managed -or !$config.ConnectionStrings.Gc)
    if ($ReleasePackage -and (!$iisTarget -or !$managed -or !(Test-Path -LiteralPath (Join-Path (Get-WebsiteDataRoot) 'setup.xml')))) {
        throw 'Managed deployment no longer matches the enrolled checkout and database.'
    }
    $workerConfig = Join-Path $root 'appsettings.Worker.Local.json'
    if ($managed) {
        if (!$config.Storage.Managed -and (Test-Path $workerConfig) -and (Get-Content -LiteralPath $workerConfig -Raw | ConvertFrom-Json).ConnectionStrings.Gc) { throw 'An existing worker database connection was found. Set the matching website connection or clear both to use the managed database.' }
        $storage = Get-WebsiteDataRoot
        if ($iisTarget) {
            $gameRunning = @(Get-Process -Name ArmaReforgerServer -ErrorAction SilentlyContinue).Count -gt 0
            Write-Host "Game server running before website database setup: $gameRunning"
            $logPaths = @((Get-ManagedPostgresLog $storage),(Join-Path $storage 'postgres.log'),(Join-Path $storage 'postgres-diagnostic.log'))
            foreach ($path in ($logPaths | Select-Object -Unique)) {
                $name = [IO.Path]::GetFileName($path)
                if (Test-Path -LiteralPath $path) {
                    $tail = Get-Content -LiteralPath $path -Tail 80 -ErrorAction Continue
                    $signals = @($tail | Select-String -AllMatches -Pattern 'FATAL|PANIC|recovery|shut down|ready to accept connections|access violation|failed' |
                        ForEach-Object { $_.Matches.Value } | Sort-Object -Unique)
                    Write-Host "$name (last 80 lines): $($signals -join ', ')"
                    # Preserve the supervisor's actual crash and shutdown records in the
                    # launch transcript. Adjacent SQL and client details stay in PGDATA.
                    $tail | Where-Object { $_ -match '\bLOG:\s+(?:(?:server|WAL writer|startup|background writer|checkpointer) process \(PID \d+\) was terminated by exception 0x[0-9a-f]+|shutting down due to startup process failure)\s*$' } |
                        Select-Object -Last 4 | ForEach-Object { Write-Host $_ }
                } else { Write-Host "No $name present." }
            }
        }
        # Build setup separately so a failed database check leaves the serving processes in place.
        $setupBuild = Join-Path $root 'artifacts/database-setup'
        & dotnet build (Join-Path $root 'GC.Web.csproj') -c Release -o $setupBuild
        if ($LASTEXITCODE -ne 0) { throw 'Database setup build failed.' }
        if (!$ReleasePackage -and (Test-Path -LiteralPath (Join-Path $storage 'setup.xml')) -and
            $iisTarget.Path -in @("$root\artifacts\iis\blue","$root\artifacts\iis\green")) {
            $updateOptions = @{ManagedRoot=$storage; ManagedBin=(Find-PostgresBin); ManagedPort=(Import-Clixml (Join-Path $storage 'setup.xml')).Port}
            & (Join-Path $PSScriptRoot 'Install-IisUpdates.ps1') -SiteName $iisTarget.Name -PublicOrigin 'https://new.globalconflicts.net' -Checkout $root @updateOptions
            $updatesInstalled = $true
        }
        if ($ReleasePackage) {
            # The watchdog executes its installed copy even after the checkout has advanced.
            $dir = Join-Path $env:ProgramFiles "GC Website Updates\$($iisTarget.Name)"
            foreach ($file in 'PostgresMapping.cs','Recover-ManagedPostgres.ps1') {
                $installed = Join-Path $dir $file
                $staged = "$installed.$([guid]::NewGuid()).tmp"
                try {
                    [IO.File]::Copy((Join-Path $PSScriptRoot $file), $staged)
                    if ([IO.File]::Exists($installed)) { [IO.File]::Replace($staged,$installed,"$staged.previous") }
                    else { [IO.File]::Move($staged,$installed) }
                } finally {
                    [IO.File]::Delete($staged)
                    [IO.File]::Delete("$staged.previous")
                }
            }
        }
        $databaseTask = if ($ReleasePackage -or $updatesInstalled) { "GC Website Database - $($iisTarget.Name)" }
        $connections = Initialize-LocalDatabase $storage (Join-Path $setupBuild 'GC.Web.dll') $DatabaseSettings $databaseTask
    }
    if ($managed -and $iisTarget) {
        & (Join-Path $PSScriptRoot 'Install-DesktopMissionTask.ps1') -Checkout $root
        $workerName = "GC Website Worker - $($iisTarget.Name)"
        $existingWorker = Get-ScheduledTask -TaskName $workerName -ErrorAction SilentlyContinue
        if ($existingWorker.State -eq 'Running') { Stop-ScheduledTask -TaskName $workerName }
    }
    # Only this checkout's website processes; never stop all dotnet processes.
    $processes = @(Get-CimInstance Win32_Process | Where-Object {
        $commandLine = ([string]$_.CommandLine).Replace('/', '\')
        ($_.Name -in @('GC.Web.exe','GC.Worker.exe') -and ([string]$_.ExecutablePath).StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) -or
        ($_.Name -eq 'dotnet.exe' -and $_.CommandLine -match 'GC\.(Web|Worker)(\.dll|\.csproj)' -and
            $commandLine.IndexOf($root + '\',[StringComparison]::OrdinalIgnoreCase) -ge 0)
    })
    foreach ($process in $processes) {
        Write-Host "Stopping previous website instance ($($process.ProcessId))..."
        Stop-Process -Id $process.ProcessId -ErrorAction Stop
        Wait-Process -Id $process.ProcessId -Timeout 15 -ErrorAction SilentlyContinue
    }
    if (!$iisTarget -or !$managed) {
        Write-Host 'Building website...'
        & dotnet build (Join-Path $root 'GC.Web.csproj') -c Release
        if ($LASTEXITCODE -ne 0) { throw 'Build failed. The website was not started.' }
    }
    if ($managed) {
        $env:Storage__DataDirectory = Join-Path $storage 'postgres-data'
        $env:Storage__BackupDirectory = Join-Path $storage 'backups'
        foreach ($setting in @(@('Auth__KeysPath','keys',$config.Auth.KeysPath),@('Ingest__ArchivePath','archive',$config.Ingest.ArchivePath),@('Maps__StoragePath','maps',$config.Maps.StoragePath))) {
            if (![Environment]::GetEnvironmentVariable($setting[0])) {
                $path=if($setting[2]){[IO.Path]::GetFullPath($setting[2])}else{Join-Path $storage $setting[1]}
                [Environment]::SetEnvironmentVariable($setting[0],$path)
            }
        }
        Write-Host "Database files: $env:Storage__DataDirectory"
        Write-Host "Database backups: $env:Storage__BackupDirectory (run Backup-Database.cmd)"
    }
    $worker = $null
    if ($managed -or (Test-Path -LiteralPath $workerConfig)) {
        & dotnet build (Join-Path $root 'src\GC.Worker\GC.Worker.csproj') -c Release
        if ($LASTEXITCODE -ne 0) { throw 'Worker build failed. The website was not started.' }
        $logs = Join-Path $root '.local'
        New-Item -ItemType Directory -Force -Path $logs | Out-Null
        $workerDll = Join-Path $root 'src\GC.Worker\bin\Release\net10.0\GC.Worker.dll'
        if ($managed) { $env:ConnectionStrings__Gc=$connections.Worker }
        if (!$workerName) {
            $worker = Start-Process dotnet -ArgumentList @('"' + $workerDll + '"') -WorkingDirectory $root -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $logs 'worker.log') -RedirectStandardError (Join-Path $logs 'worker-error.log')
        }
    }
    if ($managed) { $env:ConnectionStrings__Gc=$connections.Web }
    if ($iisTarget) {
        Publish-CheckoutIisSite $iisTarget $root $managed (git rev-parse HEAD) $ReleasePackage
        if (!$ReleasePackage -and !$updatesInstalled) {
            $updateOptions = @{}
            if ($managed) { $updateOptions = @{ManagedRoot=$storage; ManagedBin=(Find-PostgresBin); ManagedPort=(Import-Clixml (Join-Path $storage 'setup.xml')).Port} }
            & (Join-Path $PSScriptRoot 'Install-IisUpdates.ps1') -SiteName $iisTarget.Name -PublicOrigin 'https://new.globalconflicts.net' -Checkout $root @updateOptions
        }
        if ($workerName) { Start-ScheduledTask -TaskName $workerName }
        if ($managed) {
            $installation = Join-Path $env:ProgramFiles "GC Website Updates\$($iisTarget.Name)"
            $backupName = "GC Website Capture Backup - $($iisTarget.Name)"
            $previous = Get-ScheduledTask -TaskName $backupName -ErrorAction SilentlyContinue
            $backupAction = New-ScheduledTaskAction -Execute "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}\Start-ManagedBackup.ps1" -SiteDirectory "{1}"' -f $PSScriptRoot,$installation)
            if (!$previous -or $previous.Actions.Arguments -ne $backupAction.Arguments) {
                $principal = (Get-ScheduledTask -TaskName "GC Website Database - $($iisTarget.Name)").Principal
                $settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours 6)
                Register-ScheduledTask -TaskName $backupName -Principal $principal -Action $backupAction -Trigger (New-ScheduledTaskTrigger -Daily -At '03:00') -Settings $settings -Force | Out-Null
                Start-ScheduledTask -TaskName $backupName
            } elseif ($previous.State -ne 'Running' -and (Get-ScheduledTaskInfo -TaskName $backupName).LastTaskResult -ne 0) {
                Start-ScheduledTask -TaskName $backupName
            }
        }
        if ($worker -and $worker.HasExited) { throw "The website worker exited. See .local\worker-error.log." }
        Write-Host 'Website updates are available from Diagnostics > Refresh from GitHub.'
        exit 0
    }
    Write-Host 'Starting website. Open the listening address printed below. Press Ctrl+C to stop.'
    if (Test-Path -LiteralPath $localConfig) { $env:GC_WEB_CONFIG_PATH = $localConfig }
    try { & dotnet (Join-Path $root 'artifacts\build\web\bin\Release\net10.0\GC.Web.dll') }
    finally { if ($worker -and -not $worker.HasExited) { Stop-Process -Id $worker.Id } }
    exit $LASTEXITCODE
} catch {
    if ($existingWorker -and (Get-ScheduledTask -TaskName $workerName).State -ne 'Running') {
        Start-ScheduledTask -TaskName $workerName -ErrorAction SilentlyContinue
    }
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
} finally {
    if ($iisLock) { $iisLock.Dispose() }
}
