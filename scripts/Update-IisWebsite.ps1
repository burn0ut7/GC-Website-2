# Runs outside the app pool. The installer places this script and site.json
# under Program Files so the website's read-only identity cannot modify them.
param([switch]$OperatorRefresh, [switch]$RestartOnly)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$site = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'site.json') -Raw | ConvertFrom-Json
Add-Type -Path "$env:windir\System32\inetsrv\Microsoft.Web.Administration.dll"

function Write-DeploymentStep($id, $message) {
    Write-EventLog -LogName Application -Source "GC Website Update - $($site.Site)" -EntryType Information -EventId $id -Message $message
}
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
        Write-DeploymentStep 105 $change.Sha
        Remove-Item -LiteralPath $pending
        throw 'Website readiness check failed. Restored the previous IIS path.'
    }
    if ((Get-SitePath) -eq $change.Next) { Write-DeploymentStep 104 $change.Sha }
    Remove-Item -LiteralPath $pending
}

try {
    if ($site.Checkout) {
        . (Join-Path $PSScriptRoot 'Checkout-Iis.ps1')
        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        while (!$lock) {
            try { $lock = [IO.File]::Open((Join-Path $site.Checkout '.local\iis-launch.lock'),'Open','Write','None') }
            catch [IO.IOException] {
                if (($_.Exception.HResult -band 0xffff) -ne 32 -or [DateTime]::UtcNow -ge $deadline) { throw }
                Start-Sleep -Seconds 2
            }
        }
        $target = Get-CheckoutIisSite $site.Checkout
        if (!$target -or $target.Name -ne $site.Site -or $target.Pool -ne $site.Pool) { throw 'Checkout IIS site or application pool changed.' }
    }
    if ($RestartOnly) {
        $manager = New-Object Microsoft.Web.Administration.ServerManager
        try {
            $app = $manager.Sites[$site.Site].Applications['/']
            $pool = $manager.ApplicationPools[$app.ApplicationPoolName]
            $users = @($manager.Sites | ForEach-Object { $_.Applications } | Where-Object ApplicationPoolName -eq $pool.Name)
            if (!$pool -or $pool.Name -ne $site.Pool -or $users.Count -ne 1) { throw 'Dedicated website pool changed.' }
            $null = $pool.Recycle()
        } finally { $manager.Dispose() }
        return
    }
    if ($site.DatabaseTask) {
        $databaseTask = Get-ScheduledTask -TaskName $site.DatabaseTask
        $before = ($databaseTask | Get-ScheduledTaskInfo).LastRunTime
        $alreadyRunning = $databaseTask.State -eq 'Running'
        if (!$alreadyRunning) { $databaseTask | Start-ScheduledTask }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        do {
            Start-Sleep -Milliseconds 250
            $task = Get-ScheduledTask -TaskName $site.DatabaseTask
            $info = Get-ScheduledTaskInfo -TaskName $site.DatabaseTask
            if (($alreadyRunning -or $info.LastRunTime -ne $before) -and $task.State -eq 'Ready') {
                if ($info.LastTaskResult -ne 0) { throw 'Managed PostgreSQL recovery failed before switching the website.' }
                break
            }
            if ($timer.Elapsed.TotalSeconds -ge 25) { throw 'Managed PostgreSQL recovery timed out before switching the website.' }
        } while ($true)
    }
    Write-DeploymentStep 102 "Checking release"
    if (Test-Path -LiteralPath $pending) { Complete-Switch }
    $current = Get-SitePath
    $api = 'https://api.github.com/repos/burn0ut7/GC-Website-2'
    $sha = (Invoke-RestMethod "$api/git/ref/heads/main?check=$([DateTime]::UtcNow.Ticks)" -TimeoutSec 5).object.sha
    if ($sha -notmatch '^[0-9a-f]{40}$') { throw 'Invalid GitHub commit.' }
    $installed = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $current 'GC.Web.dll')).ProductVersion
    if ($installed -like "*+$sha") { Write-DeploymentStep 106 $sha; return }
    if (!$OperatorRefresh -and (Test-Path -LiteralPath $failed) -and (Get-Content -LiteralPath $failed) -eq $sha) { Write-DeploymentStep 108 $sha; return }

    # A push can start the website before the matching package finishes building.
    for ($attempt = 0; $attempt -lt 10; $attempt++) {
        try {
            $release = Invoke-RestMethod "$api/releases/tags/web-$sha" -TimeoutSec 10
            break
        } catch {
            if ($site.Checkout -and $_.Exception.Response.StatusCode -eq 404) { Write-DeploymentStep 109 $sha; return }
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
    if ($site.Checkout) {
        $slots = Join-Path $site.Checkout 'artifacts\iis'
        if ($current -notin @("$slots\blue","$slots\green")) { throw 'The active site is outside the enrolled deployment slots.' }
        $target.Path = $current
        $privateSettings = Join-Path $current 'App_Data\launcher.json'
        if (!(Test-Path -LiteralPath $privateSettings -PathType Leaf)) { throw 'Active checkout settings missing.' }
        $next = New-CheckoutSlot $target $site.Checkout
    }
    Expand-Archive -LiteralPath $zip -DestinationPath $next
    Remove-Item -LiteralPath $zip
    $candidate = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $next 'GC.Web.dll')).ProductVersion
    if ($candidate -notlike "*+$sha" -or !(Test-Path -LiteralPath (Join-Path $next 'web.config'))) { throw 'Invalid website package.' }
    if ($site.Checkout) {
        Grant-WebsiteFolderAccess $next $target.Identity ReadAndExecute
        $private = New-CheckoutPrivateFolder $next $target.Identity
        $settingsPath = Join-Path $private 'launcher.json'
        Copy-Item -LiteralPath $privateSettings -Destination $settingsPath
        Set-CheckoutConfigPath $next $settingsPath
    }
    @{ Previous = $current; Next = $next; Sha = $sha } | ConvertTo-Json | Set-Content "$pending.tmp"
    Move-Item -LiteralPath "$pending.tmp" -Destination $pending
    Write-DeploymentStep 103 $sha
    Switch-SitePath $current $next
    Complete-Switch
} catch {
    Write-EventLog -LogName Application -Source "GC Website Update - $($site.Site)" -EntryType Error -EventId 101 -Message $_.Exception.Message
    exit 1
} finally { if ($lock) { $lock.Dispose() } }
