# PowerShell 7, with a built worker and its pinned Start-GCMission.bat.
# Only the generated plan runs. No server, SteamCMD, or host config is used.
param([Parameter(Mandatory)][string]$WorkerDll, [Parameter(Mandatory)][string]$Batch)
$ErrorActionPreference='Stop'
$dir = [IO.Directory]::CreateDirectory((Join-Path $env:TEMP ("mission-plans-" + [guid]::NewGuid()))).FullName
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path $WorkerDll).Path)
$method = $asm.GetType('GC.Worker.LobbyLauncherInstall').GetMethod('PrepareConsoleBatch',[Reflection.BindingFlags]'Static,NonPublic')
foreach ($native in @($false, $true)) {
    $null = $method.Invoke($null,@((Resolve-Path $Batch).Path,$dir,[Threading.CancellationToken]::None,$native)).GetAwaiter().GetResult()
    $script = Get-Content "$dir/mission.bat" -Raw
    if ([regex]::Matches($script, '-maxFPS').Count -ne 1 -or !$script.Contains("'-maxFPS','120'")) {
        throw "Expected a single 120 FPS server cap (native=$native)"
    }
}
$script.Substring($script.IndexOf('#requires -Version 5.1')) | Set-Content "$dir/plan.ps1" -Encoding utf8BOM
'{"game":{"mods":[{"modId":"62D55563549DA97C"}]}}' | Set-Content "$dir/config.json"
foreach ($job in @(
    @{scenario='{EF7893ED38F56317}Missions/TheLocalPub/GCTC_ProvingGrounds.conf';world='{EFFF7BC9EEE34B5D}worlds/TheLocalPub/GCTCProvingGrounds/GCTCProvingGrounds.ent';requiredAddonIds=@('6579047172DCEBB4','623555110E2B2CA0','6156F2F771D5D73D')},
    @{scenario='{1234567890ABCDEF}Missions/Prop Hunt.conf';requiredAddonIds=@('1234567890ABCDEF')},
    @{scenario='{1234567890ABCDEF}Missions/Vanilla.conf';requiredAddonIds=@()}
)) {
    $job | ConvertTo-Json | Set-Content "$dir/assignment.json"
    $plan = & "$dir/plan.ps1" -Mission $job.scenario -WorkerDirectory $dir -Config "$dir/config.json" -ProfileDirectory $dir -PlanOnly
    if ($plan.scenario -ne $job.scenario -or $plan.world -ne $job.world -or ($plan.mods.modId -join ',') -ne ($job.requiredAddonIds -join ',')) {
        throw "Unexpected launch plan for $($job.scenario)"
    }
}
