# Run once in elevated, 64-bit Windows PowerShell on the IIS host.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9 _-]+$')][string]$SiteName,
    [Parameter(Mandatory)][uri]$PublicOrigin,
    [string]$Checkout,
    [string]$ManagedStorage,
    [switch]$Unattended
)
$ErrorActionPreference = 'Stop'
if ($PublicOrigin.Scheme -ne 'https' -or $PublicOrigin.AbsolutePath -ne '/') { throw 'Supply the HTTPS site origin.' }
Add-Type -Path "$env:windir\System32\inetsrv\Microsoft.Web.Administration.dll"
$iis = New-Object Microsoft.Web.Administration.ServerManager
try {
    $site = $iis.Sites[$SiteName]
    if (!$site) { throw "Unknown IIS site: $SiteName" }
    $app = $site.Applications['/']
    $pool = $iis.ApplicationPools[$app.ApplicationPoolName]
    $users = @($iis.Sites | ForEach-Object { $_.Applications } | Where-Object ApplicationPoolName -eq $pool.Name)
    if ($users.Count -ne 1) { throw 'Use a dedicated application pool for this site.' }
    $path = [Environment]::ExpandEnvironmentVariables($app.VirtualDirectories['/'].PhysicalPath)
    if (!(Test-Path -LiteralPath (Join-Path $path 'GC.Web.dll'))) { throw 'Point the IIS site at the published GC website first.' }

    $source = "GC Website Update - $SiteName"
    $dir = Join-Path $env:ProgramFiles "GC Website Updates\$SiteName"
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Update-IisWebsite.ps1') -Destination $dir -Force
    $state = @{ Site = $SiteName; Origin = $PublicOrigin.GetLeftPart('Authority') }
    if ($Checkout) {
        $Checkout = (Resolve-Path -LiteralPath $Checkout).Path
        if ($path -notin @("$Checkout\artifacts\iis\blue","$Checkout\artifacts\iis\green")) {
            throw 'Publish a checkout slot before registering automatic deployment.'
        }
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Checkout-Iis.ps1') -Destination $dir -Force
        $state.Checkout = $Checkout
        $state.Pool = $pool.Name
    }
    $workerTask = "GC Website Worker - $SiteName"
    $currentUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $workerRegistration = Get-ScheduledTask -TaskName $workerTask -ErrorAction SilentlyContinue
    $updaterRegistration = Get-ScheduledTask -TaskName $source -ErrorAction SilentlyContinue
    if ($ManagedStorage) {
        $state.Storage = (Resolve-Path -LiteralPath $ManagedStorage).Path
        $state.Archive = $env:Ingest__ArchivePath
        foreach ($scriptName in 'Update-ManagedCheckout.ps1','Start-ManagedWorker.ps1') {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot $scriptName) -Destination $dir -Force
        }
        $needsRegistration = !$workerRegistration -or !$updaterRegistration -or
            $workerRegistration.Principal.UserId -ne $currentUser -or $updaterRegistration.Principal.UserId -ne $currentUser -or
            $updaterRegistration.Actions.Arguments -notlike '*Update-ManagedCheckout.ps1*'
        if ($needsRegistration) {
            if ($Unattended) { throw 'Managed release task enrollment is missing.' }
            $credential = Get-Credential -UserName $currentUser -Message 'Authorize unattended GC releases and the worker under the managed database owner account.'
            if (!$credential -or $credential.UserName -ne $currentUser) { throw 'Enrollment requires the Windows account that initialized the managed database.' }
        }
    }
    $state | ConvertTo-Json | Set-Content (Join-Path $dir 'site.json')
    if (![Diagnostics.EventLog]::SourceExists($source)) { New-EventLog -LogName Application -Source $source }

    $variables = $pool.GetCollection('environmentVariables')
    function Set-PoolVariable($name, $value) {
        $entry = $variables | Where-Object { $_['name'] -eq $name }
        if ($entry) {
            $entry['value'] = $value
            return
        }
        $entry = $variables.CreateElement('add')
        $entry['name'] = $name
        $entry['value'] = $value
        $null = $variables.Add($entry)
    }
    $private = Join-Path $path 'appsettings.Local.json'
    if ((Test-Path -LiteralPath $private) -and !($variables | Where-Object { $_['name'] -eq 'GC_WEB_CONFIG_PATH' })) {
        Set-PoolVariable 'GC_WEB_CONFIG_PATH' $private
    }
    Set-PoolVariable 'GC_IIS_UPDATE_EVENT' $source

    $subscription = "<QueryList><Query><Select Path='Application'>*[System[Provider[@Name='$source'] and EventID=100]]</Select></Query></QueryList>"
    # The class metadata includes the MSFT_TaskTrigger base type required by Register-ScheduledTask.
    $eventClass = Get-CimClass -Namespace Root/Microsoft/Windows/TaskScheduler -ClassName MSFT_TaskEventTrigger
    $trigger = New-CimInstance -ClientOnly -CimClass $eventClass -Property @{ Enabled = $true; Subscription = $subscription }
    $script = Join-Path $dir 'Update-IisWebsite.ps1'
    $action = New-ScheduledTaskAction -Execute "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$script`""
    $settings = New-ScheduledTaskSettingsSet -MultipleInstances Queue -ExecutionTimeLimit (New-TimeSpan -Minutes 15)
    if ($ManagedStorage) {
        $statePath = Join-Path $dir 'site.json'
        if ($needsRegistration) {
            $shell = "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe"
            $workerAction = New-ScheduledTaskAction -Execute $shell -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$dir\Start-ManagedWorker.ps1`" -StatePath `"$statePath`""
            $workerSettings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
            $taskLogin = @{ User=$currentUser; Password=$credential.GetNetworkCredential().Password }
            Register-ScheduledTask -TaskName $workerTask -Action $workerAction -Settings $workerSettings @taskLogin -RunLevel Limited -Force | Out-Null
            $deployAction = New-ScheduledTaskAction -Execute $shell -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$dir\Update-ManagedCheckout.ps1`" -StatePath `"$statePath`""
            Register-ScheduledTask -TaskName $source -Action $deployAction -Trigger $trigger -Settings $settings @taskLogin -RunLevel Highest -Force | Out-Null
        }
        Start-ScheduledTask -TaskName $workerTask
    } else {
        Register-ScheduledTask -TaskName $source -Action $action -Trigger $trigger -Settings $settings -User SYSTEM -RunLevel Highest -Force | Out-Null
    }
    $iis.CommitChanges()
    if (!$Unattended) { Start-ScheduledTask -TaskName $source }
} finally { $iis.Dispose() }
