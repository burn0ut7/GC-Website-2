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

Add-Type -AssemblyName System.Net.Http

function Get-GCResponse($Client, $Path) {
    # Wait if the server is busy. Never run parallel downloads or follow redirects.
    for ($attempt = 0; $attempt -lt 12; $attempt++) {
        $response = $Client.GetAsync($Path, [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        if ($response.StatusCode -eq 200) { return $response }
        $status = [int]$response.StatusCode
        $retry = $response.Headers.RetryAfter.Delta.TotalSeconds
        $response.Dispose()
        if ($status -ne 429) { throw "Server returned HTTP $status. Run the updater again to refresh the list." }
        Write-Host 'Server busy. Waiting for a download slot...'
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

function Get-GCModPlan($Folder, $Mods) {
    $root = [IO.DirectoryInfo]::new($Folder)
    if (!$root.Exists -or ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Choose a real addons folder.' }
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

function Install-GCMod($Row, $Client) {
    $mod = $Row.Mod
    Assert-GCPackage $mod
    $dir = [IO.DirectoryInfo]::new($Row.Folder)
    if ($Row.Status -notin 'missing','repair','update' -or $dir.Name -notmatch ('_' + $mod.id + '\z') -or
        ($dir.Parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Check your addons folder again.' }
    # Recheck the target before writing. Never follow links or merge duplicate IDs.
    $check = Get-GCModPlan $dir.Parent.FullName @($mod)
    if ($check.Folder -ne $dir.FullName -or $check.Status -ne $Row.Status) { throw 'The local addon changed. Check again.' }
    $response = Get-GCResponse $Client ('/server-mods/install/' + $mod.key + '?offset=0')
    try {
        $total = [long]($mod.files | Measure-Object -Property size -Sum).Sum
        $headers = $response.Content.Headers
        if ($headers.ContentType.MediaType -ne 'application/octet-stream' -or
            ($null -ne $headers.ContentLength -and $headers.ContentLength -ne $total)) { throw 'Unexpected server response.' }
        $stream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        if ($stream.CanTimeout) { $stream.ReadTimeout = 60000 }
        if (!$dir.Exists) { $dir.Create() }
        $marker = [IO.Path]::Combine($dir.FullName, 'gc-addon-update.pending')
        $lock = [IO.File]::Open($marker, 'OpenOrCreate', 'Write', 'None')
        try {
            if ($lock.Length) { throw 'Unexpected update marker in the addon folder.' }
            $buffer = [byte[]]::new(262144)
            $received = 0L
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $next = 500
            foreach ($part in $mod.files) {
                $target = [IO.Path]::Combine($dir.FullName, $part.name)
                $temp = [IO.Path]::Combine($dir.FullName, [IO.Path]::GetRandomFileName())
                $output = [IO.File]::Open($temp, 'CreateNew', 'Write', 'None')
                try {
                    # Commit one complete file at a time. No ZIP or backup mod folder.
                    try {
                        $remaining = [long]$part.size
                        while ($remaining -gt 0) {
                            $count = $stream.Read($buffer, 0, [int][Math]::Min([long]$buffer.Length, $remaining))
                            if (!$count) { throw 'Download interrupted. Run Update all again before playing.' }
                            $output.Write($buffer, 0, $count)
                            $remaining -= $count
                            $received += $count
                            if ($timer.ElapsedMilliseconds -ge $next) {
                                $speed = $received / 1MB / $timer.Elapsed.TotalSeconds
                                Write-Progress -Activity $mod.folder -Status ('{0:N1} MiB/s' -f $speed) -PercentComplete (100 * $received / $total)
                                $next = $timer.ElapsedMilliseconds + 500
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
    } finally {
        $response.Dispose()
        Write-Progress -Activity $mod.folder -Completed
    }
}

function Start-GCModUpdater {
    $ErrorActionPreference = 'Stop'
    Write-Host 'Global Conflicts - Arma Reforger addon updater' -ForegroundColor Cyan
    Write-Host 'Close Arma Reforger before updating. No files will be changed until you confirm.'
    $default = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'My Games\ArmaReforger\addons'
    Write-Host "Default folder: $default"
    $folder = (Read-Host 'Press Enter for this folder, or paste your custom addons folder path').Trim().Trim('"')
    if (!$folder) { $folder = $default }
    $root = [IO.DirectoryInfo]::new($folder)
    if (!$root.Exists -or $root.Name -match '(^saves$|_[a-f0-9]{16}$)' -or
        ($root.Name -ne 'addons' -and !($root.GetDirectories().Name -match '_[a-f0-9]{16}$') -and $root.GetFileSystemInfos().Length)) {
        throw 'Choose your addons folder or an empty custom folder.'
    }

    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $client.BaseAddress = [Uri]'https://new.globalconflicts.net/'
    try {
        Write-Host 'Checking versions...'
        $mods = @(Get-GCModCatalog $client)
        $plan = @(Get-GCModPlan $root.FullName $mods)
        $pending = @($plan | Where-Object Status -in 'missing','update','repair')
        $blocked = @($plan | Where-Object Status -eq 'conflict')
        foreach ($row in $blocked) { Write-Warning ("Skipped conflicting folder for " + $row.Mod.folder) }
        if ($pending.Count) {
            $total = 0L
            foreach ($row in $pending) {
                $total += ($row.Mod.files | Measure-Object -Property size -Sum).Sum
                Write-Host ('{0}  {1}  {2}' -f $row.Status, $row.Mod.folder, $row.Mod.version)
            }
            Write-Host ('{0} addons, {1:N1} MiB to download into {2}' -f $pending.Count, ($total / 1MB), $root.FullName)
            if ((Read-Host 'Update all now? [y/N]') -ne 'y') { return }
            $i = 0
            foreach ($row in $pending) {
                if (Get-Process -Name ArmaReforger,ArmaReforgerSteam -ErrorAction SilentlyContinue) {
                    throw 'Close Arma Reforger and run the updater again.'
                }
                Write-Host ('[{0}/{1}] {2}' -f (++$i), $pending.Count, $row.Mod.folder)
                Install-GCMod $row $client
            }
            $plan = @(Get-GCModPlan $root.FullName (Get-GCModCatalog $client))
        }
        if ($plan | Where-Object Status -ne 'current') { Write-Warning 'Some addons still need attention. Check the folder and run again.' }
        else { Write-Host 'All server addons are up to date. You can start Arma Reforger.' -ForegroundColor Green }
    } finally { $client.Dispose() }
}

if ($MyInvocation.InvocationName -ne '.') {
    try { Start-GCModUpdater }
    catch { Write-Host $_.Exception.Message -ForegroundColor Red }
    [void](Read-Host 'Press Enter to close')
}
