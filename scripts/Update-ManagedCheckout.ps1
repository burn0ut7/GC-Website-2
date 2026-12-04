# Installed outside the checkout. The event signals an update without supplying commands or paths.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$site = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'site.json') -Raw | ConvertFrom-Json
$source = "GC Website Update - $($site.Site)"
try {
    Set-Location -LiteralPath $site.Checkout
    $env:GC_WEBSITE_DATA = $site.Storage
    $env:GC_POSTGRES_BIN = $site.PostgresBin
    $deadline = [DateTime]::UtcNow.AddMinutes(2)
    while (!$lock) {
        try { $lock = [IO.File]::Open((Join-Path $site.Checkout '.local\iis-launch.lock'),'OpenOrCreate','Write','None') }
        catch [IO.IOException] {
            if (($_.Exception.HResult -band 0xffff) -ne 32 -or [DateTime]::UtcNow -ge $deadline) { throw }
            Start-Sleep -Seconds 2
        }
    }
    . (Join-Path $PSScriptRoot 'Checkout-Iis.ps1')
    $target = Get-CheckoutIisSite $site.Checkout
    if (!$target -or $target.Name -ne $site.Site -or $target.Pool -ne $site.Pool) { throw 'IIS enrollment changed.' }
    $api = 'https://api.github.com/repos/burn0ut7/GC-Website-2'
    $sha = (Invoke-RestMethod "$api/git/ref/heads/main?check=$([DateTime]::UtcNow.Ticks)" -TimeoutSec 15).object.sha
    if ($sha -notmatch '^[0-9a-f]{40}$') { throw 'Invalid release revision.' }
    $release = Invoke-RestMethod "$api/releases/tags/web-$sha" -TimeoutSec 15
    $asset = $release.assets | Where-Object name -eq 'website.zip'
    if ($asset.digest -notmatch '^sha256:[0-9a-f]{64}$') { throw 'Missing package checksum.' }
    $zip = Join-Path $PSScriptRoot 'managed-release.zip'
    Invoke-WebRequest -UseBasicParsing $asset.browser_download_url -OutFile $zip -TimeoutSec 180
    if ("sha256:$((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash)" -ne $asset.digest) { throw 'Package checksum mismatch.' }
    $revision = & (Join-Path $site.Checkout 'scripts\Update-Checkout.ps1') -Production
    if ($revision -ne $sha) { throw 'Main changed during deployment.' }
    Write-EventLog -LogName Application -Source $source -EventId 103 -EntryType Information -Message $sha
    $log = Join-Path $site.Checkout '.local\managed-release.log'
    . (Join-Path $PSScriptRoot 'DatabaseTaskState.ps1')
    $dbSettings = Read-DatabaseTaskState (Join-Path $PSScriptRoot 'update-state')
    & (Join-Path $site.Checkout 'scripts\Launch-Local.ps1') -DatabaseSettings $dbSettings -ReleaseLock $lock -ExpectedSha $sha -ReleasePackage $zip *> $log
    if ($LASTEXITCODE) { throw 'Full checkout launch failed. See .local\managed-release.log.' }
    Write-EventLog -LogName Application -Source $source -EventId 112 -EntryType Information -Message $sha
} catch {
    Write-EventLog -LogName Application -Source $source -EventId 101 -EntryType Error -Message $_.Exception.Message
    exit 1
} finally {
    if ($zip -and (Test-Path -LiteralPath $zip)) { Remove-Item -LiteralPath $zip }
    if ($lock) { $lock.Dispose() }
}
