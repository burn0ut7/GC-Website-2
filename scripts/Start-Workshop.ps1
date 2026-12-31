$ErrorActionPreference = 'Stop'
$checkout = Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $checkout
if (![Environment]::UserInteractive -or ![Diagnostics.Process]::GetCurrentProcess().SessionId) { throw 'Run from the website operator desktop.' }
$sites = @(Get-ChildItem -LiteralPath "$env:ProgramFiles\GC Website Updates" -Directory | Where-Object {
    $config = Join-Path $_.FullName 'site.json'
    (Test-Path -LiteralPath $config) -and (Get-Content -LiteralPath $config -Raw | ConvertFrom-Json).Checkout -eq $checkout
})
if ($sites.Count -ne 1) { throw 'Run in the enrolled website checkout as its Windows operator.' }
$dotnet = Join-Path $checkout 'data\tools\dotnet\dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet.exe).Source }
$worker = Join-Path $checkout 'src\GC.Worker\bin\Release\net10.0'
if (!(Test-Path -LiteralPath "$worker\GC.Worker.dll")) { throw 'Website worker build is missing.' }
$steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
if (!$steam) { throw 'Sign into Steam on this Windows account first.' }
$libraries = @($steam)
Get-Content -LiteralPath "$steam\steamapps\libraryfolders.vdf" | ForEach-Object {
    if ($_ -match '"path"\s+"([^"]+)"') { $libraries += $Matches[1].Replace('\\','\') }
}
$tools = @($libraries | ForEach-Object { Join-Path $_ 'steamapps\common\Arma Reforger Tools\Workbench\ArmaReforgerWorkbenchSteamDiag.exe' } | Where-Object {Test-Path -LiteralPath $_})
if (!$tools) { throw 'Install stable Arma Reforger Tools in Steam, then use Workbench > Link.' }
$game = @($libraries | ForEach-Object { Join-Path $_ 'steamapps\common\Arma Reforger\addons' } | Where-Object {Test-Path -LiteralPath "$_\data\ArmaReforger.gproj"})
if (!$game) { throw 'Install stable Arma Reforger in Steam. Workbench needs its base game data.' }
$addons = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'My Games\ArmaReforger\addons'
if ($env:GC_WORKSHOP_ADDONS) { $addons = (Resolve-Path -LiteralPath $env:GC_WORKSHOP_ADDONS).Path }
if (!(Test-Path -LiteralPath $addons)) { throw 'Download the GC collection or set GC_WORKSHOP_ADDONS to the Workshop cache.' }
Write-Host 'Sign in to Steam, link Bohemia and accept contributor invitations in Workbench. Close Workbench before continuing.'
Write-Host 'TEST validates and packs only. PUBLISH accepts new live release approvals from the administration page.'
$mode = Read-Host 'Enter TEST or PUBLISH (default TEST)'
if (!$mode) { $mode = 'test' }
if ($mode -notin 'test','publish') { throw 'Choose TEST or PUBLISH.' }
# Run a private snapshot so website deployments cannot replace DLLs mid-upload.
$bin = Join-Path $env:LOCALAPPDATA "GC Workshop\bin\$([guid]::NewGuid())"
$null = New-Item -ItemType Directory -Path $bin -Force
Copy-Item -Path "$worker\*.dll","$worker\GC.Worker.*.json" -Destination $bin
if (Test-Path "$worker\runtimes") { Copy-Item -LiteralPath "$worker\runtimes" -Destination $bin -Recurse }
. (Join-Path $PSScriptRoot 'DatabaseTaskState.ps1')
$state = Read-DatabaseTaskState (Join-Path $sites[0].FullName 'worker-state')
$secret = [Net.NetworkCredential]::new('', $state.gc_worker).Password
try {
    $env:ConnectionStrings__Gc = "Host=127.0.0.1;Port=$($state.Port);Database=gc_website2;Username=gc_worker;Password=$secret"
    & $dotnet "$bin\GC.Worker.dll" --workshop $mode.ToLowerInvariant() $tools[0] ($game[0] + ',' + $addons)
    if ($LASTEXITCODE) { throw 'Publisher stopped. Check the message above.' }
} finally {
    Remove-Item Env:ConnectionStrings__Gc -ErrorAction SilentlyContinue
}
