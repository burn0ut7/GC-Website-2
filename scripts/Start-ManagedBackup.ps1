param([Parameter(Mandatory)][string]$SiteDirectory)
$ErrorActionPreference = 'Stop'
$site = Get-Content -LiteralPath (Join-Path $SiteDirectory 'site.json') -Raw | ConvertFrom-Json
Set-Location -LiteralPath $site.Checkout
$eventSource = "GC Website Update - $($site.Site)"
try {
    . (Join-Path $SiteDirectory 'DatabaseTaskState.ps1')
    $state = Read-DatabaseTaskState (Join-Path $SiteDirectory 'update-state')
    $env:GC_WEBSITE_DATA = $site.Storage
    $env:GC_POSTGRES_BIN = $site.PostgresBin
    $env:PGHOST = '127.0.0.1'
    $env:PGDATABASE = 'gc_website2'
    $env:PGPORT = "$($state.Port)"
    $env:PGUSER = 'postgres'
    $env:PGPASSWORD = [Net.NetworkCredential]::new('', $state.postgres).Password
    $configPath = Join-Path $site.Checkout 'appsettings.json'
    if (Test-Path -LiteralPath $configPath) { $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json }
    $archive = if ($site.Archive) {$site.Archive} elseif ($config.Ingest.ArchivePath) {$config.Ingest.ArchivePath} else {Join-Path $site.Storage 'archive'}
    $env:Ingest__ArchivePath = [IO.Path]::GetFullPath($archive)
    $destination = Join-Path $site.Storage 'backups'
    $manifest = & (Join-Path $PSScriptRoot 'Backup-Database.ps1') -External -Destination $destination -ArchivePath $env:Ingest__ArchivePath
    $env:PGPASSWORD = $null
    $password = [Net.NetworkCredential]::new('', $state.gc_worker).Password
    $env:ConnectionStrings__Gc = "Host=127.0.0.1;Port=$($state.Port);Database=gc_website2;Username=gc_worker;Password=$password"
    $dotnet = Join-Path $site.Checkout 'data\tools\dotnet\dotnet.exe'
    if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet.exe).Source }
    $result = & $dotnet (Join-Path $site.Checkout 'src\GC.Worker\bin\Release\net10.0\GC.Worker.dll') --reconcile-backup $manifest
    if ($LASTEXITCODE) {throw 'Profile reconciliation failed.'}
    Write-EventLog -LogName Application -Source $eventSource -EventId 113 -EntryType Information -Message "Capture snapshot verified. $result"
} catch {
    Write-EventLog -LogName Application -Source $eventSource -EventId 114 -EntryType Error -Message $_.Exception.Message
    throw
}
