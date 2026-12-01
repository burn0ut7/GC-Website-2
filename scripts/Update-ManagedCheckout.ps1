# Installed in Program Files. Runs under the same Windows identity that owns the
# managed PostgreSQL credentials. The webhook supplies a wake-up signal only.
param([Parameter(Mandatory)][string]$StatePath)
$ErrorActionPreference = 'Stop'
$site = Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
$checkout = $site.Checkout
$source = "GC Website Update - $($site.Site)"
$repo = 'https://api.github.com/repos/burn0ut7/GC-Website-2'
Set-Location -LiteralPath $checkout
$env:GIT_TERMINAL_PROMPT = '0'
$env:GCM_INTERACTIVE = 'Never'
$env:GC_WEBSITE_DATA = $site.Storage
function Invoke-ReleaseGit([string[]]$Arguments) {
    $output = & git.exe @Arguments
    if ($LASTEXITCODE) { throw "Git $($Arguments[0]) failed." }
    return $output
}
try {
    $deadline = [datetime]::UtcNow.AddMinutes(8)
    while (!$lock) {
        try { $lock = [IO.File]::Open((Join-Path $checkout '.local\iis-launch.lock'),'Open','Write','None') }
        catch [IO.IOException] {
            if (($_.Exception.HResult -band 0xffff) -ne 32 -or [datetime]::UtcNow -ge $deadline) { throw }
            Start-Sleep -Seconds 2
        }
    }
    $remote = 'https://github.com/burn0ut7/GC-Website-2.git'
    $ref = Invoke-ReleaseGit @('ls-remote','--exit-code',$remote,'refs/heads/main')
    $sha = ($ref -split '\s+')[0]
    if ($sha -notmatch '^[0-9a-f]{40}$') { throw 'Invalid release revision.' }
    . (Join-Path $PSScriptRoot 'Checkout-Iis.ps1')
    $target = Get-CheckoutIisSite $checkout
    if (!$target -or $target.Name -ne $site.Site -or $target.Pool -ne $site.Pool) { throw 'IIS enrollment has changed.' }
    $installedVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $target.Path 'GC.Web.dll')).ProductVersion
    $live = $null
    try { $live = Invoke-RestMethod "$($site.Origin)/api/health?release=$sha" -TimeoutSec 10 } catch { Write-Warning "The current site is unavailable; continuing recovery." }
    if ($live.workerVerified -and $live.version -like "*+$sha" -and (Invoke-RestMethod "$($site.Origin)/api/ready" -TimeoutSec 10).status -eq 'ready') { return }
    $failure = Join-Path $PSScriptRoot 'managed-failure.txt'
    if ((Test-Path -LiteralPath $failure) -and (Get-Content -LiteralPath $failure) -eq $sha -and
        (Get-Item -LiteralPath $failure).LastWriteTimeUtc -gt [datetime]::UtcNow.AddMinutes(-2)) { return }
    try { $release = Invoke-RestMethod "$repo/releases/tags/web-${sha}?check=$([DateTime]::UtcNow.Ticks)" -TimeoutSec 15 }
    catch { if ($_.Exception.Response.StatusCode -eq 404) { return }; throw }
    if ($release.draft -or $release.tag_name -ne "web-$sha" -or !($release.assets | Where-Object name -eq 'website.zip')) { throw 'The main release is incomplete.' }
    if ((Invoke-ReleaseGit @('symbolic-ref','--short','HEAD')) -ne 'main' -or (Invoke-ReleaseGit @('status','--porcelain'))) { throw 'The deployment checkout must be clean and on main.' }
    Invoke-ReleaseGit @('fetch','--no-tags',$remote,'refs/heads/main')
    if ((Invoke-ReleaseGit @('rev-parse','FETCH_HEAD')) -ne $sha) { return }
    Invoke-ReleaseGit @('merge','--ff-only','--no-overwrite-ignore','FETCH_HEAD')
    if ((Invoke-ReleaseGit @('rev-parse','HEAD')) -ne $sha) { throw 'Checkout revision mismatch.' }
    Write-EventLog -LogName Application -Source $source -EventId 103 -EntryType Information -Message $sha
    # Compare against the installed revision so a retry still takes a pre-migration backup.
    $installed = ($installedVersion -split '\+')[-1]
    if ($installed -notmatch '^[0-9a-f]{40}$' -or (Invoke-ReleaseGit @('diff','--name-only',$installed,$sha,'--','src/GC.Infrastructure/Migrations'))) {
        & "$checkout\scripts\Backup-Database.ps1"
    }
    $log = Join-Path $checkout '.local\managed-release.log'
    & "$checkout\scripts\Launch-Local.ps1" -ReleaseLock $lock -ExpectedSha $sha *> $log
    if ($LASTEXITCODE) { throw 'Checkout release failed. Inspect the deployment log on the IIS host.' }
    if ((Invoke-RestMethod "$($site.Origin)/api/health?release=$sha" -TimeoutSec 10).version -notlike "*+$sha" -or
        (Invoke-RestMethod "$($site.Origin)/api/ready?release=$sha" -TimeoutSec 10).status -ne 'ready') { throw 'Public release verification failed.' }
    if (Test-Path -LiteralPath $failure) { Remove-Item -LiteralPath $failure }
    Write-EventLog -LogName Application -Source $source -EventId 104 -EntryType Information -Message $sha
} catch {
    if ($failure) { Set-Content -LiteralPath $failure -Value $sha }
    Write-EventLog -LogName Application -Source $source -EventId 101 -EntryType Error -Message $_.Exception.Message
    exit 1
} finally { if ($lock) { $lock.Dispose() } }
