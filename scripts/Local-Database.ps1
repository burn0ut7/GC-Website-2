# Private, per-Windows-user installation used by Launch.cmd.
. (Join-Path $PSScriptRoot 'ManagedPostgresLog.ps1')
function Get-WebsiteDataRoot {
    $checkout = Split-Path $PSScriptRoot -Parent
    if ($env:GC_WEBSITE_DATA) {
        $path = [IO.Path]::GetFullPath($env:GC_WEBSITE_DATA).TrimEnd('\','/')
        if (($path -eq $checkout -or $path.StartsWith($checkout+'\',[StringComparison]::OrdinalIgnoreCase)) -and $path -ne (Join-Path $checkout 'data')) {
            throw 'Use the checkout data folder or a private location outside the checkout for GC_WEBSITE_DATA.'
        }
        return $path
    }
    $previous = Join-Path $env:LOCALAPPDATA 'GCWebsite\Website2'
    $storage = Join-Path (Split-Path $PSScriptRoot -Parent) 'data'
    if ((Test-Path (Join-Path $previous 'setup.xml')) -and !(Test-Path (Join-Path $storage 'setup.xml'))) {
        throw "Found an existing installation at $previous. Stop its PostgreSQL cluster and copy its storage into $storage, or set GC_WEBSITE_DATA to $previous."
    }
    return $storage
}
function Find-PostgresBin {
    if ($env:GC_POSTGRES_BIN) { $bin = $env:GC_POSTGRES_BIN }
    elseif (Test-Path (Join-Path (Get-WebsiteDataRoot) 'tools/pgsql/bin/pg_ctl.exe')) { $bin = Join-Path (Get-WebsiteDataRoot) 'tools/pgsql/bin' }
    elseif ($found = Get-Command pg_ctl.exe -ErrorAction SilentlyContinue) { $bin = Split-Path $found.Source }
    else {
        $bin = Get-ChildItem "$env:ProgramFiles\PostgreSQL\*\bin\pg_ctl.exe" -ErrorAction SilentlyContinue |
            Sort-Object { [int]($_.Directory.Parent.Name.Split('.')[0]) } -Descending |
            Select-Object -First 1 -ExpandProperty DirectoryName
    }
    if (!$bin -or !(Test-Path (Join-Path $bin 'initdb.exe'))) {
        if ($env:GC_POSTGRES_BIN) { throw 'GC_POSTGRES_BIN does not contain PostgreSQL server tools.' }
        $bin = Install-PortablePostgres
    }
    return $bin
}
function Install-PortablePostgres {
    $tools = Join-Path (Get-WebsiteDataRoot) 'tools'
    $stage = Join-Path $tools ("download-" + [guid]::NewGuid())
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    $zip = Join-Path $stage 'postgres.zip'
    try {
        Write-Host 'Installing PostgreSQL 17 tools for this website (first launch)...'
        & curl.exe --fail --location --silent --show-error --retry 2 -o $zip 'https://get.enterprisedb.com/postgresql/postgresql-17.12-1-windows-x64-binaries.zip'
        if ($LASTEXITCODE -or (Get-FileHash $zip).Hash -ne 'A2CD8A774389347B70BE7748AC4A37EF43CB6EE539C5FC3E85AE264B15E4A04C') { throw 'PostgreSQL download failed verification.' }
        & tar.exe -xf $zip -C $stage pgsql/bin pgsql/lib pgsql/share
        if ($LASTEXITCODE) { throw 'Could not unpack PostgreSQL.' }
        $runtime = Join-Path ([Environment]::SystemDirectory) 'vcruntime140.dll'
        if (!(Test-Path -LiteralPath $runtime)) {
            $installer = Join-Path $stage 'vc_redist.x64.exe'
            & curl.exe --fail --location --silent --show-error -o $installer 'https://aka.ms/vs/17/release/vc_redist.x64.exe'
            if ($LASTEXITCODE) { throw 'Could not download the Microsoft Visual C++ runtime.' }
            $signature = Get-AuthenticodeSignature -FilePath $installer
            if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation,') { throw 'Unexpected Visual C++ installer signature.' }
            $process = Start-Process -FilePath $installer -ArgumentList '/install /quiet /norestart' -WindowStyle Hidden -Wait -PassThru
            if ($process.ExitCode -notin 0,3010) { throw "Visual C++ installation returned $($process.ExitCode)." }
        }
        Publish-LocalToolDirectory (Join-Path $stage 'pgsql') (Join-Path $tools 'pgsql')
        return Join-Path $tools 'pgsql/bin'
    } finally {
        if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($stage)) -eq [IO.Path]::GetFullPath($tools)) {
            Remove-Item -LiteralPath $stage -Recurse -Force
        }
    }
}
function Publish-LocalToolDirectory($source, $destination) {
    # Antivirus can briefly hold a just-extracted executable open on Windows.
    for ($attempt = 0; ; $attempt++) {
        try { [IO.Directory]::Move($source, $destination); return }
        catch [UnauthorizedAccessException] { if ($attempt -ge 8) { throw }; Start-Sleep -Milliseconds 500 }
    }
}
function Invoke-PgTool($name, [string[]]$arguments) {
    & (Join-Path $bin "$name.exe") @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$name failed. Check the database folder and PostgreSQL log." }
}
function Read-LocalSecret($secure) {
    return [Net.NetworkCredential]::new('', $secure).Password
}
function Test-PostgresRuntime($bin, $root) {
    $exe = Join-Path $bin 'postgres.exe'
    if ([IO.Path]::GetFullPath($bin) -eq [IO.Path]::GetFullPath((Join-Path $root 'tools/pgsql/bin'))) {
        # Fingerprint the executable files from the SHA256-pinned EDB archive in Install-PortablePostgres.
        $entries = @(Get-ChildItem -LiteralPath $bin -File | Where-Object Extension -in '.exe','.dll' | ForEach-Object {
            $_.Name.ToLowerInvariant() + '=' + (Get-FileHash -LiteralPath $_.FullName).Hash
        })
        [Array]::Sort($entries,[StringComparer]::Ordinal)
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($entries -join "`n")))).Replace('-','') }
        finally { $sha.Dispose() }
        if ($hash -eq '6AC737CC5A961F73946AB5807F3C397681B95FF2C19976EB0BB22FC44DD429FB') {
            Write-Host 'PostgreSQL bin executables and DLLs match the pinned 17.12 Windows package.'
        } else { Write-Warning "Installed PostgreSQL bin executables or DLLs differ from the pinned 17.12 package (SHA256 $hash)." }
    }
    for ($i = 1; $i -le 8; $i++) {
        $process = Start-Process $exe -ArgumentList '-V' -WindowStyle Hidden -PassThru
        try {
            if (!$process.WaitForExit(5000)) {
                $process.Kill()
                throw 'postgres.exe -V timed out before opening a database.'
            }
            if ($process.ExitCode) { throw ('postgres.exe -V exited with 0x{0:X8} before opening a database.' -f $process.ExitCode) }
        } finally { $process.Dispose() }
    }
    Write-Host 'PostgreSQL completed eight standalone version checks.'
}
function Test-IsolatedPostgres($bin, $root) {
    # Use a fresh cluster with the installed binaries, independently of the site's data and configuration.
    $probe = Join-Path $root ('postgres-test-' + [guid]::NewGuid().ToString('N'))
    $cluster = Join-Path $probe 'cluster'
    $passwordFile = Join-Path $probe 'init-password.tmp'
    $savedPassword = $env:PGPASSWORD
    $removeProbe = $true
    $ctl = Join-Path $bin 'pg_ctl.exe'
    $probeLog = Join-Path $root 'postgres-isolation-test.log'
    $dumpFolder = $null
    New-Item -ItemType Directory -Path $probe -ErrorAction Stop | Out-Null
    try {
        $env:PGPASSWORD = [guid]::NewGuid().ToString('N')
        [IO.File]::WriteAllText($passwordFile, $env:PGPASSWORD)
        & (Join-Path $bin 'initdb.exe') -D $cluster -U postgres -A scram-sha-256 -E UTF8 --locale=C "--pwfile=$passwordFile" *> $null
        if ($LASTEXITCODE) { throw 'Could not initialize the isolated test cluster.' }
        $dumpFolder = Join-Path $cluster 'crashdumps'
        New-Item -ItemType Directory -Path $dumpFolder -ErrorAction Stop | Out-Null
        $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        $socket.Start()
        try { $port = $socket.LocalEndpoint.Port } finally { $socket.Stop() }
        $removeProbe = $false
        $start = Start-Process $ctl -ArgumentList @('-D',('"'+$cluster+'"'),'-l',('"'+$probeLog+'"'),'-o',('"-h 127.0.0.1 -p '+$port+'"'),'-w','start') -WindowStyle Hidden -PassThru
        $start.WaitForExit()
        if ($start.ExitCode) { throw "Isolated database startup failed. See $probeLog." }
        & (Join-Path $bin 'psql.exe') -X -w -h 127.0.0.1 -p $port -U postgres -d postgres -v ON_ERROR_STOP=1 -qAt -c 'SELECT pg_sleep(45)' | Out-Null
        if ($LASTEXITCODE) { throw "The fresh cluster also lost its connection. See $probeLog." }
        Write-Host 'Isolation result: the same PostgreSQL binaries held a connection for 45 seconds with fresh data and default settings.'
        $backup = Get-ChildItem -LiteralPath (Join-Path $root 'backups') -Filter 'website-*.dump' -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($backup) {
            $testArgs = @('-w','-h','127.0.0.1','-p',"$port",'-U','postgres')
            & (Join-Path $bin 'createdb.exe') @testArgs gc_recovery_test
            if ($LASTEXITCODE) { throw 'Could not create the isolated restore database.' }
            & (Join-Path $bin 'pg_restore.exe') @testArgs --exit-on-error --single-transaction --no-owner --no-acl -d gc_recovery_test $backup.FullName
            if ($LASTEXITCODE) { throw "Isolated restore of $($backup.Name) failed." }
            Write-Host "Restore test passed: $($backup.Name) restored into the isolated database."
        }
    } finally {
        $env:PGPASSWORD = $savedPassword
        if (Test-Path -LiteralPath $passwordFile) { [IO.File]::Delete($passwordFile) }
        if (!$removeProbe) {
            # pg_ctl writes normal "no server" status to stderr. Cleanup must not mask the original fault.
            $removeProbe = & {
                $ErrorActionPreference = 'Continue'
                & $ctl -D $cluster status *> $null
                if ($LASTEXITCODE -eq 0) { & $ctl -D $cluster -m fast -w stop *> $null }
                & $ctl -D $cluster status *> $null
                $LASTEXITCODE -eq 3
            }
        }
        if ($dumpFolder) {
            $dump = Get-ChildItem -LiteralPath $dumpFolder -Filter '*.dmp' -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if ($dump) {
                $savedDump = Join-Path $root 'postgres-isolation-latest.dmp'
                try {
                    Copy-Item -LiteralPath $dump.FullName -Destination $savedDump -Force -ErrorAction Stop
                    Write-Host "Captured isolated PostgreSQL crash dump for local debugging at $savedDump."
                } catch {
                    $removeProbe = $false
                    Write-Warning "Could not copy the isolated PostgreSQL dump from $dumpFolder."
                }
            }
        }
        if ($removeProbe -and ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($probe)) -eq [IO.Path]::GetFullPath($root).TrimEnd('\','/'))) {
            Remove-Item -LiteralPath $probe -Recurse -Force
        } else { Write-Warning "Retained the isolated test directory at $probe." }
    }
}
function Write-PostgresCrashDiagnostic($bin, $root, [switch]$IsolationTest) {
    Write-Host "Game server running during diagnostic: $([bool](Get-Process -Name ArmaReforgerServer -ErrorAction SilentlyContinue))"
    Get-Content -LiteralPath (Join-Path $root 'postgres-recovery-error.log') -ErrorAction SilentlyContinue
    $logFile = Get-ManagedPostgresLog $root
    $lastCrash = Get-Content -LiteralPath $logFile -Tail 120 -ErrorAction SilentlyContinue |
        Select-String -Pattern 'process(?: \(PID \d+\))? was terminated by exception 0x[0-9A-Fa-f]+' | Select-Object -Last 1
    if ($lastCrash) {
        Write-Host "Latest PostgreSQL crash in the log: $($lastCrash.Line)"
        $exe = Join-Path $bin 'postgres.exe'
        $event = Get-WinEvent -FilterHashtable @{LogName='Application'; Id=1000; StartTime=(Get-Date).AddHours(-24)} -ErrorAction SilentlyContinue |
            Where-Object { $_.Message -and $_.Message.IndexOf($exe, [StringComparison]::OrdinalIgnoreCase) -ge 0 } |
            Select-Object -First 1
        if ($event) { Write-Host $event.Message }
    }
    if ($IsolationTest) {
        try { Test-PostgresRuntime $bin $root } catch { Write-Warning "PostgreSQL runtime check: $($_.Exception.Message)" }
        try { Test-IsolatedPostgres $bin $root } catch { Write-Warning "Isolation result: $($_.Exception.Message)" }
    }
}
# Retry only recovery/connection interruptions. Each caller supplies a replay-safe operation.
function Invoke-DatabaseSetupStep($step, [scriptblock]$operation, [switch]$PrivateOutput, [scriptblock]$Recover) {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $attempt = 0
    while ($true) {
        $result = & {
            $ErrorActionPreference = 'Continue'
            $output = @(. $operation 2>&1)
            [pscustomobject]@{ Code = $LASTEXITCODE; Text = ($output -join [Environment]::NewLine) }
        }
        if ($result.Code -eq 0) { return }
        $transient = $result.Text -match '(?i)57P0[123]|in recovery mode|starting up|shutting down|in read-only mode|read-only transaction|server closed the connection|connection refused|forcibly closed|exception while reading from stream|terminating connection due to'
        if (!$transient -or $elapsed.Elapsed.TotalSeconds -ge 8) {
            if (!$PrivateOutput) { Write-Host $result.Text }

            throw "$step failed. See $(Get-ManagedPostgresLog $root)."
        }
        if ($attempt -eq 0) {
            Write-Host "PostgreSQL connection interrupted during $step. Checking the managed cluster..."
            if ($Recover) { & $Recover }
        }
        $attempt++
        Start-Sleep -Seconds ([Math]::Min($attempt, 3))
    }
}
function Start-WebsiteDatabase($bin, $root, $port, $databaseTask) {
    if (!$databaseTask) {
        & (Join-Path $PSScriptRoot 'Recover-ManagedPostgres.ps1') -Bin $bin -DataRoot $root -Port $port | Out-Host
        return
    }
    # Interactive launches and unattended updates both request the enrolled task.
    # Only that task starts the postmaster in production after enrollment.
    $task = Get-ScheduledTask -TaskName $databaseTask -TaskPath '\' -ErrorAction Stop
    $before = ($task | Get-ScheduledTaskInfo).LastRunTime
    $running = $task.State -eq 'Running'
    if (!$running) {
        # Task Scheduler reports last-run time with second precision.
        if ($before -gt (Get-Date).AddSeconds(-1)) { Start-Sleep -Seconds 1 }
        $task | Start-ScheduledTask -ErrorAction Stop
    }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 300
        $task = Get-ScheduledTask -TaskName $databaseTask -TaskPath '\' -ErrorAction Stop
        $info = $task | Get-ScheduledTaskInfo
        if ($task.State -eq 'Running') { $running = $true }
        if ($task.State -eq 'Ready' -and ($running -or $info.LastRunTime -ne $before)) {
            if ($info.LastTaskResult -ne 0) {
                $detail = Get-Content -LiteralPath (Join-Path $root 'postgres-recovery-error.log') -Raw -ErrorAction SilentlyContinue
                throw "Website database task exited $($info.LastTaskResult). $detail"
            }
            return
        }
    } while ($timer.Elapsed.TotalMinutes -lt 9)
    throw "Timed out waiting for $databaseTask. See $root\postgres-recovery-error.log."
}
function Initialize-LocalDatabase($root, $dll, $settings, $databaseTask) {
    $data = Join-Path $root 'postgres-data'
    $state = Join-Path $root 'setup.xml'
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    $lock = [IO.File]::Open((Join-Path $root 'setup.lock'),'OpenOrCreate','Write','None')
    try {
        $bin = Find-PostgresBin
        if (!(Test-Path $state)) {
            if (Test-Path $data) { throw "Existing PostgreSQL folder without setup.xml at $root. Restore its setup information or choose a fresh GC_WEBSITE_DATA." }
            $settings = @{Port=55432}
            if ($env:GC_WEBSITE_PORT) { $settings.Port=[int]$env:GC_WEBSITE_PORT }
            else {
                $busy = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port
                while ($busy -contains $settings.Port) { $settings.Port++ }
            }
            foreach ($role in 'postgres','gc_web','gc_worker') {
                $settings[$role]=ConvertTo-SecureString ([guid]::NewGuid().ToString('N')+[guid]::NewGuid().ToString('N')) -AsPlainText -Force
            }
            $settings | Export-Clixml "$state.tmp"
            Move-Item -LiteralPath "$state.tmp" -Destination $state
        }
        if (!$settings) { $settings = Import-Clixml $state }
        if (!(Test-Path (Join-Path $data 'PG_VERSION'))) {
            $pwfile = Join-Path $root 'init-password.tmp'
            try {
                [IO.File]::WriteAllText($pwfile,(Read-LocalSecret $settings.postgres))
                Invoke-PgTool initdb @('-D',$data,'-U','postgres','-A','scram-sha-256','-E','UTF8','--locale=C',"--pwfile=$pwfile")
            } finally { if(Test-Path $pwfile){Remove-Item -LiteralPath $pwfile} }
        }
        Start-WebsiteDatabase $bin $root $settings.Port $databaseTask
        $base="Host=127.0.0.1;Port=$($settings.Port);Database=gc_website2"
        $pgArgs=@('-X','-w','-h','127.0.0.1','-p',"$($settings.Port)",'-U','postgres','-v','ON_ERROR_STOP=1')
        $oldPg=$env:PGPASSWORD
        $oldTimeout=$env:PGCONNECT_TIMEOUT
        $oldConnection=$env:ConnectionStrings__Gc
        try {
            $env:PGCONNECT_TIMEOUT='2'
            $recovery = @{Attempted=$false}
            $recoverOnce = {
                if (!$recovery.Attempted) {
                    $recovery.Attempted=$true
                    Start-WebsiteDatabase $bin $root $settings.Port $databaseTask
                }
            }
            $env:PGPASSWORD=Read-LocalSecret $settings.postgres
            Write-Host 'Checking writable PostgreSQL readiness...'
            Invoke-DatabaseSetupStep 'database readiness' -Recover $recoverOnce -operation {
                & (Join-Path $bin 'psql.exe') @pgArgs -d postgres -qAt -c 'BEGIN READ WRITE; SELECT 1; ROLLBACK'
            }
            foreach ($role in 'gc_web','gc_worker') {
                $secret=Read-LocalSecret $settings[$role]
                $sql="SELECT 'CREATE ROLE $role LOGIN PASSWORD ''$secret''' WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname='$role')"
                Invoke-DatabaseSetupStep "initializing $role" -Recover $recoverOnce -operation {
                    ($sql + [Environment]::NewLine + '\gexec') | & (Join-Path $bin 'psql.exe') @pgArgs -d postgres
                } -PrivateOutput
            }
            $env:ConnectionStrings__Gc="$base;Username=postgres;Password=$env:PGPASSWORD"
            Invoke-DatabaseSetupStep 'database migrations' -Recover $recoverOnce -operation { & dotnet $dll --setup-database }
            Write-Host 'Database migrations applied.'
            Invoke-DatabaseSetupStep 'runtime grants' -Recover $recoverOnce -operation {
                & (Join-Path $bin 'psql.exe') @pgArgs -d gc_website2 -1 -q -f (Join-Path $PSScriptRoot 'Grant-Runtime-Access.sql')
            }
        } finally { $env:PGPASSWORD=$oldPg; $env:PGCONNECT_TIMEOUT=$oldTimeout; $env:ConnectionStrings__Gc=$oldConnection }
        return @{Web="$base;Username=gc_web;Password=$(Read-LocalSecret $settings.gc_web)";Worker="$base;Username=gc_worker;Password=$(Read-LocalSecret $settings.gc_worker)"}
    } catch {
        if ($bin -and (Test-Path -LiteralPath (Get-ManagedPostgresLog $root))) {
            $diagnostic = Join-Path $PSScriptRoot 'Test-ManagedPostgres.ps1'
            try {
                Start-Process powershell.exe -WindowStyle Hidden -ArgumentList ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -Bin "{1}" -DataRoot "{2}"' -f $diagnostic,$bin,$root)
                Write-Host "Database diagnostic output: $(Join-Path $root 'postgres-diagnostic.log')"
            } catch { Write-Warning 'Could not start the separate database diagnostic.' }
        }
        throw
    } finally { $lock.Dispose() }
}
