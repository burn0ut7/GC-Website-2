$ErrorActionPreference='Stop'
. "$PSScriptRoot\..\GC-Mod-Updater.ps1"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$dir = Join-Path ([IO.Path]::GetTempPath()) ("gc-manual-" + [guid]::NewGuid())
$addons = "$dir\addons"
$dep = 'ABCD123456789ABC'
$source = "$addons\fixture_$dep"
[void][IO.Directory]::CreateDirectory($source)
[IO.File]::WriteAllText("$source\addon.gproj",(' GUID "' + $dep + '"'))
[IO.File]::WriteAllText("$source\data.pak",'test')
$zip = "$dir\fixture.zip"
$archive = [IO.Compression.ZipFile]::Open($zip,'Create')
try {
    foreach ($id in '623555110E2B2CA1','6A115D5DFF7ED870','6156F2F771D5D73E','62D55563549DA97C','6B8E05204D634FA9') {
        foreach ($name in 'addon.gproj','data.pak','resourceDatabase.rdb') {
            $entry = $archive.CreateEntry("$id/$name",'NoCompression')
            $out = $entry.Open()
            $bytes = [Text.Encoding]::ASCII.GetBytes((' GUID "' + $id + '"' + [Environment]::NewLine + ' Dependencies { "' + $dep + '" }'))
            $out.Write($bytes,0,$bytes.Length)
            $out.Dispose()
        }
    }
} finally { $archive.Dispose() }
$digest = (Get-FileHash $zip).Hash
function Read-Host($Prompt) { return $script:choice }
foreach ($script:choice in 'c','j') {
    $destination = "$dir\build-$choice"
    Install-GCManualBuild $zip $digest $addons $destination
    if (!(Test-Path "$destination\launch-options.txt") -or
        [IO.File]::ReadAllText("$destination\packed\$dep\data.pak") -ne 'test') { throw 'Missing dependency' }
    $linked = (Get-Item "$destination\packed\$dep").Attributes -band [IO.FileAttributes]::ReparsePoint
    if ([bool]$linked -ne ($choice -eq 'j')) { throw 'Wrong dependency mode' }
}
try { Expand-GCManualBuild $zip ('0'*64) "$dir\bad"; throw 'Bad digest accepted' }
catch { if ($_.Exception.Message -notmatch 'checksum mismatch') { throw } }
Write-Host 'Manual copy, junction, launch options and checksum tests passed.'
