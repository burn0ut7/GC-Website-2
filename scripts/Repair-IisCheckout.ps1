# Run from the checkout after fetching main. Never open either operator settings file.
$ErrorActionPreference = 'Stop'
if ((git symbolic-ref --quiet --short HEAD) -ne 'main') { throw 'Run recovery from the main branch.' }
$current = git rev-parse --verify HEAD
$target = git rev-parse --verify 'FETCH_HEAD^{commit}'
if ($LASTEXITCODE) { throw 'Fetch origin/main before recovery.' }
git merge-base --is-ancestor $current $target
if ($LASTEXITCODE) { throw 'Checkout cannot fast-forward.' }
$settings = @('appsettings.json', 'appsettings.Local.json')
$tracked = @(git ls-tree --name-only $target -- @settings)
if ($LASTEXITCODE -or $tracked.Count) { throw 'The incoming revision must leave operator settings untracked.' }
$changes = @(git status --porcelain)
if ($LASTEXITCODE -or @($changes | Where-Object { $_ -cne ' M appsettings.json' }).Count) { throw 'Checkout has other local changes.' }
$legacy = git ls-tree --name-only HEAD -- appsettings.json
if ($LASTEXITCODE) { throw 'Cannot inspect the checkout.' }
if (!$legacy) {
    git -c maintenance.auto=false merge --ff-only --no-overwrite-ignore $target | Out-Host
    if ($LASTEXITCODE) { throw 'Could not fast-forward this checkout.' }
    return
}

# Make both sides of Git's two-tree checkout omit the legacy file. Only its
# index entry changes. Git still checks for collisions on all other paths.
git rm --cached --quiet -- appsettings.json
if ($LASTEXITCODE) { throw 'Could not release the legacy settings index entry.' }
try {
    $base = git write-tree
    if ($LASTEXITCODE) { throw 'Could not prepare the checkout.' }
    git read-tree -u -m $base $target
    if ($LASTEXITCODE) { throw 'Could not update checkout files.' }
} catch {
    git restore --source=$current --staged -- appsettings.json
    throw
}
git update-ref -m 'fast-forward website checkout' HEAD $target $current
if ($LASTEXITCODE) { throw 'Checkout files updated but branch moved concurrently. Inspect git status before retrying.' }
