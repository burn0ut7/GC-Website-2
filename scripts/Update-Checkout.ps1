param([switch]$Production)
# Run from Launch.cmd before loading any scripts that an update could replace.
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath (Split-Path $PSScriptRoot -Parent)
# The production bootstrap performs the update under the IIS deployment lock.
if (!$Production -and (Get-Location).Path -eq 'C:\www\GC-Website-2') { return }
$env:GIT_TERMINAL_PROMPT = '0'
$env:GCM_INTERACTIVE = 'Never'
try {
    if ((git symbolic-ref --quiet --short HEAD 2>$null) -ne 'main') { if ($Production) { throw 'Production requires the main branch.' }; return }
    $current = git rev-parse HEAD
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = (Get-Command git.exe).Source
    $start.Arguments = 'ls-remote --exit-code origin refs/heads/main'
    $start.WorkingDirectory = (Get-Location).Path
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $probe = [Diagnostics.Process]::Start($start)
    try {
        if (!$probe.WaitForExit(15000)) {
            & taskkill.exe /PID $probe.Id /T /F *> $null
            if ($Production) { throw 'The GitHub version check timed out.' }
            Write-Host 'Update check timed out. Starting the installed version.'
            return
        }
        if ($probe.ExitCode -ne 0) { throw 'Remote version unavailable.' }
        $latest = ($probe.StandardOutput.ReadToEnd() -split '\s+')[0]
    } finally { $probe.Dispose() }
    if (!$Production -and $latest -eq $current) { return }
    if ($latest -notmatch '^[0-9a-f]{40}$') { throw 'Invalid remote version.' }
    $changes = @(git status --porcelain)
    if ($LASTEXITCODE) { throw 'Cannot inspect checkout.' }
    if ($changes | Where-Object { $_ -cne ' M appsettings.json' }) { throw 'Checkout has local changes.' }
    if ($latest -eq $current) { return $current }
    # Fast-forwarding preserves local settings and refuses an overlapping upstream edit.
    Write-Host 'Downloading website update...'
    git fetch --no-tags origin refs/heads/main | Out-Host
    if ($LASTEXITCODE) { throw 'Download failed.' }
    git merge --ff-only --no-overwrite-ignore FETCH_HEAD | Out-Host
    if ($LASTEXITCODE) { throw 'Could not fast-forward this checkout.' }
    if ($Production) {
        $fetched = git rev-parse FETCH_HEAD
        if ($fetched -notmatch '^[0-9a-f]{40}$' -or (git rev-parse HEAD) -ne $fetched) { throw 'Checkout differs from GitHub main.' }
        return $fetched
    }
} catch { if ($Production) { throw }; Write-Warning "Starting the installed version. $($_.Exception.Message)" }
