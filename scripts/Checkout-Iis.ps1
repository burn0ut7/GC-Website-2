# Checkout-based IIS deployment for the existing public website.
function Get-CheckoutIisSite($checkout) {
    $library = Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll'
    if (!(Test-Path -LiteralPath $library)) { return }
    $admin = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (!$admin.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        return
    }
    Add-Type -Path $library
    $manager = New-Object Microsoft.Web.Administration.ServerManager
    try {
        foreach ($site in $manager.Sites) {
            $binding = $site.Bindings | Where-Object { $_.Protocol -eq 'https' -and $_.Host -eq 'new.globalconflicts.net' -and $_.EndPoint.Port -eq 443 } | Select-Object -First 1
            if (!$binding) { continue }
            $app = $site.Applications['/']
            $path = [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($app.VirtualDirectories['/'].PhysicalPath)).TrimEnd('\')
            $owned = @($checkout, "$checkout\artifacts\web", "$checkout\artifacts\iis\blue", "$checkout\artifacts\iis\green")
            if ($path -notin $owned) { continue }
            $pool = $manager.ApplicationPools[$app.ApplicationPoolName]
            $apps = @($manager.Sites | ForEach-Object { $_.Applications } | Where-Object ApplicationPoolName -eq $pool.Name)
            if ($apps.Count -ne 1 -or $pool.ProcessModel.IdentityType -ne 'ApplicationPoolIdentity') {
                throw 'The checkout IIS launcher requires a dedicated ApplicationPoolIdentity pool for this site.'
            }
            $address = $binding.EndPoint.Address.ToString()
            if ($address -eq '0.0.0.0') { $address = '127.0.0.1' }
            elseif ($address.Contains(':')) { $address = if ($address -eq '::') { '[::1]' } else { "[$address]" } }
            return [pscustomobject]@{ Name=$site.Name; Pool=$pool.Name; Identity="IIS AppPool\$($pool.Name)"; Path=$path; Address=$address }
        }
    } finally { $manager.Dispose() }
}

function Test-IisHostingBundle {
    $appcmd = Join-Path $env:windir 'System32\inetsrv\appcmd.exe'
    $modules = & $appcmd list modules
    if ($LASTEXITCODE -or !($modules -match '"AspNetCoreModuleV2"')) { return $false }
    # Query server registration without reading a potentially broken site's web.config.
    & $appcmd list config /section:system.webServer/aspNetCore *> $null
    if ($LASTEXITCODE) { return $false }
    $machineDotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    if (!(Test-Path -LiteralPath $machineDotnet)) { return $false }
    $runtimes = & $machineDotnet --list-runtimes
    return [bool](($runtimes -match '^Microsoft.AspNetCore.App 10\.') -and ($runtimes -match '^Microsoft.NETCore.App 10\.'))
}

function Install-IisHostingBundle {
    if (Test-IisHostingBundle) { return }
    Write-Host 'Installing Microsoft .NET 10 IIS hosting support...'
    $feed = Invoke-RestMethod 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json'
    $release = $feed.releases | Where-Object { $_.'release-version' -eq $feed.'latest-release' } | Select-Object -First 1
    $asset = $release.'aspnetcore-runtime'.files | Where-Object name -eq 'dotnet-hosting-win.exe'
    if (!$asset -or $asset.hash -notmatch '^[0-9a-f]{128}$' -or $asset.url -notlike 'https://builds.dotnet.microsoft.com/*') { throw 'Missing verified Microsoft Hosting Bundle metadata.' }
    $installer = Join-Path $env:TEMP ("gc-hosting-" + [guid]::NewGuid() + '.exe')
    try {
        & curl.exe --fail --location --silent --show-error --retry 2 -o $installer $asset.url
        if ($LASTEXITCODE -or (Get-FileHash $installer -Algorithm SHA512).Hash -ne $asset.hash) { throw 'Hosting Bundle download failed verification.' }
        $signature = Get-AuthenticodeSignature $installer
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation,') { throw 'Invalid Hosting Bundle signature.' }
        foreach ($action in '/install','/repair') {
            $install = Start-Process $installer -ArgumentList "$action /quiet /norestart OPT_NO_ANCM=0 OPT_NO_RUNTIME=0 OPT_NO_SHAREDFX=0" -Wait -PassThru -WindowStyle Hidden
            if ($install.ExitCode -eq 3010) { throw 'Windows requires a restart to finish the Hosting Bundle installation. Restart the server and rerun Launch.cmd.' }
            if ($install.ExitCode -ne 0) { throw "Hosting Bundle setup returned $($install.ExitCode). See the hosting installer log in %TEMP%." }
            if (Test-IisHostingBundle) { return }
        }
        throw 'Microsoft Hosting Bundle setup finished, but IIS still lacks ASP.NET Core support. See the hosting installer log in %TEMP%.'
    } finally { if (Test-Path -LiteralPath $installer) { Remove-Item -LiteralPath $installer } }
}

function Grant-WebsiteFolderAccess($path, $account, $rights) {
    New-Item -ItemType Directory -Path $path -Force | Out-Null
    $acl = Get-Acl -LiteralPath $path
    $rule = [Security.AccessControl.FileSystemAccessRule]::new($account,$rights,'ContainerInherit,ObjectInherit','None','Allow')
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $path -AclObject $acl
}

# Repair early server builds moved from private staging. NTFS retained their private ACLs.
function Grant-InstalledGcReadAccess($account) {
    $root = 'C:\Users\Administrator\Documents\My Games\ArmaReforger\addons'
    if (!(Test-Path -LiteralPath $root -PathType Container)) { return }
    if ((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
    $ids = @('623555110E2B2CA1','6A115D5DFF7ED870','6156F2F771D5D73E','62D55563549DA97C','6B8E05204D634FA9')
    foreach ($folder in Get-ChildItem -LiteralPath $root -Directory) {
        $id = ($folder.Name -split '_')[-1]
        if ($id -notin $ids -or $folder.Name -notlike "*_$id") { continue }
        if ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        $files = @(Get-ChildItem -LiteralPath $folder.FullName -Force)
        if ($files | Where-Object { $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) }) { continue }
        if ('ServerData.json' -notin $files.Name) { continue }
        try { $data = [IO.File]::ReadAllText((Join-Path $folder.FullName 'ServerData.json')) | ConvertFrom-Json }
        catch { continue }
        if ($data.id -ne $id -or $data.revision.changelog -ne 'GC server build' -or $data.revision.version -notmatch '^0\.0\.\d+$') { continue }
        $rule = [Security.AccessControl.FileSystemAccessRule]::new($account,'Read','Allow')
        foreach ($item in (@($folder) + $files)) {
            if (!$item.PSIsContainer -and $item.Name -notmatch '^(?:meta|ServerData\.json|(?:addon\.gproj|data\.pak|resourceDatabase\.rdb|thumbnail\.png)(?:_0\.0\.\d+_manifest\.json)?)$') { continue }
            $acl = Get-Acl -LiteralPath $item.FullName
            if ($acl.Access | Where-Object { $_.IdentityReference.Value -eq $account -and $_.AccessControlType -eq 'Allow' -and ($_.FileSystemRights -band $rule.FileSystemRights) -eq $rule.FileSystemRights }) { continue }
            $acl.AddAccessRule($rule)
            Set-Acl -LiteralPath $item.FullName -AclObject $acl
        }
    }
}

function Set-CheckoutSitePath($target, $expected, $next) {
    $manager = New-Object Microsoft.Web.Administration.ServerManager
    try {
        $site = $manager.Sites[$target.Name]
        $app = $site.Applications['/']
        $directory = $app.VirtualDirectories['/']
        if ($app.ApplicationPoolName -ne $target.Pool -or [Environment]::ExpandEnvironmentVariables($directory.PhysicalPath).TrimEnd('\') -ne $expected) { throw 'IIS settings changed during deployment. Rerun Launch.cmd.' }
        $pool = $manager.ApplicationPools[$target.Pool]
        $pool.ManagedRuntimeVersion = ''
        $pool.Enable32BitAppOnWin64 = $false
        $pool.ProcessModel.LoadUserProfile = $true
        $directory.PhysicalPath = $next
        $manager.CommitChanges()
        if ($pool.State -eq 'Stopped') { $null = $pool.Start() }
        if ($site.State -eq 'Stopped') { $null = $site.Start() }
    } finally { $manager.Dispose() }
}

function Get-InactiveCheckoutPath($target, $checkout) {
    $slots = Join-Path $checkout 'artifacts\iis'
    foreach ($directory in @((Join-Path $checkout 'artifacts'), $slots)) {
        if ((Test-Path -LiteralPath $directory) -and (Get-Item -LiteralPath $directory).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Unexpected IIS deployment junction: $directory" }
    }
    if ($target.Path -eq "$slots\blue") { return "$slots\green" }
    return "$slots\blue"
}

function New-CheckoutSlot($target, $checkout) {
    # Publish into the inactive slot. A failed build cannot overwrite the live application's files.
    $next = Get-InactiveCheckoutPath $target $checkout
    $marker = Join-Path $next '.launcher-slot'
    if (Test-Path -LiteralPath $next) {
        $slot = Get-Item -LiteralPath $next -Force
        if ($slot.FullName -notin @("$checkout\artifacts\iis\blue","$checkout\artifacts\iis\green") -or
            !$slot.PSIsContainer -or $slot.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw "IIS staging directory is not owned by the launcher: $next"
        }
        if (Get-ChildItem -LiteralPath $slot.FullName -Force -Recurse -Attributes ReparsePoint | Select-Object -First 1) { throw "Unexpected link in inactive IIS deployment: $next" }
        if (Test-Path -LiteralPath $marker -PathType Leaf) {
            Remove-Item -LiteralPath $slot.FullName -Recurse -Force -ErrorAction Stop
        } else {
            # Legacy or interrupted installs can leave an unmarked directory. Preserve it intact.
            $archiveName = $slot.Name + '-preserved-' + [guid]::NewGuid().ToString('N')
            Rename-Item -LiteralPath $slot.FullName -NewName $archiveName -ErrorAction Stop
            Write-Host "Preserved the previous staging directory as $archiveName."
        }
    }
    New-Item -ItemType Directory -Path $next -Force | Out-Null
    New-Item -ItemType File -Path $marker | Out-Null
    return $next
}

function New-CheckoutPrivateFolder($next, $identity) {
    # App_Data is hidden by IIS. Protect the settings file before writing any credentials.
    $private = Join-Path $next 'App_Data'
    New-Item -ItemType Directory -Force -Path $private | Out-Null
    $acl = Get-Acl -LiteralPath $private
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($entry in @($acl.Access)) { $acl.RemoveAccessRuleSpecific($entry) }
    foreach ($sid in 'S-1-5-32-544','S-1-5-18',[Security.Principal.WindowsIdentity]::GetCurrent().User.Value) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid),'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl -LiteralPath $private -AclObject $acl
    return $private
}

function Set-CheckoutConfigPath($next, $settingsPath) {
    $webConfig = [xml](Get-Content "$next\web.config" -Raw)
    $ancm = $webConfig.SelectSingleNode('//system.webServer/aspNetCore')
    $variables = $ancm.SelectSingleNode('environmentVariables')
    if (!$variables) {
        $variables = $webConfig.CreateElement('environmentVariables')
        $null = $ancm.AppendChild($variables)
    }
    $existing = $variables.SelectSingleNode("environmentVariable[@name='GC_WEB_CONFIG_PATH']")
    if ($existing) { $null = $variables.RemoveChild($existing) }
    $variable = $webConfig.CreateElement('environmentVariable')
    $variable.SetAttribute('name','GC_WEB_CONFIG_PATH')
    $variable.SetAttribute('value',$settingsPath)
    $null = $variables.AppendChild($variable)
    $webConfig.Save("$next\web.config")
}

# Frontend tests are not shipped. Running them alongside a web change needs no host provisioning.
function Test-WebOnlyRelease($checkout, $liveSha, $nextSha) {
    if ($liveSha -notmatch '^[0-9a-f]{40}$' -or $nextSha -notmatch '^[0-9a-f]{40}$') { return $false }
    $webPaths = @(
        ':(exclude)dist', ':(exclude)src/GC.Web', ':(exclude)docs',
        # Test fixtures and harnesses never ship in the worker or IIS package.
        # A web change with a C# integration test uses the same fast path as JS.
        ':(exclude)scripts/tests',
        ':(exclude)scripts/Launch-Local.ps1', ':(exclude)scripts/Checkout-Iis.ps1',
        ':(exclude)scripts/Trace-PostgresStartup.ps1', ':(exclude)scripts/Protect-ManagedPostgres.ps1',
        ':(exclude).github/workflows/site-operations.yml', ':(exclude).github/workflows/publish-website.yml'
    )
    & git -C $checkout diff --quiet --no-ext-diff $liveSha $nextSha -- . @webPaths
    if ($LASTEXITCODE -gt 1) { throw 'Could not compare the live and requested website revisions.' }
    return ($LASTEXITCODE -eq 0)
}

function Test-CheckoutRelease($origin, $sha, $curlOptions) {
    try {
        $health = & curl.exe --silent --fail --max-time 5 @curlOptions "$origin/api/health?launch=$([guid]::NewGuid())"
        if ($LASTEXITCODE -or ($health | ConvertFrom-Json).version -notlike "*+$sha") { return $false }
        $ready = & curl.exe --silent --fail --max-time 5 @curlOptions "$origin/api/ready?launch=$([guid]::NewGuid())"
        return ($LASTEXITCODE -eq 0 -and ($ready | ConvertFrom-Json).status -eq 'ready')
    } catch { return $false }
}

function Assert-CheckoutCandidate($target, $checkout, $sha, $next) {
    if ($sha -notmatch '^[0-9a-f]{40}$') { throw 'Missing checkout revision.' }
    if ($next -ne (Get-InactiveCheckoutPath $target $checkout)) { throw 'Unexpected IIS staging path.' }
    $slot = Get-Item -LiteralPath $next -Force -ErrorAction Stop
    if (!$slot.PSIsContainer -or $slot.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Invalid IIS staging directory.' }
    foreach ($name in '.launcher-slot','web.config','GC.Web.dll','GC.Web.runtimeconfig.json','GC.Infrastructure.dll') {
        $file = Get-Item -LiteralPath (Join-Path $next $name) -Force -ErrorAction Stop
        if ($file.PSIsContainer -or $file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw "Invalid IIS file: $name" }
    }
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $next 'GC.Web.dll')).ProductVersion
    if ($version -notlike "*+$sha") { throw "Published DLL revision differs from $sha." }
}

function New-CheckoutCandidate($target, $checkout, $sha, $releasePackage) {
    if ($sha -notmatch '^[0-9a-f]{40}$') { throw 'Missing checkout revision.' }
    $next = New-CheckoutSlot $target $checkout
    if ($releasePackage) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($releasePackage,$next)
    } else {
        & dotnet publish (Join-Path $checkout 'GC.Web.csproj') -c Release -o $next | Out-Host
        if ($LASTEXITCODE) { throw 'IIS publish failed.' }
    }
    Assert-CheckoutCandidate $target $checkout $sha $next
    return $next
}

function Publish-CheckoutIisSite($target, $checkout, $managed, $sha, $releasePackage, [switch]$ReuseSlotSettings, [string]$PreparedSlot) {
    if ($PreparedSlot) {
        $next = $PreparedSlot
        Assert-CheckoutCandidate $target $checkout $sha $next
    } else {
        $next = New-CheckoutCandidate $target $checkout $sha $releasePackage
    }
    $identity = $target.Identity
    Grant-InstalledGcReadAccess $identity
    Grant-WebsiteFolderAccess $next $identity ReadAndExecute
    $private = New-CheckoutPrivateFolder $next $identity
    $settingsPath = Join-Path $private 'launcher.json'
    if ($ReuseSlotSettings) {
        [IO.File]::Copy((Join-Path $target.Path 'App_Data/launcher.json'), $settingsPath)
    } else {
        # The game cache lives under the operator profile. Only its public mod folders need website access.
        $gameProfile = 'C:\Users\Administrator\Documents\My Games\ArmaReforger'
        foreach ($name in @('addons', 'mods')) {
            $modPath = Join-Path $gameProfile $name
            if (Test-Path -LiteralPath $modPath -PathType Container) {
                $folder = Get-Item -LiteralPath $modPath
                if (!($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    Grant-WebsiteFolderAccess $modPath $identity ReadAndExecute
                }
            }
        }
        $localSettings = Join-Path $checkout 'appsettings.json'
        if (Test-Path -LiteralPath $localSettings -PathType Leaf) {
            $acl = Get-Acl -LiteralPath $localSettings
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity, 'Read', 'Allow'))
            Set-Acl -LiteralPath $localSettings -AclObject $acl
        }
        $settings = [ordered]@{}
        if ($env:ConnectionStrings__Gc) { $settings['ConnectionStrings:Gc'] = $env:ConnectionStrings__Gc }
        if ($managed) {
            $settings['Storage:DataDirectory'] = $env:Storage__DataDirectory
            $settings['Storage:BackupDirectory'] = $env:Storage__BackupDirectory
            $settings['Auth:KeysPath'] = $env:Auth__KeysPath
            $settings['Maps:StoragePath'] = $env:Maps__StoragePath
            $settings['Ingest:ArchivePath'] = $env:Ingest__ArchivePath
            Grant-WebsiteFolderAccess $env:Auth__KeysPath $identity Modify
            Grant-WebsiteFolderAccess $env:Storage__BackupDirectory $identity ReadAndExecute
            Grant-WebsiteFolderAccess $env:Maps__StoragePath $identity Modify
            Grant-WebsiteFolderAccess $env:Ingest__ArchivePath $identity ReadAndExecute
        }
        $settings | ConvertTo-Json | Set-Content -LiteralPath $settingsPath -Encoding UTF8
    }
    Set-CheckoutConfigPath $next $settingsPath
    # Both IIS slots see this marker. Windows removes it even if the launcher exits unexpectedly.
    $maintenanceDir = Join-Path $checkout 'artifacts\maintenance-state'
    Grant-WebsiteFolderAccess $maintenanceDir $identity ReadAndExecute
    $maintenance = [IO.FileStream]::new((Join-Path $maintenanceDir 'active'), [IO.FileMode]::Create,
        [IO.FileAccess]::Write, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete), 4096, [IO.FileOptions]::DeleteOnClose)
    $switched = $false
    try {
        Set-CheckoutSitePath $target $target.Path $next
        $switched = $true
        $origin = 'https://new.globalconflicts.net'
        $direct = @('--noproxy','*','--resolve',"new.globalconflicts.net:443:$($target.Address)")
        for ($attempt = 0; $attempt -lt 15; $attempt++) {
            if ((Test-CheckoutRelease $origin $sha $direct) -and (Test-CheckoutRelease $origin $sha @())) { break }
            Start-Sleep -Seconds 1
        }
        if ($attempt -eq 15) { throw 'The IIS binding and public website did not both confirm the requested revision and database readiness.' }
        $maintenance.Dispose()
        foreach ($page in @(@('/', 'class="field page-home"'), @('/events', '<title>Events'), @('/aar', '<title>After Action Report'))) {
            $html = & curl.exe --silent --fail --max-time 5 "$origin$($page[0])?launch=$sha"
            if ($LASTEXITCODE -or !($html -match $page[1])) { throw "Public page $($page[0]) failed release verification." }
        }
        if ($managed -or $ReuseSlotSettings) {
            $events = Invoke-RestMethod "$origin/api/events?launch=$sha" -TimeoutSec 10
            if ($events.events -isnot [array]) { throw 'The live Events API did not return its event list.' }
        }
        Write-Host "Verified IIS and the public website at revision $sha ($next)."
    } catch {
        if ($switched -and $target.Path -ne $checkout) {
            Set-CheckoutSitePath $target $next $target.Path
            Write-Warning "Restored the previous IIS path: $($target.Path)"
        }
        throw
    } finally { $maintenance.Dispose() }
}
