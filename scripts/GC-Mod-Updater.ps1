# Global Conflicts addon updater for Windows PowerShell 5.1 or PowerShell 7.
# Source: https://github.com/burn0ut7/GC-Website-2/blob/main/scripts/GC-Mod-Updater.ps1
# Run as a regular user. Only the public catalog and selected addon data are
# requested. No local files are uploaded and no downloaded code is executed.
#
# MIT License
# Copyright (c) 2026 Global Conflicts contributors
# Permission is hereby granted, free of charge, to any person obtaining a copy
# of this software and associated documentation files (the "Software"), to deal
# in the Software without restriction, including without limitation the rights
# to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
# copies of the Software, and to permit persons to whom the Software is
# furnished to do so, subject to the following conditions:
# The above copyright notice and this permission notice shall be included in all
# copies or substantial portions of the Software.
# THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
# IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
# FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
# AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
# LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
# OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
# SOFTWARE.

param([ValidateRange(1,3)][int]$ParallelDownloads = 2, [ValidateRange(1,24)][int]$MaxConnections = 24,
      [string]$PreviewZip, [string]$PreviewDigest)

Add-Type -AssemblyName System.Net.Http

function Get-GCResponse($Client, $Path, $Progress = $null, $Expected = 200) {
    # All clients share the same server limits. Honor its backoff before retrying.
    for ($attempt = 0; $attempt -lt 12; $attempt++) {
        $response = $Client.GetAsync($Path, [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        if ([int]$response.StatusCode -eq $Expected) {
            if ($Progress) { $Progress.Waiting = $false }
            return $response
        }
        $status = [int]$response.StatusCode
        $retry = $response.Headers.RetryAfter.Delta.TotalSeconds
        $response.Dispose()
        if ($status -ne 429) { throw "Server returned HTTP $status. Run the updater again to refresh the list." }
        if ($Progress) { $Progress.Waiting = $true }
        else { Write-Host 'Server busy. Waiting for a download slot...' }
        Start-Sleep -Seconds ([Math]::Max(5, [int]$retry))
    }
    throw 'All download slots are busy. Please try again later.'
}

function Get-GCModCatalog($Client) {
    $response = Get-GCResponse $Client '/server-mods/catalog'
    try {
        $catalog = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        if (!$catalog.mods.Count) { throw 'The server addon list is empty.' }
        $catalog.mods
    } finally { $response.Dispose() }
}

function Assert-GCPackage($Mod) {
    if ($Mod.id -notmatch '^[0-9a-f]{16}\z' -or $Mod.key -notmatch '^[0-9a-f]{64}\z' -or
        $Mod.version -notmatch '^\d+(\.\d+){1,3}\z' -or $Mod.folder -notmatch ('^[^\\/:*?"<>|\x00-\x1f]+_' + $Mod.id + '\z')) {
        throw 'Invalid addon identity.'
    }
    $names = @{}
    $payload = '(data[0-9]*\.pak|resourceDatabase\.rdb|thumbnail\.(png|jpg)|[^\\/:*?"<>|\x00-\x1f]+\.gproj)'
    $allowed = '^(meta|ServerData\.json|' + $payload + '(_' + [regex]::Escape($Mod.version) + '_manifest\.json)?)\z'
    foreach ($file in $Mod.files) {
        if ($file.name -notmatch $allowed -or $file.name -match '^(con|prn|aux|nul|com\d|lpt\d)\.' -or
            $names.ContainsKey($file.name) -or [long]$file.size -le 0) { throw 'Unexpected addon file.' }
        $names[$file.name] = $true
    }
    if (!$names['data.pak'] -or !$names['meta'] -or $Mod.files[-1].name -ne 'ServerData.json') {
        throw 'Incomplete addon package.'
    }
}

function Read-GCMetadata($Path) {
    $info = [IO.FileInfo]::new($Path)
    if ($info.Exists -and $info.Length -le 4194304) {
        try { return ([IO.File]::ReadAllText($Path) | ConvertFrom-Json -ErrorAction Stop) }
        catch { return $null }
    }
}

function Get-GCAddonRoot($Folder) {
    $root = [IO.DirectoryInfo]::new($Folder)
    $workbench = $root.FullName -match '[\\/](ArmaReforgerWorkbench[\\/]addons|\.gc-launch-website|\.gc-runtime-check)([\\/]|$)'
    if ($root.Exists -and ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Choose the real addons folder, not a link.' }
    if ($workbench -or $root.Name -eq 'ArmaReforgerWorkbench' -or
        ($root.Exists -and $root.GetFiles('*.gproj').Length) -or
        [IO.Directory]::Exists([IO.Path]::Combine($root.FullName, '.gc-launch-website')) -or
        [IO.Directory]::Exists([IO.Path]::Combine($root.FullName, '.gc-runtime-check'))) {
        throw 'This is a Workbench folder. Choose the game folder Documents\My Games\ArmaReforger\addons or your custom game addons folder.'
    }
    if (!$root.Exists -or $root.Name -match '(^saves$|_[a-f0-9]{16}$)' -or
        ($root.Name -ne 'addons' -and !($root.GetDirectories().Name -match '_[a-f0-9]{16}$') -and $root.GetFileSystemInfos().Length)) {
        throw 'Choose your addons folder or an empty custom folder.'
    }
    return $root
}

function Get-GCLoggedAddonRoot($Documents) {
    $logs = [IO.Path]::Combine($Documents, 'My Games\ArmaReforger\logs')
    if (![IO.Directory]::Exists($logs)) { return }
    # Reforger Tools shares this log directory. Only inspect the startup block
    # from a game client, ignoring relative paths to the game's own assets.
    $recent = Get-ChildItem -LiteralPath $logs -Directory -Filter 'logs_*' -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 32
    foreach ($log in $recent) {
        $file = [IO.Path]::Combine($log.FullName, 'console.log')
        try { $lines = @(Get-Content -LiteralPath $file -TotalCount 32 -Encoding UTF8 -ErrorAction Stop) }
        catch { continue }
        if (!($lines -match "ENGINE\s*:\s*FileSystem: Current working directory: '.*[\\/]Arma Reforger[\\/]?'") -or
            $lines -match 'ENGINE\s*:\s*CLI Params:.*\s-(server|config|gproj)\b') { continue }
        $paths = @{}
        $reading = $false
        foreach ($line in $lines) {
            if ($line -match 'ENGINE\s*:\s*Addon dirs:') { $reading = $true; continue }
            if ($line -match 'ENGINE\s*:\s*Available addons:') { break }
            if ($reading -and $line -match "ENGINE\s*:\s*dir: '([A-Za-z]:[\\/].*)'") {
                $path = $Matches[1]
                if ($path -match '[\\/]Arma Reforger( Tools)?[\\/]addons([\\/]|$)') { continue }
                try { $valid = Get-GCAddonRoot $path } catch { continue }
                $paths[$valid.FullName] = $true
            }
        }
        if ($paths.Count -eq 1) { return $paths.Keys }
        return
    }
}

function Get-GCAddonCandidates(
    $Documents = [Environment]::GetFolderPath('MyDocuments'),
    $Homes = @([Environment]::GetFolderPath('UserProfile'), $env:OneDrive, $env:OneDriveConsumer, $env:OneDriveCommercial)
) {
    # Windows resolves Documents even when it has been redirected to another drive.
    $relative = 'My Games\ArmaReforger\addons'
    if ($Documents) {
        Get-GCLoggedAddonRoot $Documents
        [IO.Path]::Combine($Documents, $relative)
    }
    foreach ($base in $Homes) {
        if ($base) { [IO.Path]::Combine($base, 'Documents', $relative) }
    }
}

function Select-GCAddonRoot(
    $Storage = [Environment]::GetFolderPath('LocalApplicationData'),
    $Candidates = $null
) {
    $preference = if ($Storage) { [IO.Path]::Combine($Storage, 'GlobalConflicts', 'ModUpdater', 'addons.txt') }
    $suggestion = $null
    if ($preference -and [IO.File]::Exists($preference)) {
        try {
            $saved = [IO.File]::ReadAllText($preference).Trim()
            if (![IO.Path]::IsPathRooted($saved)) { throw 'The saved path is invalid.' }
            $suggestion = Get-GCAddonRoot $saved
            Write-Host "Saved addons folder: $($suggestion.FullName)"
        } catch { Write-Warning "Your saved addons folder is unavailable. $($_.Exception.Message)" }
    }
    if (!$suggestion) {
        if ($null -eq $Candidates) { $Candidates = @(Get-GCAddonCandidates) }
        foreach ($candidate in ($Candidates | Select-Object -Unique)) {
            try { $suggestion = Get-GCAddonRoot $candidate } catch { continue }
            Write-Host "Detected addons folder: $($suggestion.FullName)"
            break
        }
    }
    if (!$suggestion) { Write-Host 'Find your game folder in Documents\My Games\ArmaReforger\addons or wherever you moved it.' }
    $prompt = if ($suggestion) { 'Press Enter to use this folder, or paste another addons folder path' }
              else { 'Paste your game addons folder path' }
    while ($true) {
        $path = (Read-Host $prompt).Trim().Trim('"')
        if (!$path -and $suggestion) { $path = $suggestion.FullName }
        if (!$path) { Write-Warning 'Enter your game addons folder path.'; continue }
        try { $selected = Get-GCAddonRoot $path; break }
        catch { Write-Warning $_.Exception.Message }
    }
    try {
        if (!$preference) { throw 'Local application data is unavailable.' }
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($preference))
        [IO.File]::WriteAllText($preference, $selected.FullName)
    } catch { Write-Warning "Could not remember this folder for next time. $($_.Exception.Message)" }
    return $selected
}

function Get-GCModPlan($Folder, $Mods) {
    $root = Get-GCAddonRoot $Folder
    $installed = @{}
    foreach ($entry in $root.GetFileSystemInfos()) {
        if ($entry.Name -match '_([0-9a-f]{16})\z') {
            $id = $Matches[1]
            if ($installed.ContainsKey($id) -or $entry -isnot [IO.DirectoryInfo] -or
                ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) { $installed[$id] = $null }
            else { $installed[$id] = $entry }
        }
    }
    $seen = @{}
    foreach ($mod in $Mods) {
        Assert-GCPackage $mod
        if ($seen[$mod.id]) { throw 'Duplicate addon ID in server list.' }
        $seen[$mod.id] = $true
        $dir = $installed[$mod.id]
        $path = [IO.Path]::Combine($root.FullName, $mod.folder)
        $status = 'missing'
        $version = $null
        if ($installed.ContainsKey($mod.id)) { $status = 'conflict' }
        if ($dir) {
            $path = $dir.FullName
            $entries = $dir.GetFileSystemInfos()
            $links = $entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }
            if (!$links) {
                $data = Read-GCMetadata ([IO.Path]::Combine($path, 'ServerData.json'))
                $meta = (Read-GCMetadata ([IO.Path]::Combine($path, 'meta'))).meta
                $version = $data.revision.version
                $pending = [IO.File]::Exists([IO.Path]::Combine($path, 'gc-addon-update.pending'))
                $matchesId = (!$data.id -or $data.id -eq $mod.id) -and (!$meta.id -or $meta.id -eq $mod.id)
                if ($matchesId -and ($data.id -or $meta.id -or $pending -or !$entries.Count)) {
                    $status = 'repair'
                    $revision = $null
                    if ($meta.versions -and $null -ne $meta.selectedRev) { $revision = $meta.versions[$meta.selectedRev] }
                    if (!$pending -and $version -and $version -ne $mod.version) { $status = 'update' }
                    elseif (!$pending -and $data.id -and $meta.id -and $version -eq $mod.version -and
                        $revision.version -eq $version -and !$revision.corrupted -and !$data.revision.corrupted -and
                        $revision.package.files.Count -and !($revision.package.files | Where-Object { $_.isCorrupted -or $_.isDownloaded -eq $false })) {
                        $status = 'current'
                        foreach ($file in $mod.files) {
                            $local = [IO.FileInfo]::new([IO.Path]::Combine($path, $file.name))
                            if (!$local.Exists -or !$local.Length -or
                                ($file.name -notmatch '^(meta|ServerData\.json)$' -and $local.Length -ne $file.size)) {
                                $status = 'repair'
                                break
                            }
                        }
                    }
                }
            }
        }
        [pscustomobject]@{ Status = $status; Mod = $mod; Folder = $path; Version = $version }
    }
}

function Get-GCModReportLink($Plan) {
    # Keep the catalog order. Only a catalog fingerprint and one status code per
    # addon go in the fragment. Browsers leave fragments out of HTTP requests.
    $codes = @{ current = 'c'; missing = 'm'; update = 'u'; repair = 'r'; conflict = 'x' }
    $states = [Text.StringBuilder]::new()
    $pairs = foreach ($row in $Plan) {
        if (!$codes.ContainsKey($row.Status)) { throw 'Unknown addon status.' }
        [void]$states.Append($codes[$row.Status])
        $row.Mod.id + '=' + $row.Mod.version
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($pairs -join ',')))
        $fingerprint = [BitConverter]::ToString($hash, 0, 8).Replace('-', '').ToLowerInvariant()
    } finally { $sha.Dispose() }
    return "https://new.globalconflicts.net/server-mods#mods=$fingerprint.$states"
}

function Assert-GCPartResponse($Response, $Offset, $Length, $Total) {
    $headers = $Response.Content.Headers
    $range = $headers.ContentRange
    if ([int]$Response.StatusCode -ne 206 -or $headers.ContentType.MediaType -ne 'application/octet-stream' -or
        $headers.ContentLength -ne $Length -or $range.Unit -ne 'bytes' -or $range.From -ne $Offset -or
        $range.To -ne ($Offset + $Length - 1) -or $range.Length -ne $Total) {
        throw "Unexpected response for addon segment (HTTP $([int]$Response.StatusCode)). Run the updater again."
    }
}

# A single large Workshop file can occupy multiple connections. All writes go to
# disjoint offsets of the same temporary file. Publish only after every copy ends.
function Receive-GCPart($Client, $Url, $Output, $Offset, $Length, $Total, $Progress, $Control) {
    $Output.SetLength($Length)
    $pending = [Collections.Generic.Queue[object]]::new()
    for ($pos = 0L; $pos -lt $Length; $pos += $size) {
        $size = [math]::Min([long]4MB, [long]($Length - $pos))
        if ($Length - $pos - $size -lt 4MB) { $size = $Length - $pos }
        $pending.Enqueue([pscustomobject]@{ Start = $pos; Size = $size; Attempts = 0 })
    }
    $cancel = [Threading.CancellationTokenSource]::new()
    $jobs = [Collections.ArrayList]::new()
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $resume = 0L
    $complete = 0L
    try {
        while ($pending.Count -or $jobs.Count) {
            if ($Control.Stop) { throw 'The update was interrupted.' }
            while ($pending.Count -and $clock.ElapsedMilliseconds -ge $resume) {
                # Share the host's current allowance across all active addon workers.
                # Existing copies may finish when the host asks us to scale down.
                if ($Control.Slots.CurrentCount -le $Control.Max - $Control.Limit -or !$Control.Slots.Wait(0)) { break }
                $piece = $pending.Dequeue()
                $path = $Url + '?offset=' + ($Offset + $piece.Start) + '&length=' + $piece.Size
                $task = $Client.GetAsync($path, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $cancel.Token)
                [void]$jobs.Add([pscustomobject]@{
                    Piece = $piece; Task = $task; Response = $null; File = $null
                    Written = 0L; LastProgress = $clock.ElapsedMilliseconds
                })
            }
            if (!$jobs.Count) { Start-Sleep -Milliseconds 50; continue }
            [void][Threading.Tasks.Task]::WaitAny([Threading.Tasks.Task[]]$jobs.Task, 250)
            $inFlight = 0L
            for ($i = $jobs.Count - 1; $i -ge 0; $i--) {
                $job = $jobs[$i]
                if (!$job.Task.IsCompleted) {
                    if ($job.File) {
                        $written = $job.File.Position - $job.Piece.Start
                        if ($written -gt $job.Written) {
                            $job.LastProgress = $clock.ElapsedMilliseconds
                            $job.Written = $written
                        }
                        $inFlight += $job.Written
                    }
                    if ($clock.ElapsedMilliseconds - $job.LastProgress -gt 90000) { throw 'Download stalled. Run the updater again.' }
                    continue
                }
                $piece = $job.Piece
                if (!$job.Response) {
                    $job.Response = $job.Task.GetAwaiter().GetResult()
                    if ([int]$job.Response.StatusCode -eq 429) {
                        $piece.Attempts++
                        if ($piece.Attempts -gt 12) { throw 'Server busy. Run the updater again later.' }
                        $delay = [math]::Max(5, [int]$job.Response.Headers.RetryAfter.Delta.TotalSeconds)
                        $resume = [math]::Max($resume, $clock.ElapsedMilliseconds + 1000L * $delay)
                        $pending.Enqueue($piece)
                    } else {
                        Assert-GCPartResponse $job.Response ($Offset + $piece.Start) $piece.Size $Total
                        if ($job.Response.Headers.Contains('X-GC-Segment-Limit')) {
                            $limit = [int]($job.Response.Headers.GetValues('X-GC-Segment-Limit') | Select-Object -First 1)
                            $Control.Limit = [math]::Max(1, [math]::Min([int]$Control.Max, $limit))
                        }
                        $job.File = [IO.FileStream]::new($Output.Name, 'Open', 'Write', 'ReadWrite', 65536, $true)
                        $job.File.Position = $piece.Start
                        $job.Task = $job.Response.Content.CopyToAsync($job.File)
                        continue
                    }
                } else {
                    [void]$job.Task.GetAwaiter().GetResult()
                    if ($job.File.Position -ne $piece.Start + $piece.Size) { throw 'Incomplete addon segment. Run the updater again.' }
                    $job.File.Dispose()
                    $complete += $piece.Size
                }
                $job.Response.Dispose()
                $jobs.RemoveAt($i)
                [void]$Control.Slots.Release()
            }
            if ($Progress) {
                $Progress.Waiting = $clock.ElapsedMilliseconds -lt $resume
                $Progress.Bytes = $Offset + $complete + $inFlight
            }
        }
        if ($complete -ne $Length) { throw 'Incomplete addon download. Run the updater again.' }
    } finally {
        $cancel.Cancel()
        $cancel.Dispose()
        foreach ($job in $jobs) {
            if (!$job.Response -and $job.Task.Status -eq 'RanToCompletion') { $job.Response = $job.Task.Result }
            if ($job.Response) { $job.Response.Dispose() }
            if ($job.File) { $job.File.Dispose() }
            [void]$Control.Slots.Release()
        }
    }
}

function Install-GCMod($Row, $Client, $Progress = $null, $Control = $null) {
    $mod = $Row.Mod
    Assert-GCPackage $mod
    $dir = [IO.DirectoryInfo]::new($Row.Folder)
    if ($Row.Status -notin 'missing','repair','update' -or $dir.Name -notmatch ('_' + $mod.id + '\z') -or
        ($dir.Parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Check your addons folder again.' }
    # Recheck the target before writing. Never follow links or merge duplicate IDs.
    $check = Get-GCModPlan $dir.Parent.FullName @($mod)
    if ($check.Folder -ne $dir.FullName -or $check.Status -ne $Row.Status) { throw 'The local addon changed. Check again.' }
    $url = '/server-mods/install/' + $mod.key
    $response = $null
    $total = [long]($mod.files | Measure-Object -Property size -Sum).Sum
    $segmented = $Control.Max -gt 1 -and ($mod.files | Where-Object { $_.size -ge 32MB })
    try {
        if (!$dir.Exists) { $dir.Create() }
        $marker = [IO.Path]::Combine($dir.FullName, 'gc-addon-update.pending')
        $lock = [IO.File]::Open($marker, 'OpenOrCreate', 'Write', 'None')
        try {
            if ($lock.Length) { throw 'Unexpected update marker in the addon folder.' }
            $buffer = [byte[]]::new(262144)
            $received = 0L
            $next = 256KB
            for ($index = 0; $index -lt $mod.files.Count; $index++) {
                $part = $mod.files[$index]
                $split = $segmented -and $part.size -ge 32MB
                if ($split -and $response) { $response.Dispose(); $response = $null }
                if (!$split -and !$response) {
                    # Coalesce consecutive small files so metadata needs just one request.
                    if ($segmented) {
                        $length = 0L
                        for ($j = $index; $j -lt $mod.files.Count -and $mod.files[$j].size -lt 32MB; $j++) {
                            $length += $mod.files[$j].size
                        }
                        $response = Get-GCResponse $Client ($url + "?offset=$received&length=$length") $Progress 206
                        Assert-GCPartResponse $response $received $length $total
                    } else {
                        $response = Get-GCResponse $Client ($url + '?offset=0') $Progress
                        $headers = $response.Content.Headers
                        if ($headers.ContentType.MediaType -ne 'application/octet-stream' -or
                            ($null -ne $headers.ContentLength -and $headers.ContentLength -ne $total)) { throw 'Unexpected server response.' }
                    }
                    $stream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
                    if ($stream.CanTimeout) { $stream.ReadTimeout = 60000 }
                }
                $target = [IO.Path]::Combine($dir.FullName, $part.name)
                $temp = [IO.Path]::Combine($dir.FullName, [IO.Path]::GetRandomFileName())
                $share = if ($split) { 'ReadWrite' } else { 'None' }
                $output = [IO.File]::Open($temp, 'CreateNew', 'Write', $share)
                try {
                    # Commit one complete file at a time. No ZIP or backup mod folder.
                    try {
                        $remaining = [long]$part.size
                        if ($split) {
                            Receive-GCPart $Client $url $output $received $remaining $total $Progress $Control
                            $received += $remaining
                            $remaining = 0
                        }
                        while ($remaining -gt 0) {
                            $count = $stream.Read($buffer, 0, [int][Math]::Min([long]$buffer.Length, $remaining))
                            if (!$count) { throw 'Download interrupted. Run Update all again before playing.' }
                            $output.Write($buffer, 0, $count)
                            $remaining -= $count
                            $received += $count
                            if ($Progress -and $received -ge $next) {
                                $Progress.Bytes = $received
                                $next = $received + 256KB
                            }
                        }
                    } finally { $output.Dispose() }
                    if ($part.name -eq 'meta' -and $dir.Name -cne $mod.folder) {
                        $document = Read-GCMetadata $temp
                        if (!$document.meta.versions) { throw 'Invalid Workshop metadata.' }
                        foreach ($item in $document.meta.versions[$document.meta.selectedRev].package.files) {
                            $item.filePath = '$profile:../addons/' + $dir.Name + '/' + $item.name
                        }
                        [IO.File]::WriteAllText($temp, ($document | ConvertTo-Json -Depth 64 -Compress))
                    }
                    if ([IO.File]::Exists($target)) { [IO.File]::Replace($temp, $target, [NullString]::Value) }
                    else { [IO.File]::Move($temp, $target) }
                } finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
            }
            # Retire only old Workshop files identified by their versioned manifests.
            $keep = $mod.files.name
            foreach ($file in $dir.GetFiles('*_manifest.json')) {
                if ($file.Name -notin $keep -and $file.Name -match '^(data[0-9]*\.pak|resourceDatabase\.rdb|thumbnail\.(png|jpg)|.+\.gproj)_\d+(\.\d+){1,3}_manifest\.json\z') {
                    $old = $Matches[1]
                    if ($old -notin $keep) { [IO.File]::Delete([IO.Path]::Combine($dir.FullName, $old)) }
                    $file.Delete()
                }
            }
        } finally { $lock.Dispose() }
        [IO.File]::Delete($marker)
        if ($Progress) { $Progress.Bytes = $received; $Progress.Done = $true }
    } finally { if ($response) { $response.Dispose() } }
}

function Format-GCDownloadEta([long]$Remaining, [double]$Rate) {
    if ($Remaining -le 0) { return 'Finishing installation' }
    if ($Rate -le 0) { return 'Estimating time left...' }
    $seconds = [math]::Ceiling($Remaining / $Rate)
    if ($seconds -ge 3600) {
        return '{0}h {1}m left' -f [math]::Floor($seconds / 3600), [math]::Floor(($seconds % 3600) / 60)
    }
    if ($seconds -ge 60) { return '{0}m {1}s left' -f [math]::Floor($seconds / 60), ($seconds % 60) }
    return "$($seconds)s left"
}

# Check the whole selection before any worker writes a marker or replaces a file.
function Assert-GCFilesAvailable($Rows) {
    foreach ($row in $Rows) {
        if ($row.Status -notin 'update','repair') { continue }
        $dir = [IO.DirectoryInfo]::new($row.Folder)
        if (!$dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The local addon changed. Check again.'
        }
        foreach ($file in $dir.GetFiles()) {
            if ($file.Name -notin $row.Mod.files.name -and $file.Name -notmatch '^(data[0-9]*\.pak|gc-addon-update\.pending)$') { continue }
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'The local addon changed. Check again.' }
            try {
                $handle = $file.Open('Open','Read','None')
                $handle.Dispose()
            } catch {
                $code = $_.Exception.GetBaseException().HResult -band 0xffff
                $path = $dir.Name + '\' + $file.Name
                if ($code -in 32,33) {
                    throw "File in use: $path. Close Arma Reforger and Workbench, then run the updater again. No downloads started."
                }
                throw "Cannot open $path. Check folder permissions and run the updater again."
            }
        }
    }
}

function Install-GCModBatch($Rows, $Client, [ValidateRange(1,3)][int]$Workers = 2, [ValidateRange(1,24)][int]$Lanes = 24) {
    if (!$Rows.Count) { return }
    if ($Workers -eq 1) { $Lanes = 1 }
    $Workers = [Math]::Min($Workers, [int]$Rows.Count)
    $queue = [Collections.Concurrent.ConcurrentQueue[object]]::new()
    $stats = @{}
    $total = 0L
    # Start larger addons first so one large file is less likely to finish alone.
    foreach ($row in ($Rows | Sort-Object { ($_.Mod.files | Measure-Object size -Sum).Sum } -Descending)) {
        $id = $row.Mod.id
        if ($stats.ContainsKey($id)) { throw 'Duplicate addon ID in download list.' }
        $stats[$id] = [hashtable]::Synchronized(@{ Bytes = 0L; Done = $false; Waiting = $false })
        $total += ($row.Mod.files | Measure-Object size -Sum).Sum
        $queue.Enqueue($row)
    }

    Assert-GCFilesAvailable $Rows

    # In-process runspaces share one HTTP client. Use only functions from this
    # script so a downloaded copy needs to be opened just once on PowerShell 5.1.
    $state = [System.Management.Automation.Runspaces.InitialSessionState]::CreateDefault()
    foreach ($name in 'Get-GCResponse','Assert-GCPackage','Read-GCMetadata','Get-GCAddonRoot','Get-GCModPlan',
        'Assert-GCPartResponse','Receive-GCPart','Install-GCMod') {
        $definition = (Get-Command -Name $name -CommandType Function).Definition
        $state.Commands.Add([System.Management.Automation.Runspaces.SessionStateFunctionEntry]::new($name, $definition))
    }
    $worker = {
        param($Queue, $Client, $Stats, $Control)
        $ErrorActionPreference = 'Stop'
        $row = $null
        try {
            while (!$Control.Stop -and $Queue.TryDequeue([ref]$row)) {
                if (Get-Process -Name ArmaReforger,ArmaReforgerSteam -ErrorAction SilentlyContinue) {
                    throw 'Close Arma Reforger and run the updater again.'
                }
                Install-GCMod $row $Client $Stats[$row.Mod.id] $Control
            }
        } catch {
            $Control.Failures.Enqueue("$($row.Mod.folder) - $($_.Exception.GetBaseException().Message)")
            $Control.Stop = $true
        }
    }
    $control = [hashtable]::Synchronized(@{
        Failures = [Collections.Concurrent.ConcurrentQueue[string]]::new()
        Stop = $false; Max = $Lanes; Limit = $Lanes; Slots = [Threading.SemaphoreSlim]::new($Lanes, $Lanes)
    })
    $pool = [RunspaceFactory]::CreateRunspacePool($state)
    $jobs = @()
    $activity = 'Updating server addons'
    try {
        [void]$pool.SetMaxRunspaces($Workers)
        $pool.Open()
        if ($Workers -gt 1) { Write-Host "Downloading up to $Workers addons at a time. Keep Arma Reforger closed." }
        else { Write-Host 'Downloading addons. Keep Arma Reforger closed.' }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        for ($i = 0; $i -lt $Workers; $i++) {
            $ps = [PowerShell]::Create()
            $ps.RunspacePool = $pool
            [void]$ps.AddScript($worker.ToString()).AddArgument($queue).AddArgument($Client).AddArgument($stats).AddArgument($control)
            $jobs += [pscustomobject]@{ Shell = $ps; Result = $ps.BeginInvoke() }
        }
        $previous = 0L
        $lastMovement = 0.0
        $last = 0.0
        $rate = 0.0
        while ($jobs.Result.IsCompleted -contains $false) {
            $active = $jobs.Result | Where-Object { !$_.IsCompleted } | Select-Object -First 1
            if (!$active) { break }
            [void]$active.AsyncWaitHandle.WaitOne(250)
            $now = $clock.Elapsed.TotalSeconds
            if ($now - $last -lt 0.5) { continue }
            $received = 0L
            $done = $waiting = 0
            foreach ($stat in $stats.Values) {
                $received += $stat.Bytes
                if ($stat.Done) { $done++ }
                if ($stat.Waiting) { $waiting++ }
            }
            $sample = ($received - $previous) / ($now - $last)
            $rate = if ($rate) { 0.6 * $rate + 0.4 * $sample } else { $sample }
            # Discard stale speed during a pause and restart with the next sample.
            if ($sample -gt 0) { $lastMovement = $now }
            elseif ($now - $lastMovement -ge 3) { $rate = 0.0 }
            $last = $now
            $previous = $received
            $eta = Format-GCDownloadEta ($total - $received) $rate
            $status = '{0:N1} MiB/s ({1:N0} Mbps) combined | {2} | {3}/{4} installed | {5:N1} of {6:N1} MiB' -f ($rate / 1MB), ($rate * 8 / 1e6), $eta, $done, $Rows.Count, ($received / 1MB), ($total / 1MB)
            if ($waiting) { $status += " | $waiting waiting for server slots" }
            Write-Progress -Activity $activity -Status $status -PercentComplete (100 * $received / $total)
        }
        foreach ($job in $jobs) { [void]$job.Shell.EndInvoke($job.Result) }
        if (!$control.Failures.IsEmpty) { throw $control.Failures.ToArray()[0] }
        foreach ($stat in $stats.Values) { if (!$stat.Done) { throw 'Update interrupted. Run the updater again.' } }
        $average = $total / $clock.Elapsed.TotalSeconds
        Write-Host ('Download complete. Average speed {0:N1} MiB/s ({1:N0} Mbps).' -f ($average / 1MB), ($average * 8 / 1e6))
    } finally {
        $control.Stop = $true
        foreach ($job in $jobs) { $job.Shell.Dispose() }
        $pool.Dispose()
        $control.Slots.Dispose()
        Write-Progress -Activity $activity -Completed
    }
}

function Select-GCModPack($Storage = [Environment]::GetFolderPath('LocalApplicationData')) {
    $file = if ($Storage) { [IO.Path]::Combine($Storage, 'GlobalConflicts', 'ModUpdater', 'pack.txt') }
    $default = 'all'
    try {
        if ($file -and [IO.File]::Exists($file) -and [IO.File]::ReadAllText($file).Trim() -eq 'core') {
            $default = 'core'
        }
    } catch { Write-Warning 'Could not read the saved mod pack. Choose A or C below.' }
    $prompt = if ($default -eq 'core') { '[Enter/C] Core only  [A] All mods' }
              else { '[Enter/A] All mods  [C] Core only' }
    Write-Host 'Core includes GC Workshop and everything it requires. Other installed mods stay on your PC.'
    while ($true) {
        $choice = (Read-Host $prompt).Trim()
        if (!$choice) { return $default }
        if ($choice -in 'a','c') { break }
        Write-Warning 'Press Enter for the default, A for all mods or C for core only.'
    }
    $pack = if ($choice -eq 'c') { 'core' } else { 'all' }
    try {
        if (!$file) { throw 'Local application data is unavailable.' }
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
        [IO.File]::WriteAllText($file, $pack)
    } catch { Write-Warning "Could not remember this mod pack for next time. $($_.Exception.Message)" }
    return $pack
}

function Get-GCPackPlan($Plan, $Pack) {
    if ($Pack -eq 'all') { return $Plan }
    $core = @($Plan | Where-Object { $_.Mod.core -eq $true })
    if (!($core | Where-Object { $_.Mod.id -eq '6B8E05204D634FA9' })) {
        throw 'The server cannot verify the GC Workshop pack right now. Try again later or choose A for all mods.'
    }
    return $core
}

function Show-GCReleaseStatus($Report, $Plan) {
    $names = [ordered]@{
        '623555110E2B2CA1' = 'Core'
        '6A115D5DFF7ED870' = 'Lobby'
        '6156F2F771D5D73E' = 'Units'
        '62D55563549DA97C' = 'Missions'
        '6B8E05204D634FA9' = 'Workshop'
    }
    $rows = @{}
    foreach ($item in $Report) { $rows[$item.Mod.id] = $item }
    $selected = @($Plan | ForEach-Object { $_.Mod.id })
    Write-Host 'Global Conflicts' -ForegroundColor Cyan
    $format = '  {0,-10} {1,-12} {2,-12} {3,-10} {4}'
    Write-Host ($format -f 'Mod','Your PC','Server','Source','Status')
    $absent = @()
    foreach ($id in $names.Keys) {
        $row = $rows[$id]
        if (!$row) {
            $absent += $names[$id]
            Write-Host ($format -f $names[$id],'-','-','-','Absent from server catalog') -ForegroundColor Yellow
            continue
        }
        $source = if ($row.Mod.serverBuild) { 'Custom' } else { 'Workshop' }
        $version = if ($row.Version) { $row.Version } else { '-' }
        $state = switch ($row.Status) {
            'current'  { 'Up to date' }
            'missing'  { 'Download' }
            'update'   { 'Update' }
            'repair'   { 'Repair' }
            'conflict' { 'Folder conflict' }
            default    { 'Unknown' }
        }
        if ($id -notin $selected) { $state = 'Outside selected pack' }
        $color = if ($state -eq 'Up to date') { 'Green' } else { 'Yellow' }
        Write-Host ($format -f $names[$id],$version,$row.Mod.version,$source,$state) -ForegroundColor $color
    }
    if ($absent.Count) {
        throw ("Server catalog incomplete. Missing GC mods: " + ($absent -join ', ') + ". Ask an admin to check the server add-ons folder. Readiness could not be verified.")
    }
    if ($rows.Count -and !($Report | Where-Object { $_.Mod.serverBuild })) {
        Write-Host 'No custom build is live. Saved builds appear here only after installation on the server.'
    }
}

function Confirm-GCModUpdate($Plan, [bool]$HasUpdates, $Action = 'Update all') {
    Write-Host 'M opens your mod status in the browser. The link contains no folder paths or installed version numbers.'
    $prompt = if ($HasUpdates) { "[Enter] $Action  [M] View mod status  [N] Cancel" }
              else { '[Enter] Finish  [M] View mod status' }
    $choice = Read-Host $prompt
    if ($choice -eq 'm') {
        Start-Process -FilePath (Get-GCModReportLink -Plan $Plan)
        if ($HasUpdates) { $choice = Read-Host "[Enter] $Action  [N] Cancel" }
    }
    return $HasUpdates -and ($choice -eq '' -or $choice -eq 'y')
}

function Get-GCManualBuild($Client) {
    $response = $Client.GetAsync('/server-mods/manual').GetAwaiter().GetResult()
    try {
        if ([int]$response.StatusCode -eq 204) { return }
        if ([int]$response.StatusCode -ne 200) { throw 'Could not check manual distribution.' }
        $info = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        if ($info.id -notmatch '^[a-f0-9-]{36}\z' -or $info.sha256 -notmatch '^[a-f0-9]{64}\z' -or
            $info.bytes -le 0 -or $info.bytes -gt 2GB) { throw 'Invalid manual build.' }
        return $info
    } finally { $response.Dispose() }
}

function Expand-GCManualBuild($Zip, $Digest, $Target) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $ids = @('623555110E2B2CA1','6A115D5DFF7ED870','6156F2F771D5D73E','62D55563549DA97C','6B8E05204D634FA9')
    if ($Digest -notmatch '^[0-9a-f]{64}\z' -or (Get-FileHash -LiteralPath $Zip -Algorithm SHA256).Hash -ne $Digest) {
        throw 'Manual ZIP checksum mismatch.'
    }
    if (Test-Path -LiteralPath $Target) { throw 'Use a fresh directory for the manual build.' }
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        $seen = @{}
        $expanded = 0L
        $included = @{}
        foreach ($entry in $archive.Entries) {
            $expanded += $entry.Length
            if ($entry.FullName -cnotmatch '^([A-F0-9]{16})/(addon\.gproj|resourceDatabase\.rdb|data\.pak|thumbnail\.png)\z' -or
                $Matches[1] -notin $ids -or $entry.Length -le 0 -or $expanded -gt 2GB -or
                $seen[$entry.FullName]) { throw 'Unexpected manual ZIP contents.' }
            $included[$Matches[1]] = $true
            $seen[$entry.FullName] = $true
        }
        $ids = @($ids | Where-Object { $included[$_] })
        if (!$ids.Count) { throw 'Empty manual package.' }
        foreach ($id in $ids) {
            foreach ($name in 'addon.gproj','resourceDatabase.rdb','data.pak') {
                if (!$seen["$id/$name"]) { throw "Missing $id/$name" }
            }
        }
        [IO.Compression.ZipFileExtensions]::ExtractToDirectory($archive,$Target)
    } finally { $archive.Dispose() }
    foreach ($id in $ids) {
        if ([IO.File]::ReadAllText("$Target\$id\addon.gproj") -notmatch ('(?m)^\s*GUID\s+"' + $id + '"')) {
            throw 'Wrong project in manual build.'
        }
    }
    return $ids
}

function Install-GCManualBuild($Zip, $Digest, $Root, $Destination) {
    $dir = [IO.Path]::GetFullPath($Destination)
    if ($dir.Contains(',') -or (Test-Path -LiteralPath $dir)) { throw 'Choose a new folder without commas.' }
    $ids = @(Expand-GCManualBuild $Zip $Digest "$dir\packed")
    $installed = @{}
    foreach ($folder in (Get-GCAddonRoot $Root).GetDirectories()) {
        if ($folder.Name -match '_([A-F0-9]{16})\z') {
            $key = $Matches[1]
            if ($installed.ContainsKey($key) -or ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                $installed[$key] = $null
            } else { $installed[$key] = $folder }
        }
    }
    # Use a separate search path so duplicate Workshop GUIDs cannot shadow the manual projects.
    $pending = [Collections.Generic.Queue[string]]::new()
    $launchIds = @(($ids + '6B8E05204D634FA9') | Select-Object -Unique)
    foreach ($id in $launchIds) { $pending.Enqueue($id) }
    $visited = @{}
    $dependencies = @{}
    $bytes = 0L
    while ($pending.Count) {
        $id = $pending.Dequeue()
        if ($visited[$id] -or $id -in '58D0FB3206B6F859','5614BBCCBB55ED1C','6566A2D70498DA6B') { continue }
        $visited[$id] = $true
        $project = "$dir\packed\$id\addon.gproj"
        if ($id -notin $ids) {
            $folder = $installed[$id]
            if (!$folder) { throw "Missing or duplicate dependency $id. Update Workshop dependencies first." }
            $files = @($folder.GetFiles() | Where-Object Name -Match '^(data[0-9]*\.pak|resourceDatabase\.rdb|[^\\/]+\.gproj|thumbnail\.(png|jpg))\z')
            $projects = @($files | Where-Object Extension -eq '.gproj')
            if ($projects.Count -ne 1 -or !($files | Where-Object Extension -eq '.pak') -or ($files | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) -or
                [IO.File]::Exists([IO.Path]::Combine($folder.FullName,'gc-addon-update.pending'))) { throw "Check dependency $id." }
            $project = $projects[0].FullName
            $dependencies[$id] = $files
            $bytes += ($files | Measure-Object Length -Sum).Sum
        }
        $text = [IO.File]::ReadAllText($project)
        if ($text -notmatch ('(?m)^\s*GUID\s+"' + $id + '"')) { throw "Wrong dependency $id." }
        $block = [regex]::Match($text,'(?m)^\s*Dependencies\s*\{([^{}]*)\}').Groups[1].Value
        foreach ($match in [regex]::Matches($block,'"([0-9a-fA-F]{16})"')) { $pending.Enqueue($match.Groups[1].Value.ToUpperInvariant()) }
    }
    Write-Host ('Separate local dependency copies need {0:N1} GiB. Workshop files stay unchanged.' -f ($bytes / 1GB))
    Write-Host 'Junctions reuse installed dependencies. Changes to those folders affect both profiles.'
    $mode = if ($bytes) { Read-Host '[J] Link dependencies  [C] Copy  [Enter] Cancel' }
    if ($bytes -and $mode -notin 'j','c') { throw 'Manual setup cancelled.' }
    foreach ($id in $dependencies.Keys) {
        if ($mode -eq 'j') {
            New-Item -ItemType Junction -Path "$dir\packed\$id" -Target $installed[$id].FullName -ErrorAction Stop | Out-Null
            continue
        }
        [void][IO.Directory]::CreateDirectory("$dir\packed\$id")
        foreach ($file in $dependencies[$id]) { $file.CopyTo("$dir\packed\$id\$($file.Name)",$false) | Out-Null }
    }
    $options = '-profile "{0}\profile" -addonDownloadDir "{0}\downloads" -addonsDir "{0}\packed" -addons {1}' -f $dir,($launchIds -join ',')
    [IO.File]::WriteAllText("$dir\launch-options.txt",$options)
    Write-Host 'For the manual session use these launch options. Clear them to return to Workshop.'
    Write-Host $options
}

function Receive-GCManualBuild($Client, $Info, $Root) {
    $base = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'GlobalConflicts\Manual'
    $dir = Join-Path $base ($Info.id + '-' + [guid]::NewGuid().ToString('N').Substring(0,8))
    [void][IO.Directory]::CreateDirectory($base)
    $zip = "$dir.zip"
    $response = Get-GCResponse $Client ("/server-mods/manual/" + $Info.id)
    try {
        if ($response.Content.Headers.ContentLength -ne $Info.bytes) { throw 'Package size changed. Retry.' }
        $stream = [IO.File]::Open($zip,[IO.FileMode]::CreateNew)
        try { $response.Content.CopyToAsync($stream).GetAwaiter().GetResult() | Out-Null }
        finally { $stream.Dispose() }
    } finally { $response.Dispose() }
    if ((Get-GCManualBuild $Client).id -ne $Info.id) { throw 'Manual build changed. Run the updater again.' }
    Install-GCManualBuild $zip $Info.sha256 $Root $dir
}


function Start-GCModUpdater {
    $ErrorActionPreference = 'Stop'
    Write-Host 'Global Conflicts - Arma Reforger addon updater' -ForegroundColor Cyan
    Write-Host 'Close Arma Reforger and Workbench before updating. No addon files will change until you confirm.'
    $root = Select-GCAddonRoot
    if ($PreviewZip) {
        $base = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'GlobalConflicts\Manual'
        Install-GCManualBuild $PreviewZip $PreviewDigest $root.FullName (Join-Path $base ([guid]::NewGuid().ToString('N')))
        return
    }
    $pack = Select-GCModPack
    $action = if ($pack -eq 'core') { 'Update core only' } else { 'Update all' }
    $label = if ($pack -eq 'core') { 'GC Workshop core mods' } else { 'All server addons' }

    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.MaxConnectionsPerServer = if ($ParallelDownloads -eq 1) { 1 } else { $MaxConnections }
    $client = [Net.Http.HttpClient]::new($handler)
    $client.BaseAddress = [Uri]'https://new.globalconflicts.net/'
    try {
        $manual = $null
        try { $manual = Get-GCManualBuild $client } catch { Write-Warning 'Manual channel unavailable. Continuing with Workshop.' }
        if ($manual) {
            Write-Host ('Manual PC build {0} available ({1:N1} MiB). Choose linked or copied dependencies.' -f $manual.id.Substring(0,8), ($manual.bytes / 1MB))
            if ((Read-Host '[Enter] Normal Workshop update  [M] Install manual build') -eq 'm') {
                Receive-GCManualBuild $client $manual $root.FullName
                return
            }
        }
        Write-Host 'Checking versions...'
        $mods = @(Get-GCModCatalog $client)
        if ($mods | Where-Object { $_.serverBuild }) {
            Write-Host 'Local PC session. Use the host launch instructions. Run the updater again when GC restores Workshop versions.' -ForegroundColor Yellow
        }
        # The browser report fingerprint requires the complete catalog in server order.
        $report = @(Get-GCModPlan $root.FullName $mods)
        $plan = @(Get-GCPackPlan $report $pack)
        Write-Host ("{0} ({1} of {2} addons)" -f $label, $plan.Count, $report.Count)
        Show-GCReleaseStatus $report $plan
        $pending = @($plan | Where-Object Status -in 'missing','update','repair')
        $blocked = @($plan | Where-Object Status -eq 'conflict')
        foreach ($row in $blocked) { Write-Warning ("Skipped conflicting folder for " + $row.Mod.folder) }
        if ($pending.Count) {
            Write-Host 'Downloads needed (up-to-date mods skipped)' -ForegroundColor Cyan
            $total = 0L
            foreach ($row in $pending) {
                $total += ($row.Mod.files | Measure-Object -Property size -Sum).Sum
                Write-Host ('{0}  {1}  {2}' -f $row.Status, $row.Mod.folder, $row.Mod.version)
            }
            Write-Host ('{0} addons, {1:N1} MiB to download into {2}' -f $pending.Count, ($total / 1MB), $root.FullName)
        } elseif ($blocked.Count) { Write-Warning 'Resolve the folder conflicts and check again.' }
        else { Write-Host "$label are up to date. You can start Arma Reforger." -ForegroundColor Green }

        Assert-GCFilesAvailable $pending
        if (Confirm-GCModUpdate -Plan $report -HasUpdates ($pending.Count -gt 0) -Action $action) {
            Install-GCModBatch -Rows $pending -Client $client -Workers $ParallelDownloads -Lanes $MaxConnections
            $report = @(Get-GCModPlan $root.FullName (Get-GCModCatalog $client))
            $plan = @(Get-GCPackPlan $report $pack)
            Show-GCReleaseStatus $report $plan
            if ($plan | Where-Object Status -ne 'current') { Write-Warning 'Some addons still need attention. Check the folder and run again.' }
            else { Write-Host "$label are up to date. You can start Arma Reforger." -ForegroundColor Green }
        }
    } finally { $client.Dispose() }
}

if ($MyInvocation.InvocationName -ne '.') {
    try { Start-GCModUpdater }
    catch { Write-Host $_.Exception.Message -ForegroundColor Red }
    [void](Read-Host 'Press Enter to close')
}
