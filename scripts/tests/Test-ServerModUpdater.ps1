# Run in Windows PowerShell 5.1 and PowerShell 7 against a local website with a populated mod catalog.
param([uri]$Origin = 'http://127.0.0.1:5000', [switch]$StatusOnly)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$testOrigin = $Origin
. (Join-Path $PSScriptRoot '..\GC-Mod-Updater.ps1')

foreach ($case in @(
    @(1GB, 0, 'Estimating time left...'),
    @(0, 0, 'Finishing installation'),
    @(1, 1MB, '1s left'),
    @(119, 2, '1m 0s left'),
    @(65MB, 1MB, '1m 5s left'),
    @(10GB, 2MB, '1h 25m left'),
    @(90GB, 1MB, '25h 36m left')
)) {
    $eta = Format-GCDownloadEta $case[0] $case[1]
    if ($eta -ne $case[2]) { throw "Expected $($case[2]), got $eta." }
}

function Test-ModReportLink {
    $ids = 'aBCDEF1234567890','0000000000000001','9999999999999999','FC5301BB118822AA','0000123456789ABC'
    $versions = '1.0.21','4.5.6','11.2','2.3.4','02.0.0'
    $states = 'current','missing','update','repair','conflict'
    $rows = for ($i = 0; $i -lt $ids.Count; $i++) {
        [pscustomobject]@{
            Mod = @{ id = $ids[$i]; version = $versions[$i] }
            Status = $states[$i]; Folder = 'C:\private\addons'; Version = '90.91.92'
        }
    }
    # Fixed example also catches sorting, ID case changes and accidental local version use.
    $link = Get-GCModReportLink -Plan $rows
    if ($link -cne 'https://new.globalconflicts.net/server-mods#mods=054afd0f0900d04b.cmurx') { throw 'Incorrect mod report URL.' }
    $rows[0].Folder = 'D:\another folder'
    $rows[0].Version = '3.3.3'
    if ((Get-GCModReportLink -Plan $rows) -cne $link) { throw 'The URL depends on private local information.' }
}

function Test-GCReleaseStatus {
    $lines = [Collections.Generic.List[string]]::new()
    function Write-Host($Message,$ForegroundColor) { $lines.Add($Message) }
    $rows = @('623555110E2B2CA1','6A115D5DFF7ED870','6156F2F771D5D73E','62D55563549DA97C','6B8E05204D634FA9') |
        ForEach-Object { [pscustomobject]@{ Mod=@{ id=$_; version='1.0.14'; serverBuild=$false }; Status='current'; Version='1.0.14' } }
    Show-GCReleaseStatus $rows $rows
    if (@($lines -match 'Workshop +Up to date').Count -ne 5 -or !($lines -match 'No custom build is live')) { throw 'Missing GC status' }
    $lines.Clear()
    try {
        Show-GCReleaseStatus @($rows[0]) @($rows[0])
        throw 'Incomplete catalog accepted'
    } catch {
        if ($_.Exception.Message -notlike 'Server catalog incomplete*Lobby, Units, Missions, Workshop*') { throw }
    }
    if ($lines -match 'No custom build is live') { throw 'Incorrect source status' }
    $lines.Clear()
    $rows[1].Mod.serverBuild=$true
    $rows[1].Mod.version='0.0.1'
    $rows[1].Status='update'
    Show-GCReleaseStatus $rows $rows
    if (!($lines -match 'Lobby +1.0.14 +0.0.1 +Custom +Update') -or ($lines -match 'No custom build is live')) { throw 'Wrong GC build source' }
}

if ($StatusOnly) { Test-GCReleaseStatus; return }

function Test-ModUpdatePrompt {
    $answers = [Collections.Generic.Queue[string]]::new()
    $reports = [Collections.Generic.List[string]]::new()
    function Read-Host($Prompt) { return $answers.Dequeue() }
    function Start-Process($FilePath) { $reports.Add($FilePath) }
    function Get-GCModReportLink($Plan) { return 'report' }
    foreach ($case in @(
        @($true, $true, ''),
        @($true, $true, 'Y'),
        @($true, $false, 'n'),
        @($true, $false, 'unknown'),
        @($true, $true, 'M', ''),
        @($true, $false, 'm', 'N'),
        @($false, $false, ''),
        @($false, $false, 'M')
    )) {
        $reports.Clear()
        foreach ($answer in $case[2..($case.Count - 1)]) { $answers.Enqueue($answer) }
        $install = Confirm-GCModUpdate -Plan @() -HasUpdates $case[0]
        if ($install -ne $case[1] -or $answers.Count -or $reports.Count -ne [int]($case[2] -eq 'm')) {
            throw "Unexpected update decision for $case"
        }
    }
}

function Test-ModPackSelection($Sandbox) {
    $answers = [Collections.Generic.Queue[string]]::new()
    function Read-Host($Prompt) { return $answers.Dequeue() }
    foreach ($case in @(@('', 'all'), @('C', 'core'), @('', 'core'), @('a', 'all'), @('', 'all'))) {
        $answers.Enqueue($case[0])
        if ((Select-GCModPack -Storage $Sandbox) -ne $case[1] -or $answers.Count) {
            throw "Incorrect pack selection for $case"
        }
    }
    $rows = @(
        @{ Mod = @{ id = '6B8E05204D634FA9'; core = $true } },
        @{ Mod = @{ id = 'AAAAAAAAAAAAAAAA'; core = $false } },
        @{ Mod = @{ id = 'BBBBBBBBBBBBBBBB'; core = $true } }
    )
    if (@(Get-GCPackPlan $rows all).Count -ne 3 -or @(Get-GCPackPlan $rows core).Count -ne 2) {
        throw 'Incorrect pack membership.'
    }
    $rows[0].Mod.core = $false
    try { Get-GCPackPlan $rows core | Out-Null }
    catch { if ($_.Exception.Message -like '*cannot verify*') { return }; throw }
    throw 'Missing Workshop pack did not stop core-only installation.'
}

function Test-CoreUpdate {
    # Only the pack is installed and rechecked, even if extras still need updates.
    $installed = [Collections.Generic.List[string]]::new()
    $messages = [Collections.Generic.List[string]]::new()
    function Select-GCAddonRoot { return @{ FullName = 'test' } }
    function Select-GCModPack { return 'core' }
    function Get-GCModCatalog {
        foreach ($id in '6B8E05204D634FA9','AAAAAAAAAAAAAAAA','BBBBBBBBBBBBBBBB') {
            [pscustomobject]@{ id = $id; core = $id -ne 'AAAAAAAAAAAAAAAA'; folder = $id
                version = '1.0.0'; files = @([pscustomobject]@{size=20}) }
        }
    }
    function Get-GCModPlan($Folder, $Mods) {
        foreach ($mod in $Mods) {
            $status = if ($installed.Contains($mod.id)) { 'current' } else { 'missing' }
            [pscustomobject]@{ Mod = $mod; Status = $status }
        }
    }
    function Read-Host($Prompt) { return '' }
    function Write-Host($Message, $ForegroundColor) { $messages.Add($Message) }
    function Install-GCModBatch($Rows, $Client, $Workers, $Lanes) {
        foreach ($row in $Rows) { $installed.Add($row.Mod.id) }
    }
    Start-GCModUpdater
    if (($installed -join ',') -ne '6B8E05204D634FA9,BBBBBBBBBBBBBBBB' -or
        $messages[-1] -notlike 'GC Workshop core mods are up to date*') { throw 'Incorrect core update or recheck.' }
}

function Test-ModFolderSelection($Sandbox) {
    $answers = [Collections.Generic.Queue[string]]::new()
    $warnings = [Collections.Generic.List[string]]::new()
    function Read-Host($Prompt) {
        if (!$answers.Count) { throw "Unexpected prompt: $Prompt" }
        return $answers.Dequeue()
    }
    function Write-Warning($Message) { $warnings.Add($Message) }
    $storage = Join-Path $Sandbox 'settings'
    $prefs = Join-Path $storage 'GlobalConflicts\ModUpdater\addons.txt'
    $docs = Join-Path $Sandbox 'redirected documents'
    $normal = [IO.Directory]::CreateDirectory((Join-Path $docs 'My Games\ArmaReforger\addons')).FullName
    $custom = [IO.Directory]::CreateDirectory((Join-Path $Sandbox 'My custom mods')).FullName
    $workbench = [IO.Directory]::CreateDirectory((Join-Path $docs 'My Games\ArmaReforgerWorkbench\addons')).FullName
    $logs = Join-Path $docs 'My Games\ArmaReforger\logs'
    $game = [IO.Directory]::CreateDirectory((Join-Path $logs 'logs_2026-01-01_01-01-01')).FullName
    $tools = [IO.Directory]::CreateDirectory((Join-Path $logs 'logs_2026-01-02_01-01-01')).FullName
    $header = @(
        "14:00:01 ENGINE : FileSystem: Current working directory: 'C:\Steam\Arma Reforger\'"
        '14:00:01 ENGINE : Addon dirs:'
        "14:00:01 ENGINE : dir: './addons'"
        "14:00:01 ENGINE : dir: '$($custom.Replace('\', '/'))'"
        '14:00:01 ENGINE : Available addons:'
    )
    [IO.File]::WriteAllLines((Join-Path $game 'console.log'), $header)
    $header[0] = "ENGINE : FileSystem: Current working directory: 'C:\Steam\Arma Reforger Tools\Workbench\'"
    $header[3] = "ENGINE : dir: '$normal'"
    [IO.File]::WriteAllLines((Join-Path $tools 'console.log'), $header)
    $candidates = @(Get-GCAddonCandidates -Documents $docs -Homes @($Sandbox))
    if ($candidates[0] -ne $custom -or $candidates[1] -ne $normal -or
        $candidates[2] -ne (Join-Path $Sandbox 'Documents\My Games\ArmaReforger\addons')) { throw 'Incorrect folder detection order.' }
    $answers.Enqueue('')
    $selected = Select-GCAddonRoot -Storage $storage -Candidates $candidates
    if ($selected.FullName -ne $custom -or [IO.File]::ReadAllText($prefs) -ne $custom) { throw 'Did not save detected folder.' }
    $answers.Enqueue('')
    $selected = Select-GCAddonRoot -Storage $storage -Candidates @($normal)
    if ($selected.FullName -ne $custom) { throw 'A valid saved folder should take precedence.' }
    $answers.Enqueue($workbench)
    $answers.Enqueue('"' + $normal + '"')
    $selected = Select-GCAddonRoot -Storage $storage -Candidates @()
    if ($selected.FullName -ne $normal -or [IO.File]::ReadAllText($prefs) -ne $normal -or $answers.Count) {
        throw 'Expected another prompt after an invalid Workbench selection.'
    }
    [IO.File]::WriteAllText($prefs, (Join-Path $Sandbox 'removed folder'))
    $answers.Enqueue($custom)
    $selected = Select-GCAddonRoot -Storage $storage -Candidates @()
    if ($selected.FullName -ne $custom -or !($warnings -match 'unavailable')) { throw 'Did not recover from an unavailable preference.' }
    $answers.Enqueue('')
    $selected = Select-GCAddonRoot -Storage $prefs -Candidates @($normal)
    if ($selected.FullName -ne $normal -or !($warnings -match 'Could not remember')) { throw 'Could not continue with read-only settings.' }

    $child = [IO.Directory]::CreateDirectory((Join-Path $workbench 'Example\addons')).FullName
    $project = [IO.Directory]::CreateDirectory((Join-Path $Sandbox 'project\addons')).FullName
    [IO.File]::WriteAllText((Join-Path $project 'example.gproj'), 'project')
    $forbidden = @($workbench, $child, $project)
    foreach ($marker in '.gc-launch-website','.gc-runtime-check') {
        $directory = [IO.Directory]::CreateDirectory((Join-Path $Sandbox ("case$marker\addons\$marker")))
        $forbidden += $directory.Parent.FullName
    }
    foreach ($path in $forbidden) {
        try { Get-GCModPlan -Folder $path -Mods @() | Out-Null }
        catch {
            if ($_.Exception.Message -match 'Workbench' -and $_.Exception.Message.Contains('ArmaReforger\addons')) { continue }
            throw
        }
        throw "Accepted a Workbench destination: $path"
    }
}

function Assert-ModState([string]$Expected, [string]$Path) {
    $result = @(Get-GCModPlan -Folder $Path -Mods @($sample))
    if ($result.Count -ne 1 -or $result[0].Status -ne $Expected) {
        throw "Expected one $Expected row, received $($result.Count) with status $($result.Status -join ', ')."
    }
    return $result[0]
}

function Assert-InstalledMod {
    $current = Assert-ModState 'current' $addons
    if ($current.Folder -ne $installed -or $current.Version -ne $sample.version) {
        throw 'The installed addon folder or version was not recognized.'
    }
    $offset = 0
    foreach ($part in $sample.files) {
        $actual = [IO.File]::ReadAllBytes((Join-Path $installed $part.name))
        $expected = [Convert]::ToBase64String($payload, $offset, $part.size)
        if ([Convert]::ToBase64String($actual) -cne $expected) { throw "Content mismatch in $($part.name)." }
        $offset += $part.size
    }
    if ($offset -ne $payload.Length) { throw 'Unexpected trailing bytes in the install stream.' }
}

function Test-LargeModDownload($Catalog, $Http, $Sandbox) {
    # Bound the double download to one modest local fixture.
    $large = $Catalog | Where-Object {
        $packs = @($_.files | Where-Object name -match '\.pak$')
        $packs.Count -eq 1 -and $packs[0].size -ge 64MB -and $packs[0].size -le 140MB -and
            ($_.files | Measure-Object size -Sum).Sum -lt 160MB
    } | Sort-Object { ($_.files | Measure-Object size -Sum).Sum } | Select-Object -First 1
    if (!$large) {
        Write-Host 'Skipping segmented download check. No eligible 64-140 MiB package.'
        return
    }
    $destination = [IO.Directory]::CreateDirectory((Join-Path $Sandbox 'segmented\addons')).FullName
    $pending = @(Get-GCModPlan -Folder $destination -Mods @($large))
    if ($pending.Count -ne 1 -or $pending[0].Status -ne 'missing') { throw 'Expected one missing large addon.' }
    Install-GCModBatch -Rows $pending -Client $Http -Workers 2
    $result = @(Get-GCModPlan -Folder $destination -Mods @($large))
    if ($result.Count -ne 1 -or $result[0].Status -ne 'current') { throw 'Incomplete large addon installation.' }

    # Compare the segmented result against an independent, unsplit download.
    # Each file boundary comes from the catalog, including the metadata at the end.
    $response = Get-GCResponse $Http ("/server-mods/install/" + $large.key + '?offset=0')
    try {
        $stream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        if ($stream.CanTimeout) { $stream.ReadTimeout = 60000 }
        $buffer = [byte[]]::new(256KB)
        foreach ($part in $large.files) {
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                $remaining = [long]$part.size
                while ($remaining -gt 0) {
                    $count = $stream.Read($buffer, 0, [int][Math]::Min([long]$buffer.Length, $remaining))
                    if (!$count) { throw "Reference download ended during $($part.name)." }
                    [void]$sha.TransformBlock($buffer, 0, $count, $buffer, 0)
                    $remaining -= $count
                }
                [void]$sha.TransformFinalBlock([byte[]]@(), 0, 0)
                $expected = [BitConverter]::ToString($sha.Hash).Replace('-', '')
            } finally { $sha.Dispose() }
            $path = Join-Path $result[0].Folder $part.name
            $local = [IO.File]::OpenRead($path)
            $check = [Security.Cryptography.SHA256]::Create()
            try {
                if ([BitConverter]::ToString($check.ComputeHash($local)).Replace('-', '') -ne $expected) {
                    throw "Segmented download differs from the single stream in $($part.name)."
                }
            } finally { $local.Dispose(); $check.Dispose() }
        }
        if ($stream.ReadByte() -ne -1) { throw 'Unexpected trailing bytes in the reference download.' }
    } finally { $response.Dispose() }
    Write-Host "Verified $($large.folder) against the single download stream."
}

$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$name = 'GC mod test ' + [guid]::NewGuid().ToString('N')
$sandbox = [IO.Directory]::CreateDirectory((Join-Path $temp $name)).FullName
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$handler.MaxConnectionsPerServer = 12
$http = [Net.Http.HttpClient]::new($handler)
try {
    Test-GCReleaseStatus
    Test-ModReportLink
    Test-ModUpdatePrompt
    Test-ModPackSelection $sandbox
    Test-CoreUpdate
    Test-ModFolderSelection $sandbox
    $http.BaseAddress = $testOrigin
    $http.Timeout = [TimeSpan]::FromSeconds(60)
    $catalog = @(Get-GCModCatalog -Client $http)
    if ($testOrigin.IsLoopback) { Test-LargeModDownload $catalog $http $sandbox }
    $sample = $catalog | Where-Object {
        ($_.files | Measure-Object -Property size -Sum).Sum -lt 500KB
    } | Sort-Object { ($_.files | Measure-Object -Property size -Sum).Sum } -Descending | Select-Object -First 1
    if (!$sample) { throw 'The local site needs a Workshop addon smaller than 500 KiB.' }
    # Exercise the actual in-process workers with one or more real packages.
    $batch = @($catalog | Where-Object {
        ($_.files | Measure-Object size -Sum).Sum -lt 500KB
    } | Select-Object -First 5)
    foreach ($workers in 1,2,3) {
        $destination = [IO.Directory]::CreateDirectory((Join-Path $sandbox "batch-$workers\addons")).FullName
        $pending = @(Get-GCModPlan $destination $batch)
        Install-GCModBatch -Rows $pending -Client $http -Workers $workers
        $result = @(Get-GCModPlan $destination $batch)
        if ($result.Count -ne $batch.Count -or ($result | Where-Object Status -ne 'current')) {
            throw "Incomplete batch with $workers workers."
        }
    }
    # A scan that became stale must surface the worker error to the main script.
    $rejected = $false
    try { Install-GCModBatch -Rows $pending -Client $http }
    catch { $rejected = $_.Exception.Message -match 'local addon changed' }
    if (!$rejected) { throw 'The worker failed to report a stale plan.' }
    $rejected = $false
    try { Install-GCModBatch -Rows @($pending[0], $pending[0]) -Client $http }
    catch { $rejected = $_.Exception.Message -match 'Duplicate addon ID' }
    if (!$rejected) { throw 'Two workers could target the same addon.' }
    if ($sample.folder -notmatch '^[^\\/:]+_[A-F0-9]{16}$' -or $sample.id -notmatch '^[A-F0-9]{16}$') {
        throw 'Unexpected test addon name.'
    }
    $payload = $http.GetByteArrayAsync("/server-mods/install/$($sample.key)?offset=0").GetAwaiter().GetResult()
    $addons = [IO.Directory]::CreateDirectory((Join-Path $sandbox 'addons')).FullName
    $saves = [IO.Directory]::CreateDirectory((Join-Path $addons 'saves')).FullName
    $save = Join-Path $saves 'save.txt'
    [IO.File]::WriteAllText($save, 'preserve save')
    $installed = Join-Path $addons $sample.folder
    $missing = Assert-ModState 'missing' $addons
    if ($missing.Folder -ne $installed) { throw 'Unexpected destination for a new addon.' }
    Install-GCMod -Row $missing -Client $http | Out-Null
    Assert-InstalledMod

    $notes = Join-Path $installed 'notes.txt'
    [IO.File]::WriteAllText($notes, 'preserve notes')
    $retired = Join-Path $installed 'data9999.pak'
    $manifest = $retired + '_99.99.99_manifest.json'
    [IO.File]::WriteAllText($retired, 'retired')
    [IO.File]::WriteAllText($manifest, '{}')
    $otherVersion = if ($sample.version -eq '0.0.0') { '0.0.1' } else { '0.0.0' }
    foreach ($fileName in 'meta','ServerData.json') {
        $filePath = Join-Path $installed $fileName
        $document = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($filePath))
        if ($fileName -eq 'meta') { $document.meta.versions[$document.meta.selectedRev].version = $otherVersion }
        else { $document.revision.version = $otherVersion }
        [IO.File]::WriteAllText($filePath, ($document | ConvertTo-Json -Depth 32 -Compress))
    }
    $update = Assert-ModState 'update' $addons
    if ($update.Version -ne $otherVersion) { throw 'The planner did not report the installed version.' }
    $held = [IO.File]::Open((Join-Path $installed 'data.pak'),'Open','Read','Read')
    try {
        $blocked = $false
        try { Install-GCModBatch -Rows @($update) -Client $http }
        catch { $blocked = $_.Exception.Message -like '*File in use*data.pak*Workbench*' }
        if (!$blocked -or (Test-Path -LiteralPath (Join-Path $installed 'gc-addon-update.pending'))) {
            throw 'Locked package was not stopped before a partial installation.'
        }
    } finally { $held.Dispose() }
    Install-GCMod -Row $update -Client $http | Out-Null
    Assert-InstalledMod
    if ([IO.File]::Exists($retired) -or [IO.File]::Exists($manifest)) { throw 'Retired Workshop files remain.' }

    [IO.File]::WriteAllBytes((Join-Path $installed 'data.pak'), [byte[]]@())
    $repair = Assert-ModState 'repair' $addons
    Install-GCMod -Row $repair -Client $http | Out-Null
    Assert-InstalledMod
    if ([IO.File]::ReadAllText($notes) -ne 'preserve notes' -or [IO.File]::ReadAllText($save) -ne 'preserve save') {
        throw 'Unrelated files changed during installation.'
    }
    [void][IO.Directory]::CreateDirectory((Join-Path $addons ('Duplicate_' + $sample.id)))
    Assert-ModState 'conflict' $addons | Out-Null

    # An older display name with the same Workshop ID must be repaired in place.
    $custom = [IO.Directory]::CreateDirectory((Join-Path $sandbox 'custom')).FullName
    $localName = 'OldName_' + $sample.id
    $local = [IO.Directory]::CreateDirectory((Join-Path $custom $localName)).FullName
    [IO.File]::Copy((Join-Path $installed 'ServerData.json'), (Join-Path $local 'ServerData.json'))
    $repair = Assert-ModState 'repair' $custom
    if ($repair.Folder -ne $local) { throw 'Wrong destination for a renamed addon.' }
    Install-GCMod -Row $repair -Client $http | Out-Null
    Assert-ModState 'current' $custom | Out-Null
    if ([IO.Directory]::GetDirectories($custom).Length -ne 1) { throw 'Made a duplicate copy of the renamed addon.' }
    $meta = (ConvertFrom-Json -InputObject ([IO.File]::ReadAllText((Join-Path $local 'meta')))).meta
    foreach ($item in $meta.versions[$meta.selectedRev].package.files) {
        if ($item.filePath -ne ('$profile:../addons/' + $localName + '/' + $item.name)) { throw 'Incorrect local addon path in meta.' }
    }

    $unsafe = [IO.Directory]::CreateDirectory((Join-Path $sandbox 'unsafe\addons')).FullName
    $tampered = $sample | ConvertTo-Json -Depth 32 | ConvertFrom-Json
    $tampered.files[0].name = '..\outside.pak'
    $rejected = $false
    try { Get-GCModPlan -Folder $unsafe -Mods @($tampered) | Out-Null }
    catch { $rejected = $true }
    if (!$rejected) { throw 'The planner accepted a filename with a parent directory.' }

    $linked = [IO.Directory]::CreateDirectory((Join-Path $sandbox 'linked\addons')).FullName
    $target = [IO.Directory]::CreateDirectory((Join-Path $sandbox 'link target')).FullName
    $junction = Join-Path $linked $sample.folder
    try {
        New-Item -ItemType Junction -Path $junction -Target $target | Out-Null
        Assert-ModState 'conflict' $linked | Out-Null
        if ([IO.Directory]::GetFileSystemEntries($target).Length) { throw 'The updater wrote through a junction.' }
    } finally {
        if ([IO.Directory]::Exists($junction)) { [IO.Directory]::Delete($junction) }
    }
    Write-Host "Verified $($sample.folder) ($($payload.Length) bytes) on PowerShell $($PSVersionTable.PSVersion). Install, update, repair and safety checks passed."
} finally {
    $http.Dispose()
    if ([IO.Path]::GetFullPath($sandbox) -ne (Join-Path $temp $name) -or $name -notmatch '^GC mod test [0-9a-f]{32}$') {
        throw 'Unexpected temporary test directory.'
    }
    Remove-Item -LiteralPath $sandbox -Recurse -Force
}
