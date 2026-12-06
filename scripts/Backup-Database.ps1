param([string]$Destination, [switch]$External, [string]$ArchivePath)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Local-Database.ps1')
$root=Get-WebsiteDataRoot
$configFile=Join-Path (Split-Path $PSScriptRoot -Parent) 'appsettings.json'
if (Test-Path $configFile) { $config=Get-Content -Raw $configFile | ConvertFrom-Json }
$legacy= !$External -and !$env:ConnectionStrings__Gc -and $config.LocalPostgresRoot -and $config.ConnectionStrings.Gc
if ($legacy) { $bin=Join-Path $config.LocalPostgresRoot 'postgres/bin' } else { $bin=Find-PostgresBin }
$oldPassword=$env:PGPASSWORD
$temp=$null
try {
    if ($External) {
        if (!$env:PGHOST -or !$env:PGDATABASE -or !$env:PGUSER -or !$Destination) {
            throw 'Set PGHOST, PGDATABASE, PGUSER and pass -Destination. Use PGPASSFILE or enter the backup role password when prompted.'
        }
        $arguments=@('-h',$env:PGHOST,'-U',$env:PGUSER,'-d',$env:PGDATABASE)
    } elseif ($legacy) {
        $connection=[System.Data.Common.DbConnectionStringBuilder]::new()
        $connection.set_ConnectionString($config.ConnectionStrings.Gc)
        if (!$connection['host'] -or !$connection['database']) {throw 'Set PGHOST, PGDATABASE and PGUSER and run with -External -Destination for this database.'}
        $port=if($connection.ContainsKey('port')){$connection['port']}else{5432}
        $user=if($env:PGUSER){$env:PGUSER}else{'postgres'}
        Write-Host "Backing up $($connection['database']) at $($connection['host']):$port as $user."
        $arguments=@('-h',$connection['host'],'-p',"$port",'-U',$user,'-d',$connection['database'])
        if(!$Destination){$Destination=Join-Path $config.LocalPostgresRoot 'backups'}
    } else {
        if ($env:ConnectionStrings__Gc -or ($config.ConnectionStrings.Gc -and !$config.Storage.Managed) -or $config.LocalPostgresRoot) {
            throw 'This site uses a configured database. Follow docs/database.md under Configured database backup to select its host and backup account.'
        }
        if (!(Test-Path (Join-Path $root 'setup.xml'))) { throw "No managed installation at $root. Run Launch.cmd first or use -External." }
        $settings=Import-Clixml (Join-Path $root 'setup.xml')
        $env:PGPASSWORD=Read-LocalSecret $settings.postgres
        $arguments=@('-w','-h','127.0.0.1','-p',"$($settings.Port)",'-U','postgres','-d','gc_website2')
        if (!$Destination) { $Destination=Join-Path $root 'backups' }
    }
    $Destination=[IO.Path]::GetFullPath($Destination)
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $file=Join-Path $Destination ('website-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmssfff')+'Z.dump')
    $temp="$file.$([guid]::NewGuid()).partial"
    Invoke-PgTool pg_dump ($arguments+@('-Fc','-f',$temp))
    & (Join-Path $bin 'pg_restore.exe') --list $temp | Out-Null
    if($LASTEXITCODE -ne 0){throw 'Backup archive could not be read.'}
    [IO.File]::Move($temp,$file)
    if (!$ArchivePath) { $ArchivePath = $env:Ingest__ArchivePath }
    if (!$ArchivePath -and $config.Ingest.ArchivePath) { $ArchivePath = $config.Ingest.ArchivePath }
    if (!$ArchivePath -and !$External -and !$legacy) { $ArchivePath = Join-Path $root 'archive' }
    if ($ArchivePath) {
        & (Join-Path $PSScriptRoot 'Backup-CaptureArchive.ps1') -Dump $file -ArchivePath $ArchivePath -BackupRoot $Destination -Bin $bin
    }
    Write-Host "Database backup: $file"
    Write-Host 'Copy this file off-host with the archive, maps, key ring and private configuration listed in Administration > Storage and backups.'
} finally {
    $env:PGPASSWORD=$oldPassword
    if($temp -and (Test-Path -LiteralPath $temp)){Remove-Item -LiteralPath $temp}
}
