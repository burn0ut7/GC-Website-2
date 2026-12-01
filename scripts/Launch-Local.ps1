param([IO.FileStream]$ReleaseLock, [string]$ExpectedSha)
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
            $elevated = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
            exit $elevated.ExitCode
        }
    }
    . (Join-Path $PSScriptRoot 'Checkout-Iis.ps1')
    $iisTarget = Get-CheckoutIisSite $root
    if ($ExpectedSha -and (!$iisTarget -or !$ReleaseLock -or (git rev-parse HEAD) -ne $ExpectedSha)) { throw 'Release target mismatch.' }
    if ($iisTarget) {
        $locks = New-Item -ItemType Directory -Force -Path (Join-Path $root '.local')
        if (!$ReleaseLock) { $iisLock = [IO.File]::Open((Join-Path $locks.FullName 'iis-launch.lock'),'OpenOrCreate','Write','None') }
        $iisTarget = Get-CheckoutIisSite $root
        if (!$iisTarget) { throw 'The IIS site changed during startup.' }
        Install-IisHostingBundle
    }
    Ensure-WebsiteDotnet
    $config = $null
    $localConfig = Join-Path $root 'appsettings.Local.json'
    if ($iisTarget -and !(Test-Path -LiteralPath $localConfig) -and (Test-Path -LiteralPath (Join-Path $root 'artifacts\web\appsettings.Local.json'))) {
        $localConfig = Join-Path $root 'artifacts\web\appsettings.Local.json'
    }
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
    # IIS serves a published slot, so build before pausing its managed worker.
    if ($iisTarget) {
        & dotnet build (Join-Path $root 'GC.Web.csproj') -c Release
        if ($LASTEXITCODE) { throw 'Website build failed.' }
        & dotnet build (Join-Path $root 'src/GC.Worker/GC.Worker.csproj') -c Release --artifacts-path (Join-Path $root 'artifacts/worker-build')
        if ($LASTEXITCODE) { throw 'Worker preflight build failed.' }
    }
    if ($iisTarget) {
        $workerTask = Get-ScheduledTask -TaskName "GC Website Worker - $($iisTarget.Name)" -ErrorAction SilentlyContinue
        if ($workerTask -and $workerTask.State -eq 'Running') { $workerTask | Stop-ScheduledTask }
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
    if (!$iisTarget) {
        Write-Host 'Building website...'
        & dotnet build (Join-Path $root 'GC.Web.csproj') -c Release
        if ($LASTEXITCODE) { throw 'Build failed.' }
    }
    $managed = !$env:ConnectionStrings__Gc -and !$config.LocalPostgresRoot -and ($config.Storage.Managed -or !$config.ConnectionStrings.Gc)
    $workerConfig = Join-Path $root 'appsettings.Worker.Local.json'
    if ($managed) {
        if (!$config.Storage.Managed -and (Test-Path $workerConfig) -and (Get-Content -LiteralPath $workerConfig -Raw | ConvertFrom-Json).ConnectionStrings.Gc) { throw 'An existing worker database connection was found. Set the matching website connection or clear both to use the managed database.' }
        $storage = Get-WebsiteDataRoot
        $connections = Initialize-LocalDatabase $storage (Join-Path $root 'artifacts/build/web/bin/Release/net10.0/GC.Web.dll')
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
        if (!($managed -and $iisTarget)) {
            $worker = Start-Process dotnet -ArgumentList @('"' + $workerDll + '"') -WorkingDirectory $root -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $logs 'worker.log') -RedirectStandardError (Join-Path $logs 'worker-error.log')
        }
    }
    if ($managed) { $env:ConnectionStrings__Gc=$connections.Web }
    if ($iisTarget) {
        Publish-CheckoutIisSite $iisTarget $root $config $managed
        $installArgs = @{}
        if ($managed) { $installArgs.ManagedStorage = $storage }
        if ($ExpectedSha) { $installArgs.Unattended = $true }
        & (Join-Path $PSScriptRoot 'Install-IisUpdates.ps1') @installArgs -SiteName $iisTarget.Name -PublicOrigin 'https://new.globalconflicts.net' -Checkout $root
        if ($managed) {
            $savedPassword = $env:PGPASSWORD
            try {
                $pg = Import-Clixml (Join-Path $storage 'setup.xml')
                $env:PGPASSWORD = Read-LocalSecret $pg.gc_worker
                $psql = Join-Path (Find-PostgresBin) 'psql.exe'
                $pgArgs = @('-X','-w','-tA','-h','127.0.0.1','-p',"$($pg.Port)",'-U','gc_worker','-d','gc_website2')
                $start = & $psql @pgArgs -c 'select extract(epoch from clock_timestamp())'
                if ($LASTEXITCODE -or $start -notmatch '^\d+(\.\d+)?$') { throw 'Could not check the worker database.' }
                $deadline = [datetime]::UtcNow.AddSeconds(90)
                do {
                    $heartbeat = & $psql @pgArgs -c "select exists (select from gc.worker_heartbeat where name='scheduler' and last_seen_at > to_timestamp($start))"
                    if (!$LASTEXITCODE -and $heartbeat -eq 't') { break }
                    Start-Sleep -Seconds 2
                } while ([datetime]::UtcNow -lt $deadline)
                $runningWorker = Get-ScheduledTask -TaskName "GC Website Worker - $($iisTarget.Name)"
                if ($heartbeat -ne 't' -or $runningWorker.State -ne 'Running') { throw 'The updated worker did not record a heartbeat.' }
                $activeSite = Get-CheckoutIisSite $root
                $revision = git rev-parse HEAD
                $activeVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $activeSite.Path 'GC.Web.dll')).ProductVersion
                if ($revision -notmatch '^[0-9a-f]{40}$' -or $activeVersion -notlike "*+$revision") { throw 'Installed revision mismatch.' }
                Set-Content -LiteralPath (Join-Path $activeSite.Path 'App_Data\worker-release.txt') -Value $revision -Encoding ascii
            } finally { $env:PGPASSWORD = $savedPassword }
        }
        Write-Host 'Automatic deployment enabled. GitHub will notify IIS after each successful main release.'
        exit 0
    }
    Write-Host 'Starting website. Open the listening address printed below. Press Ctrl+C to stop.'
    try { & dotnet (Join-Path $root 'artifacts\build\web\bin\Release\net10.0\GC.Web.dll') }
    finally { if ($worker -and -not $worker.HasExited) { Stop-Process -Id $worker.Id } }
    exit $LASTEXITCODE
} catch {
    if ($workerTask -and (Get-ScheduledTask -TaskName $workerTask.TaskName).State -ne 'Running') {
        Start-ScheduledTask -TaskName $workerTask.TaskName -ErrorAction SilentlyContinue
    }
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
} finally { if ($iisLock) { $iisLock.Dispose() } }
