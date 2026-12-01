# Run once in elevated, 64-bit Windows PowerShell on the IIS host.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9 _-]+$')][string]$SiteName,
    [Parameter(Mandatory)][uri]$PublicOrigin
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
    @{ Site = $SiteName; Origin = $PublicOrigin.GetLeftPart('Authority') } | ConvertTo-Json | Set-Content (Join-Path $dir 'site.json')
    if (![Diagnostics.EventLog]::SourceExists($source)) { New-EventLog -LogName Application -Source $source }

    $variables = $pool.GetCollection('environmentVariables')
    function Set-PoolVariable($name, $value) {
        $entry = $variables | Where-Object { $_['name'] -eq $name }
        if (!$entry) { $entry = $variables.CreateElement('add'); $entry['name'] = $name; $variables.Add($entry) }
        $entry['value'] = $value
    }
    $private = Join-Path $path 'appsettings.Local.json'
    if ((Test-Path -LiteralPath $private) -and !($variables | Where-Object { $_['name'] -eq 'GC_WEB_CONFIG_PATH' })) {
        Set-PoolVariable 'GC_WEB_CONFIG_PATH' $private
    }
    Set-PoolVariable 'GC_IIS_UPDATE_EVENT' $source

    $subscription = "<QueryList><Query><Select Path='Application'>*[System[Provider[@Name='$source'] and EventID=100]]</Select></Query></QueryList>"
    $trigger = New-CimInstance -ClientOnly -Namespace Root/Microsoft/Windows/TaskScheduler -ClassName MSFT_TaskEventTrigger -Property @{ Enabled = $true; Subscription = $subscription }
    $script = Join-Path $dir 'Update-IisWebsite.ps1'
    $action = New-ScheduledTaskAction -Execute "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$script`""
    $settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 15)
    Register-ScheduledTask -TaskName $source -Action $action -Trigger $trigger -Settings $settings -User SYSTEM -RunLevel Highest -Force | Out-Null
    $iis.CommitChanges()
    Start-ScheduledTask -TaskName $source
} finally { $iis.Dispose() }
