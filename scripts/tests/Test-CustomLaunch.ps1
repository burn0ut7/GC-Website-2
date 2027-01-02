param([string]$WorkerDirectory)
$ErrorActionPreference = 'Stop'
$Local = $false
$omitted = @()
$assignment = Get-Content -LiteralPath (Join-Path $WorkerDirectory 'assignment.json') -Raw | ConvertFrom-Json
$cached = @{}
foreach ($dir in Get-ChildItem -LiteralPath (Join-Path $WorkerDirectory 'addons') -Directory) {
    $id = ($dir.Name -split '_')[-1]
    $cached[$id] = [pscustomobject]@{directory=$dir.FullName; name=$dir.Name; dependencies=@()}
}
$missions = '62D55563549DA97C'
$core = '623555110E2B2CA1'
$lobby = '6A115D5DFF7ED870'
$other = '665D1AA55B5D8076'
$cached[$missions].dependencies = @($core,$lobby)
$cached[$lobby].dependencies = @($core)
function Set-Field($object,$name,$value) { $object | Add-Member -MemberType NoteProperty -Name $name -Value $value -Force }
function Get-TestPlan {
    $entries = [ordered]@{}
    foreach ($id in $missions,$other) { $entries[$id] = [pscustomobject]@{modId=$id} }
    . (Join-Path $WorkerDirectory 'plan.ps1')
    return $entries
}
$result = Get-TestPlan
foreach ($key in $missions,$core,$lobby) {
    if ($result[$key].version -ne $assignment.serverBuild.$key) { throw "Missing pin $key" }
}
if ($result.Count -ne 4 -or $result[$other].version) { throw 'Unexpected change to third-party or unrelated addons' }
$assignment.serverBuild.$missions = '0.0.999'
try { $null = Get-TestPlan; throw 'Accepted stale Missions' }
catch { if ($_.Exception.Message -notlike 'GC server build *is missing or changed*') { throw } }
$assignment.serverBuild = [pscustomobject]@{}
$normal = Get-TestPlan
if ($normal.Count -ne 2 -or $normal[$missions].version) { throw 'Workshop mode changed' }
Write-Host 'Verified custom Missions and dependencies, unrelated Workshop mods, stale rejection and normal launches.'
