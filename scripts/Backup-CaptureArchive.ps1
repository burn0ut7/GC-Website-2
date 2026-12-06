# Build a capture backup from the receipts inside the exact database dump.
# Published snapshots share one independent copy of each immutable archive batch.
param([Parameter(Mandatory)][string]$Dump,[Parameter(Mandatory)][string]$ArchivePath,
      [Parameter(Mandatory)][string]$BackupRoot,[Parameter(Mandatory)][string]$Bin, [string]$ManifestPath)
$ErrorActionPreference = 'Stop'
$objects = Join-Path $BackupRoot 'archive'
if ([IO.Path]::GetFullPath($objects).TrimEnd('\') -eq [IO.Path]::GetFullPath($ArchivePath).TrimEnd('\')) {
    throw 'The backup archive needs its own directory.'
}
function Assert-Batch($path,$size,$hash) {
    $item = Get-Item -LiteralPath $path
    if ($item.Length -ne $size -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $hash) {
        throw "Capture backup integrity check failed for $($item.Name)"
    }
}
New-Item -ItemType Directory -Path $objects -Force | Out-Null
$sql = Join-Path $BackupRoot "$([guid]::NewGuid()).receipts.partial"
$manifest = if ($ManifestPath) { $ManifestPath } else { "$Dump.manifest" }
$stage = "$manifest.$([guid]::NewGuid()).partial"
try {
    & (Join-Path $Bin 'pg_restore.exe') --data-only --schema=gc --table=ingest_receipts --file $sql $Dump
    if ($LASTEXITCODE) {throw 'Could not read intake receipts from the dump.'}
    $reader = [IO.File]::OpenText($sql)
    $writer = [IO.File]::CreateText($stage)
    $writer.WriteLine("dump-sha256 " + (Get-FileHash -LiteralPath $Dump).Hash)
    $found = $false
    $complete = $false
    while ($null -ne ($line = $reader.ReadLine())) {
        if (!$found) {
            if ($line -match '^COPY gc\.ingest_receipts \((.+)\) FROM stdin;$') {
                $columns = $Matches[1] -split ', '
                $name = [array]::IndexOf($columns,'archive_name')
                $bytes = [array]::IndexOf($columns,'byte_count')
                $digest = [array]::IndexOf($columns,'sha256')
                $status = [array]::IndexOf($columns,'status')
                if (@($name,$bytes,$digest,$status) -contains -1) {throw 'Unknown receipt layout.'}
                $found = $true
            }
            continue
        }
        if ($line -eq '\.') {$complete = $true; break}
        $row = $line.Split([char]9)
        $file = $row[$name]
        $hash = $row[$digest]
        if ($file -cnotmatch '^[0-9a-f]{32}-(stats|session|history|telemetry)-[0-9a-f]{32}-[0-9]+-([0-9A-F]{64})\.batch$' -or $Matches[2] -cne $hash) {
            throw 'Invalid archive name in dump.'
        }
        $original = Join-Path $ArchivePath $file
        $copy = Join-Path $objects $file
        if (![IO.File]::Exists($copy)) {
            $temp = "$copy.$([guid]::NewGuid()).partial"
            try {
                [IO.File]::Copy($original,$temp)
                Assert-Batch $temp ([long]$row[$bytes]) $hash
                [IO.File]::Move($temp,$copy)
            } finally { [IO.File]::Delete($temp) }
        } else { Assert-Batch $copy ([long]$row[$bytes]) $hash }
        $writer.WriteLine("$($row[$status]) $file")
    }
    if (!$complete) {throw 'Dump has no complete intake receipt section.'}
    $writer.Dispose()
    [IO.File]::Move($stage,$manifest)
    Write-Output $manifest
} finally {
    if ($reader) {$reader.Dispose()}
    if ($writer) {$writer.Dispose()}
    [IO.File]::Delete($sql)
    [IO.File]::Delete($stage)
}
