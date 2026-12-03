[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Backup,
    [Parameter(Mandatory)][ValidatePattern('^[a-z][a-z0-9_]{0,62}$')][string]$TargetDatabase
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

& (Join-Path $bin 'createdb.exe') @endpoint --maintenance-db=postgres --template=template0 $TargetDatabase
if ($LASTEXITCODE -ne 0) { throw 'Could not create the destination database. Existing databases are never restored over.' }

& $restore @endpoint --format=custom --single-transaction --no-owner --no-acl --dbname $TargetDatabase $archive.FullName
if ($LASTEXITCODE -ne 0) { throw 'Restore failed. The new destination database was retained for diagnosis. Retry with a new database name.' }
Write-Host "Restored $TargetDatabase. Apply the release migrations and runtime grants before connecting the website and worker."
