# Runs outside the app pool. The installer places this script and site.json
# under Program Files so the website's read-only identity cannot modify them.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$site = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'site.json') -Raw | ConvertFrom-Json
Add-Type -Path "$env:windir\System32\inetsrv\Microsoft.Web.Administration.dll"

function Get-SitePath {
    $manager = New-Object Microsoft.Web.Administration.ServerManager
    try {
        [Environment]::ExpandEnvironmentVariables($manager.Sites[$site.Site].Applications['/'].VirtualDirectories['/'].PhysicalPath)
    } finally { $manager.Dispose() }
}
function Switch-SitePath($expected, $replacement) {
    $manager = New-Object Microsoft.Web.Administration.ServerManager
    try {
        $root = $manager.Sites[$site.Site].Applications['/'].VirtualDirectories['/']
        if ([Environment]::ExpandEnvironmentVariables($root.PhysicalPath) -ne $expected) { throw 'The site path changed during deployment.' }
        $root.PhysicalPath = $replacement
        $manager.CommitChanges()
    } finally { $manager.Dispose() }
}
function Confirm-Release($sha) {
    for ($attempt = 0; $attempt -lt 12; $attempt++) {
        try {
            $health = Invoke-RestMethod "$($site.Origin)/api/health?release=$sha" -TimeoutSec 3
            if ($health.version -like "*+$sha") {
                $ready = Invoke-RestMethod "$($site.Origin)/api/ready" -TimeoutSec 3
                if ($ready.status -eq 'ready') { return $true }
            }
        } catch { }
        Start-Sleep -Seconds 2
    }
    return $false
}

$pending = Join-Path $PSScriptRoot 'pending.json'
$failed = Join-Path $PSScriptRoot 'failed-version.txt'
function Complete-Switch {
    $change = Get-Content -LiteralPath $pending -Raw | ConvertFrom-Json
    if ((Get-SitePath) -eq $change.Next -and !(Confirm-Release $change.Sha)) {
        Set-Content -LiteralPath $failed -Value $change.Sha
        Switch-SitePath $change.Next $change.Previous
        Remove-Item -LiteralPath $pending
        throw 'Website readiness check failed. Restored the previous IIS path.'
    }
    Remove-Item -LiteralPath $pending
}

try {
    if (Test-Path -LiteralPath $pending) { Complete-Switch }
    $current = Get-SitePath
    $api = 'https://api.github.com/repos/burn0ut7/GC-Website-2'
    $sha = (Invoke-RestMethod "$api/git/ref/heads/main" -TimeoutSec 5).object.sha
    if ($sha -notmatch '^[0-9a-f]{40}$') { throw 'Invalid GitHub commit.' }
    $installed = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $current 'GC.Web.dll')).ProductVersion
    if ($installed -like "*+$sha") { return }
    if ((Test-Path -LiteralPath $failed) -and (Get-Content -LiteralPath $failed) -eq $sha) { return }

    # A push can start the website before the matching package finishes building.
    for ($attempt = 0; $attempt -lt 10; $attempt++) {
        try {
            $release = Invoke-RestMethod "$api/releases/tags/web-$sha" -TimeoutSec 10
            break
        } catch {
            if ($_.Exception.Response.StatusCode -ne 404 -or $attempt -eq 9) { throw }
            Start-Sleep -Seconds 30
        }
    }
    $asset = $release.assets | Where-Object name -eq 'website.zip'
    if ($asset.digest -notmatch '^sha256:[a-f0-9]{64}$') { throw 'Missing package checksum.' }
    $zip = Join-Path $PSScriptRoot 'download.zip'
    Invoke-WebRequest -UseBasicParsing $asset.browser_download_url -OutFile $zip -TimeoutSec 180
    if ("sha256:$((Get-FileHash $zip).Hash)" -ne $asset.digest) { throw 'Package checksum mismatch.' }
    $next = Join-Path $PSScriptRoot "$sha-$([Guid]::NewGuid().ToString('N').Substring(0,8))"
    Expand-Archive -LiteralPath $zip -DestinationPath $next
    Remove-Item -LiteralPath $zip
    $candidate = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $next 'GC.Web.dll')).ProductVersion
    if ($candidate -notlike "*+$sha" -or !(Test-Path -LiteralPath (Join-Path $next 'web.config'))) { throw 'Invalid website package.' }
    @{ Previous = $current; Next = $next; Sha = $sha } | ConvertTo-Json | Set-Content "$pending.tmp"
    Move-Item -LiteralPath "$pending.tmp" -Destination $pending
    Switch-SitePath $current $next
    Complete-Switch
} catch {
    Write-EventLog -LogName Application -Source "GC Website Update - $($site.Site)" -EntryType Error -EventId 101 -Message $_.Exception.Message
    exit 1
}
