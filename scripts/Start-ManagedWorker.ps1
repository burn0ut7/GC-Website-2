# The task runs independently of the release task so the worker survives deployment completion.
param([Parameter(Mandatory)][string]$StatePath)
$ErrorActionPreference = 'Stop'
$site = Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
Set-Location -LiteralPath $site.Checkout
$state = Import-Clixml (Join-Path $site.Storage 'setup.xml')
$secret = [Net.NetworkCredential]::new('', $state.gc_worker).Password
$env:ConnectionStrings__Gc = "Host=127.0.0.1;Port=$($state.Port);Database=gc_website2;Username=gc_worker;Password=$secret"
$env:Ingest__ArchivePath = $site.Archive
& "$env:ProgramFiles\dotnet\dotnet.exe" (Join-Path $site.Checkout 'src\GC.Worker\bin\Release\net10.0\GC.Worker.dll') *> (Join-Path $site.Checkout '.local\worker-task.log')
exit $LASTEXITCODE
