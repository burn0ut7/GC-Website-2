[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Backup,
    [Parameter(Mandatory)][ValidatePattern('^[a-z][a-z0-9_]{0,62}$')][string]$TargetDatabase,
    [string]$CaptureDestination
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Local-Database.ps1')

if (!$env:PGHOST -or !$env:PGUSER) { throw 'Set PGHOST and PGUSER for the destination. Use PGPASSFILE or the PostgreSQL password prompt.' }
if ($TargetDatabase -in 'postgres','template0','template1') { throw 'Choose a new website database name.' }
$archive = Get-Item -LiteralPath $Backup
if ($archive.PSIsContainer) { throw 'Choose a PostgreSQL custom-format backup file.' }
$bin = Find-PostgresBin
$endpoint = @('-h',$env:PGHOST,'-U',$env:PGUSER)
$restore = Join-Path $bin 'pg_restore.exe'
& $restore --format=custom --list $archive.FullName | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'The PostgreSQL custom-format backup could not be read.' }

if ($CaptureDestination) {
    if (Test-Path -LiteralPath $CaptureDestination) {throw 'Choose a new private capture archive directory.'}
    $manifest = "$($archive.FullName).manifest"
    $snapshotArchive = Join-Path $archive.DirectoryName 'archive'
    $target = [IO.Path]::GetFullPath($CaptureDestination)
    $staged = "$target.$([guid]::NewGuid()).partial"
    $rebuilt = Join-Path $staged 'snapshot.manifest'
    & (Join-Path $PSScriptRoot 'Backup-CaptureArchive.ps1') -Dump $archive.FullName -ArchivePath $snapshotArchive -BackupRoot $staged -Bin $bin -ManifestPath $rebuilt | Out-Null
    if ((Get-FileHash -LiteralPath $rebuilt).Hash -ne (Get-FileHash -LiteralPath $manifest).Hash) {
        throw 'Restored receipts and archive differ from the saved manifest.'
    }
}

& (Join-Path $bin 'createdb.exe') @endpoint --maintenance-db=postgres --template=template0 $TargetDatabase
if ($LASTEXITCODE -ne 0) { throw 'Could not create the destination database. Existing databases are never restored over.' }

& $restore @endpoint --format=custom --single-transaction --no-owner --no-acl --dbname $TargetDatabase $archive.FullName
if ($LASTEXITCODE -ne 0) { throw 'Restore failed. The new destination database was retained for diagnosis. Retry with a new database name.' }
if ($CaptureDestination) {
    [IO.Directory]::Move((Join-Path $staged 'archive'),$target)
    [IO.File]::Delete($rebuilt)
    [IO.Directory]::Delete($staged)
}
Write-Host "Restored $TargetDatabase. Apply the release migrations and runtime grants before connecting the website and worker."
