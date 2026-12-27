# Run in Windows PowerShell 5.1 and PowerShell 7 against a local website with a populated mod catalog.
param([uri]$Origin = 'http://127.0.0.1:5000')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$testOrigin = $Origin
. (Join-Path $PSScriptRoot '..\GC-Mod-Updater.ps1')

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

$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$name = 'GC mod test ' + [guid]::NewGuid().ToString('N')
$sandbox = [IO.Directory]::CreateDirectory((Join-Path $temp $name)).FullName
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$http = [Net.Http.HttpClient]::new($handler)
try {
    $http.BaseAddress = $testOrigin
    $http.Timeout = [TimeSpan]::FromSeconds(60)
    $catalog = @(Get-GCModCatalog -Client $http)
    $sample = $catalog | Where-Object {
        ($_.files | Measure-Object -Property size -Sum).Sum -lt 500KB
    } | Sort-Object { ($_.files | Measure-Object -Property size -Sum).Sum } -Descending | Select-Object -First 1
    if (!$sample) { throw 'The local site needs a Workshop addon smaller than 500 KiB.' }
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
