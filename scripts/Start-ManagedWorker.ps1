$ErrorActionPreference = 'Stop'
$site = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'site.json') -Raw | ConvertFrom-Json
Set-Location -LiteralPath $site.Checkout
. (Join-Path $PSScriptRoot 'DatabaseTaskState.ps1')
$state = Read-DatabaseTaskState (Join-Path $PSScriptRoot 'worker-state')
$secret = [Net.NetworkCredential]::new('', $state.gc_worker).Password
$env:ConnectionStrings__Gc = "Host=127.0.0.1;Port=$($state.Port);Database=gc_website2;Username=gc_worker;Password=$secret"
$configPath = Join-Path $site.Checkout 'appsettings.json'
if (Test-Path -LiteralPath $configPath) { $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json }
if ($site.Archive) { $env:Ingest__ArchivePath = $site.Archive }
elseif ($config.Ingest.ArchivePath) { $env:Ingest__ArchivePath = [IO.Path]::GetFullPath($config.Ingest.ArchivePath) }
else { $env:Ingest__ArchivePath = Join-Path $site.Storage 'archive' }
$dotnet = Join-Path $site.Checkout 'data\tools\dotnet\dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet.exe).Source }
& $dotnet (Join-Path $site.Checkout 'src\GC.Worker\bin\Release\net10.0\GC.Worker.dll') > (Join-Path $site.Checkout '.local\worker.log') 2> (Join-Path $site.Checkout '.local\worker-error.log')
exit $LASTEXITCODE
