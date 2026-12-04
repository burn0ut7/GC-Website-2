# Run from the website checkout after fetching origin/main. The active IIS slot is untouched here.
$ErrorActionPreference = 'Stop'
if ((git symbolic-ref --quiet --short HEAD) -ne 'main') { throw 'Run recovery from the main branch.' }
$revision = git rev-parse --verify FETCH_HEAD
if ($LASTEXITCODE -or $revision -notmatch '^[0-9a-f]{40}$') { throw 'Fetch origin/main before recovery.' }
git merge-base --is-ancestor HEAD $revision
if ($LASTEXITCODE) { throw 'Checkout cannot fast-forward. Local files were preserved.' }
$changes = @(git status --porcelain --untracked-files=no)
if ($LASTEXITCODE -or @($changes | Where-Object { $_ -cne ' M appsettings.json' }).Count) {
    throw 'Other tracked edits are present. Local files were preserved.'
}

function Read-Settings($json) {
    try { $settings = $json | ConvertFrom-Json -ErrorAction Stop } catch { throw 'Invalid settings JSON. Local files were preserved.' }
    if ($settings -isnot [pscustomobject]) { throw 'Expected a settings object.' }
    return $settings
}
function Comparable($value) { ConvertTo-Json -InputObject $value -Compress -Depth 100 }

if ($changes.Count) {
    $defaultFile = (Get-Item -LiteralPath 'appsettings.json').FullName
    $privateFile = Join-Path (Get-Location).Path 'appsettings.Local.json'
    git check-ignore -q -- appsettings.Local.json
    if ($LASTEXITCODE) { throw 'Private settings must be ignored by Git.' }
    $original = git show HEAD:appsettings.json
    if ($LASTEXITCODE) { throw 'Could not read original settings.' }
    $base = Read-Settings ($original -join [Environment]::NewLine)
    $edited = Read-Settings ([IO.File]::ReadAllText($defaultFile))
    $sourcePrivate = $privateFile
    if (![IO.File]::Exists($privateFile)) { $sourcePrivate = Join-Path (Get-Location).Path 'artifacts\web\appsettings.Local.json' }
    $local = if ([IO.File]::Exists($sourcePrivate)) { Read-Settings ([IO.File]::ReadAllText($sourcePrivate)) } else { [pscustomobject]@{} }
    foreach ($name in @(($base.PSObject.Properties.Name + $edited.PSObject.Properties.Name) | Sort-Object -Unique)) {
        if ((Comparable $base.$name) -ceq (Comparable $edited.$name)) { continue }
        if ($name -notin 'Patreon','Discord','Steam','GameControl' -or $edited.$name -isnot [pscustomobject]) {
            throw "Unexpected edit to $name. Local files were preserved."
        }
        if (!$local.$name) { $local | Add-Member -Force NoteProperty $name ([pscustomobject]@{}) }
        foreach ($field in $edited.$name.PSObject.Properties) {
            $key = $field.Name
            if ((Comparable $base.$name.$key) -ceq (Comparable $field.Value)) { continue }
            if ([string]::IsNullOrWhiteSpace([string]$local.$name.$key)) {
                $local.$name | Add-Member -Force NoteProperty $key $field.Value
            }
        }
    }
    # Keep exact originals in the Git metadata directory, outside published content and Git's index.
    $gitDir = git rev-parse --absolute-git-dir
    if ($LASTEXITCODE) { throw 'Cannot locate the Git metadata directory.' }
    $backup = New-Item -Type Directory -Path (Join-Path $gitDir ('gc-settings-backup-' + [guid]::NewGuid().ToString('N')))
    $acl = Get-Acl -LiteralPath $backup.FullName
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @([Security.Principal.WindowsIdentity]::GetCurrent().User.Value, 'S-1-5-32-544', 'S-1-5-18') | Sort-Object -Unique) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    Set-Acl -LiteralPath $backup.FullName -AclObject $acl
    Copy-Item -LiteralPath $defaultFile -Destination $backup.FullName
    $tempFile = Join-Path $backup.FullName 'merged.tmp'
    [IO.File]::WriteAllText($tempFile, ($local | ConvertTo-Json -Depth 100))
    if ([IO.File]::Exists($privateFile)) {
        [IO.File]::Replace($tempFile, $privateFile, (Join-Path $backup.FullName 'appsettings.Local.json'))
    } else {
        [IO.File]::Move($tempFile, $privateFile)
    }
    git restore --worktree -- appsettings.json
    if ($LASTEXITCODE) { throw 'Could not restore tracked defaults. Private settings and backups were retained.' }
    Write-Host "Migrated provider settings. Original files preserved in $($backup.FullName)."
}
git merge --ff-only --no-overwrite-ignore $revision
if ($LASTEXITCODE) { throw 'Git could not fast-forward the checkout.' }
