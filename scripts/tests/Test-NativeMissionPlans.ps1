# PowerShell 7, with a built worker and its pinned Start-GCMission.bat.
# Only planning and offline receipt checks run. No server, SteamCMD, or host config is used.
param([Parameter(Mandatory)][string]$WorkerDll, [Parameter(Mandatory)][string]$Batch)
$ErrorActionPreference='Stop'
$dir = [IO.Directory]::CreateDirectory((Join-Path $env:TEMP ("mission-plans-" + [guid]::NewGuid()))).FullName
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path $WorkerDll).Path)
$method = $asm.GetType('GC.Worker.LobbyLauncherInstall').GetMethod('PrepareConsoleBatch',[Reflection.BindingFlags]'Static,NonPublic')
$excluded = 'cccccccccccccccc'
# Offline Workshop metadata for the pinned launcher's dependency walk.
function Invoke-WebRequest($Uri, [switch]$UseBasicParsing, $TimeoutSec) {
    $id = [regex]::Match($Uri, '/workshop/([0-9A-F]{16})').Groups[1].Value
    if (!$id) { throw "Unexpected request $Uri" }
    $deps = @()
    if ($id -eq '68C322898FDCBBEA') { $deps += @{asset=@{id='6730D59067916E3D';name='Zagoria 89 BMP2'}} }
    $asset = @{id=$id;name=$id;currentVersionNumber='1.0.0';dependencies=$deps
        versions=@(@{version='1.0.0';published=$true;dependenciesCount=$deps.Count})}
    $body = @{props=@{pageProps=@{asset=$asset}}} | ConvertTo-Json -Depth 9 -Compress
    [pscustomobject]@{Content='<script id="__NEXT_DATA__">'+$body+'</script>'}
}
'{"game":{"mods":[{"modId":"62D55563549DA97C","version":"1.0.20"},{"modId":"CCCCCCCCCCCCCCCC"},{"modId":"69d0c0e789ff456c"}]}}' | Set-Content "$dir/config.json"
foreach ($native in @($false, $true)) {
    $null = $method.Invoke($null,@((Resolve-Path $Batch).Path,$dir,[Threading.CancellationToken]::None,$native)).GetAwaiter().GetResult()
    $script = Get-Content "$dir/mission.bat" -Raw
    if ([regex]::Matches($script, '-maxFPS').Count -ne 1 -or !$script.Contains("'-maxFPS','120'")) {
        throw "Expected a single 120 FPS server cap (native=$native)"
    }
    if ([regex]::Matches($script, '(?i)-logStats').Count -ne 1 -or
        $script -notmatch '(?m)^\s*\$arguments = @\(.*''-logStats'',''5000''[,)]') {
        throw "Expected exactly one five-second server performance log interval (native=$native)"
    }
    $script.Substring($script.IndexOf('#requires -Version 5.1')) | Set-Content "$dir/plan.ps1" -Encoding utf8BOM
    if (!$native) {
        # Portable metadata exercises the GC merge without a remote Workshop review.
        @{
            format='gc-mission-launch-v1'; coverage='reviewed mission runtime requirements'
            scenario='{1234567890ABCDEF}Missions/Test.conf'; world='{1234567890ABCDEF}Worlds/Test.ent'
            ownerId='623555110E2B2CA0'; githubOwner='623555110E2B2CA0'
            requiredAddonIds=@($excluded,'6579047172DCEBB4'); requiredAddonVersions=@("$excluded=1.0.5")
        } | ConvertTo-Json | Set-Content "$dir/header.json"
        @{scenario='{1234567890ABCDEF}Missions/Test.conf';modSelection=@{standard=$true;exclude=@($excluded);include=@();optional=@();versions=@{'62D55563549DA97C'='1.0.19'}}} | ConvertTo-Json -Depth 5 | Set-Content "$dir/assignment.json"
        $plan = & {
            . "$dir/plan.ps1" -Mission "$dir/header.json" -WorkerDirectory $dir -Config "$dir/config.json" -ProfileDirectory $dir -PlanOnly
            $actual = @($metadata.ownerId,'62D55563549DA97C','6579047172DCEBB4')
            Confirm-InstalledMission $metadata $null $resource $actual
            foreach ($missing in @($metadata.ownerId,'6579047172DCEBB4')) {
                try {
                    Confirm-InstalledMission $metadata $null $resource @($actual -ne $missing)
                    throw "Accepted receipt missing $missing"
                } catch {
                    if ($_.Exception.Message -ne "Required Workshop addon $missing is missing from the server receipt.") { throw }
                }
            }
        }
        if (($plan.mods | Where-Object modId -eq '62D55563549DA97C').version -cne '1.0.19') { throw 'Website version did not override template' }
        if (($plan.baseline -join ',') -ne '62D55563549DA97C' -or ($plan.mods.modId -join ',') -ne '62D55563549DA97C,6579047172DCEBB4') {
            throw 'Unexpected GC baseline or required mods'
        }
        $header = Get-Content "$dir/header.json" -Raw | ConvertFrom-Json
        $header.requiredAddonIds += '6730D59067916E3D'
        $header | ConvertTo-Json | Set-Content "$dir/header.json"
        $plan = & "$dir/plan.ps1" -Mission "$dir/header.json" -WorkerDirectory $dir -Config "$dir/config.json" -ProfileDirectory $dir -PlanOnly
        $fix = @($plan.mods | Where-Object modId -eq '68C322898FDCBBEA')
        if ($fix.Count -ne 1 -or !$fix[0].required) { throw 'Missing required Zagoria BMP-2 fix' }
    }
}
foreach ($job in @(
    @{scenario='{EF7893ED38F56317}Missions/TheLocalPub/GCTC_ProvingGrounds.conf';world='{EFFF7BC9EEE34B5D}worlds/TheLocalPub/GCTCProvingGrounds/GCTCProvingGrounds.ent';requiredAddonIds=@('6579047172DCEBB4','623555110E2B2CA0','6156F2F771D5D73D')},
    @{scenario='{1234567890ABCDEF}Missions/Prop Hunt.conf';requiredAddonIds=@('1234567890ABCDEF')},
    @{scenario='{1234567890ABCDEF}Missions/Kit.conf';requiredAddonIds=@('692AB768AE4E8CEB')},
    @{scenario='{1234567890ABCDEF}Missions/Vanilla.conf';requiredAddonIds=@()}
)) {
    $assignment = $job.Clone()
    $assignment.modSelection=@{standard=$false;exclude=@($excluded);include=@();optional=@()}
    if ($job.requiredAddonIds.Count) { $assignment.requiredAddonIds += $excluded }
    $assignment | ConvertTo-Json | Set-Content "$dir/assignment.json"
    $plan = & "$dir/plan.ps1" -Mission $job.scenario -WorkerDirectory $dir -Config "$dir/config.json" -ProfileDirectory $dir -PlanOnly
    if ($plan.scenario -ne $job.scenario -or $plan.world -ne $job.world -or ($plan.mods.modId -join ',') -ne ($job.requiredAddonIds -join ',')) {
        throw "Unexpected launch plan for $($job.scenario)"
    }
}

$assignment.modSelection=@{standard=$true;exclude=@($excluded);include=@('BC87355FAD000001','66FD25011BDDFB61');optional=@('66FD25011BDDFB61')}
$assignment | ConvertTo-Json -Depth 5 | Set-Content "$dir/assignment.json"
$plan = & "$dir/plan.ps1" -Mission $job.scenario -WorkerDirectory $dir -Config "$dir/config.json" -ProfileDirectory $dir -PlanOnly
if (($plan.mods.modId -join ',') -ne '62D55563549DA97C,BC87355FAD000001,66FD25011BDDFB61' -or $plan.mods[2].required -ne $false) {
    throw 'Native mission could not combine standard, Prop Hunt and optional World War II mods'
}

$assignment.profile=@{playerLimit=36;disableThirdPerson=$true;incompatible=@()}
$assignment | ConvertTo-Json -Depth 5 | Set-Content "$dir/assignment.json"
& {
    . "$dir/plan.ps1" -Mission $job.scenario -WorkerDirectory $dir -Config "$dir/config.json" -ProfileDirectory $dir -PlanOnly
    if ($template.game.maxPlayers -ne 36 -or !$template.game.gameProperties.disableThirdPerson) {
        throw 'Game mode settings missing from temporary template'
    }
} | Out-Null
if ((Get-Content "$dir/config.json" -Raw | ConvertFrom-Json).game.maxPlayers) { throw 'Host config changed' }
$assignment.profile.incompatible=@('62D55563549DA97C')
$assignment | ConvertTo-Json -Depth 5 | Set-Content "$dir/assignment.json"
try {
    & "$dir/plan.ps1" -Mission $job.scenario -WorkerDirectory $dir -Config "$dir/config.json" -ProfileDirectory $dir -PlanOnly
    throw 'Accepted incompatible host baseline'
} catch {
    if ($_.Exception.Message -notlike '*Incompatible game mode addon*') { throw }
}
Write-Output 'Game mode overrides, baseline conflicts and host isolation passed.'
