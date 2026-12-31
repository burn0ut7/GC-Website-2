param([ValidatePattern('^[0-9a-f]{32}$')][string]$WebsiteSession)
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
$steamRoot = if ($env:GC_STEAMCMD_ROOT) { $env:GC_STEAMCMD_ROOT } else { 'C:\steamCMD' }
$commandMode = Test-Path -LiteralPath (Join-Path $steamRoot 'steamcmd.exe') -PathType Leaf
if ($commandMode -or $WebsiteSession) {
    if ($commandMode) { $steamRoot = (Resolve-Path -LiteralPath $steamRoot).Path }
    $tools = @("$steamRoot\steamapps\common\Arma Reforger Tools\Workbench\ArmaReforgerWorkbenchSteamDiag.exe")
    $game = @("$steamRoot\steamapps\common\Arma Reforger\addons")
    $local = Join-Path $env:LOCALAPPDATA 'GC Workshop'
    $null = New-Item -ItemType Directory -Path $local -Force
    $loginFile = Join-Path $local 'steam-user.txt'
    $login = $env:GC_STEAM_USER
    if (!$login -and (Test-Path -LiteralPath $loginFile)) { $login = (Get-Content -LiteralPath $loginFile -Raw).Trim() }
    if (!$login -and !$WebsiteSession) { $login = Read-Host 'Steam account name only (SteamCMD will handle sign-in)' }
    if (!$WebsiteSession) {
        if ($login -notmatch '^[a-zA-Z0-9_]{2,64}$' -or $login -eq 'anonymous') { throw 'Enter the registered Steam account name.' }
        Set-Content -LiteralPath $loginFile -Value $login -Encoding ASCII
    }
    $env:GC_PUBLISHER_STEAM_USER = $login
    $env:GC_PUBLISHER_STEAM_ROOT = $steamRoot
    Write-Host "SteamCMD: $steamRoot. Base game and Tools will be checked before each run."
    Write-Host 'Use the same Windows user and SteamCMD folder. Respond to any Steam Guard prompt here.'
} else {
if ($env:GC_STEAMCMD_ROOT) { throw 'GC_STEAMCMD_ROOT does not contain steamcmd.exe.' }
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
Write-Host 'Steam desktop mode: single-mod releases only. Set GC_STEAMCMD_ROOT to enable automatic updates.'
}
$addons = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'My Games\ArmaReforger\addons'
if ($env:GC_WORKSHOP_ADDONS) { $addons = (Resolve-Path -LiteralPath $env:GC_WORKSHOP_ADDONS).Path }
$command = '--workshop'
if ($WebsiteSession) {
    $command = '--workshop-once'
    $mode = $WebsiteSession
    if (!(Test-Path -LiteralPath $addons)) {
        $cache = Join-Path $env:LOCALAPPDATA 'GlobalConflicts\ModUpdater\addons.txt'
        if (Test-Path -LiteralPath $cache) {
            $candidate = (Get-Content -LiteralPath $cache -Raw).Trim()
            if (Test-Path -LiteralPath $candidate -PathType Container) { $addons = $candidate }
        }
    }
} else {
if (!(Test-Path -LiteralPath $addons)) { throw 'Download the GC collection or set GC_WORKSHOP_ADDONS to the Workshop cache.' }
Write-Host 'Sign in to Steam, link Bohemia and accept contributor invitations in Workbench. Close Workbench before continuing.'
Write-Host 'TEST validates and packs only. PUBLISH accepts new live release approvals from the administration page.'
$mode = Read-Host 'Enter TEST or PUBLISH (default TEST)'
if (!$mode) { $mode = 'test' }
if ($mode -notin 'test','publish') { throw 'Choose TEST or PUBLISH.' }
}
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
    & $dotnet "$bin\GC.Worker.dll" $command $mode.ToLowerInvariant() $tools[0] ($game[0] + ',' + $addons)
    if ($LASTEXITCODE) { throw 'Publisher stopped. Check the message above.' }
} finally {
    Remove-Item Env:ConnectionStrings__Gc -ErrorAction SilentlyContinue
}
