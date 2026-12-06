# Run once in elevated, 64-bit Windows PowerShell on the IIS host.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9 _-]+$')][string]$SiteName,
    [Parameter(Mandatory)][uri]$PublicOrigin,
    [string]$Checkout,
    [string]$ManagedRoot, [string]$ManagedBin, [int]$ManagedPort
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
    $state = @{ Site = $SiteName; Pool = $pool.Name; Origin = $PublicOrigin.GetLeftPart('Authority') }
    if ($Checkout) {
        $Checkout = (Resolve-Path -LiteralPath $Checkout).Path
        if ($path -notin @("$Checkout\artifacts\iis\blue","$Checkout\artifacts\iis\green")) {
            throw 'Publish a checkout slot before registering manual updates.'
        }
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Checkout-Iis.ps1') -Destination $dir -Force
        $state.Checkout = $Checkout
        $state.Pool = $pool.Name
    }
    if ($ManagedRoot) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ManagedPostgresLog.ps1') -Destination $dir -Force
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'PostgresMapping.cs') -Destination $dir -Force
        $helper = Join-Path $dir 'Recover-ManagedPostgres.ps1'
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Recover-ManagedPostgres.ps1') -Destination $helper -Force
        $taskName = "GC Website Database - $SiteName"
        $owner = [Security.Principal.WindowsIdentity]::GetCurrent().Name
        # Match the elevated launcher that provisioned this cluster. pg_ctl
        # creates the restricted database process for Windows.
        $identity = New-ScheduledTaskPrincipal -UserId $owner -LogonType S4U -RunLevel Highest
        $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -Bin "{1}" -DataRoot "{2}" -Port {3}' -f $helper,$ManagedBin,$ManagedRoot,$ManagedPort
        $repair = New-ScheduledTaskAction -Execute "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument $arguments
        $boot = New-ScheduledTaskTrigger -AtStartup
        $watch = New-ScheduledTaskTrigger -Once -At ((Get-Date).AddMinutes(2)) -RepetitionInterval (New-TimeSpan -Minutes 2)
        $databaseSettings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 10)
        Register-ScheduledTask -TaskName $taskName -Action $repair -Trigger @($boot, $watch) -Principal $identity -Settings $databaseSettings -Force | Out-Null
        $state.DatabaseTask = $taskName
        $state.Storage = (Resolve-Path -LiteralPath $ManagedRoot).Path
        $state.PostgresBin = $ManagedBin
        $state.Archive = $env:Ingest__ArchivePath
        if ($Checkout) {
            $taskHelper = Join-Path $PSScriptRoot 'DatabaseTaskState.ps1'
            . $taskHelper
            $dbSettings = Import-Clixml (Join-Path $ManagedRoot 'setup.xml')
            Write-DatabaseTaskState (Join-Path $dir 'update-state') $dbSettings
            Write-DatabaseTaskState (Join-Path $dir 'worker-state') $dbSettings -Worker
            foreach ($scriptName in 'DatabaseTaskState.ps1','Update-ManagedCheckout.ps1','Start-ManagedWorker.ps1') {
                Copy-Item -LiteralPath (Join-Path $PSScriptRoot $scriptName) -Destination $dir -Force
            }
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
    $private = Join-Path $path 'appsettings.json'
    $pin = $variables | Where-Object { $_['name'] -eq 'GC_WEB_CONFIG_PATH' }
    if ($pin -and [IO.Path]::GetFileName($pin['value']) -eq 'appsettings.Local.json') {
        # Keep the original operator directory pinned across versioned IIS releases.
        Set-PoolVariable 'GC_WEB_CONFIG_PATH' (Join-Path (Split-Path $pin['value'] -Parent) 'appsettings.json')
    } elseif (!$pin -and (Test-Path -LiteralPath $private)) {
        Set-PoolVariable 'GC_WEB_CONFIG_PATH' $private
    }
    Set-PoolVariable 'GC_IIS_UPDATE_EVENT' $source

    Set-PoolVariable 'GC_MANUAL_UPDATE_EVENT' '110'

    $subscription = "<QueryList><Query><Select Path='Application'>*[System[Provider[@Name='$source'] and EventID=110]]</Select></Query></QueryList>"
    # The class metadata includes the MSFT_TaskTrigger base type required by Register-ScheduledTask.
    $eventClass = Get-CimClass -Namespace Root/Microsoft/Windows/TaskScheduler -ClassName MSFT_TaskEventTrigger
    $trigger = New-CimInstance -ClientOnly -CimClass $eventClass -Property @{ Enabled = $true; Subscription = $subscription }
    $script = Join-Path $dir 'Update-IisWebsite.ps1'
    $action = New-ScheduledTaskAction -Execute "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$script`" -OperatorRefresh"
    $settings = New-ScheduledTaskSettingsSet -MultipleInstances Queue -ExecutionTimeLimit (New-TimeSpan -Minutes 15)
    if ($ManagedRoot -and $Checkout) {
        $workerName = "GC Website Worker - $SiteName"
        $updater = Get-ScheduledTask -TaskName $source -ErrorAction SilentlyContinue
        $worker = Get-ScheduledTask -TaskName $workerName -ErrorAction SilentlyContinue
        $deployAction = New-ScheduledTaskAction -Execute $action.Execute -Argument ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}\Update-ManagedCheckout.ps1"' -f $dir)
        $workerAction = New-ScheduledTaskAction -Execute $action.Execute -Argument ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}\Start-ManagedWorker.ps1"' -f $dir)
        if ($updater.Actions.Arguments -ne $deployAction.Arguments -or $worker.Actions.Arguments -ne $workerAction.Arguments -or
            $updater.Principal.UserId -ne $owner -or $worker.Principal.UserId -ne $owner -or
            $updater.Principal.LogonType -ne 'S4U' -or $worker.Principal.LogonType -ne 'S4U') {
            $workerIdentity = New-ScheduledTaskPrincipal -UserId $owner -LogonType S4U -RunLevel Limited
            $workerSettings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
            Register-ScheduledTask -TaskName $workerName -Action $workerAction -Settings $workerSettings -Trigger (New-ScheduledTaskTrigger -AtStartup) -Principal $workerIdentity -Force | Out-Null
            Register-ScheduledTask -TaskName $source -Action $deployAction -Trigger $trigger -Settings $settings -Principal $identity -Force | Out-Null
        }
        Set-PoolVariable 'GC_FULL_CHECKOUT_UPDATES' '1'
    } else {
        Set-PoolVariable 'GC_FULL_CHECKOUT_UPDATES' '0'
        Register-ScheduledTask -TaskName $source -Action $action -Trigger $trigger -Settings $settings -User SYSTEM -RunLevel Highest -Force | Out-Null
    }
    $restartSubscription = $subscription.Replace('EventID=110','EventID=111')
    $restartTrigger = New-CimInstance -ClientOnly -CimClass $eventClass -Property @{ Enabled = $true; Subscription = $restartSubscription }
    $restartAction = New-ScheduledTaskAction -Execute $action.Execute -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$script`" -RestartOnly"
    Register-ScheduledTask -TaskName "GC Website Restart - $SiteName" -Action $restartAction -Trigger $restartTrigger -Settings $settings -User SYSTEM -RunLevel Highest -Force | Out-Null
    Set-PoolVariable 'GC_RESTART_EVENT' '111'
    $iis.CommitChanges()
} finally { $iis.Dispose() }
