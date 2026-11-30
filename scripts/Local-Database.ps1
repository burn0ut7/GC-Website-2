# Private, per-Windows-user installation used by Launch.cmd.
function Get-WebsiteDataRoot {
    if ($env:GC_WEBSITE_DATA) { return [IO.Path]::GetFullPath($env:GC_WEBSITE_DATA) }
    return Join-Path $env:LOCALAPPDATA 'GCWebsite\Website2'
}
function Find-PostgresBin {
    if ($env:GC_POSTGRES_BIN) { $bin = $env:GC_POSTGRES_BIN }
    elseif ($found = Get-Command pg_ctl.exe -ErrorAction SilentlyContinue) { $bin = Split-Path $found.Source }
    else {
        $bin = Get-ChildItem "$env:ProgramFiles\PostgreSQL\*\bin\pg_ctl.exe" -ErrorAction SilentlyContinue |
            Sort-Object { [int]($_.Directory.Parent.Name.Split('.')[0]) } -Descending |
            Select-Object -First 1 -ExpandProperty DirectoryName
    }
    if (!$bin -or !(Test-Path (Join-Path $bin 'initdb.exe'))) {
        throw 'Install PostgreSQL server and command-line tools for Windows, or set GC_POSTGRES_BIN to their bin folder. Then run Launch.cmd again.'
    }
    return $bin
}
function Invoke-PgTool($name, [string[]]$arguments) {
    & (Join-Path $bin "$name.exe") @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$name failed. Check the database folder and PostgreSQL log." }
}
function Read-LocalSecret($secure) {
    return [Net.NetworkCredential]::new('', $secure).Password
}
function Initialize-LocalDatabase($root, $dll) {
    $bin = Find-PostgresBin
    $data = Join-Path $root 'postgres-data'
    $state = Join-Path $root 'setup.xml'
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    $lock = [IO.File]::Open((Join-Path $root 'setup.lock'),'OpenOrCreate','Write','None')
    try {
        if (!(Test-Path $state)) {
            if (Test-Path $data) { throw "Existing PostgreSQL folder without setup.xml at $root. Restore its setup information or choose a fresh GC_WEBSITE_DATA." }
            $settings = @{Port=55432}
            if ($env:GC_WEBSITE_PORT) { $settings.Port=[int]$env:GC_WEBSITE_PORT }
            foreach ($role in 'postgres','gc_web','gc_worker') {
                $settings[$role]=ConvertTo-SecureString ([guid]::NewGuid().ToString('N')+[guid]::NewGuid().ToString('N')) -AsPlainText -Force
            }
            $settings | Export-Clixml "$state.tmp"
            Move-Item -LiteralPath "$state.tmp" -Destination $state
        }
        $settings = Import-Clixml $state
        if (!(Test-Path (Join-Path $data 'PG_VERSION'))) {
            $pwfile = Join-Path $root 'init-password.tmp'
            try {
                [IO.File]::WriteAllText($pwfile,(Read-LocalSecret $settings.postgres))
                Invoke-PgTool initdb @('-D',$data,'-U','postgres','-A','scram-sha-256','-E','UTF8','--locale=C',"--pwfile=$pwfile")
            } finally { if(Test-Path $pwfile){Remove-Item -LiteralPath $pwfile} }
        }
        & (Join-Path $bin 'pg_ctl.exe') -D $data status *> $null
        if ($LASTEXITCODE -eq 3) {
            $log=Join-Path $root 'postgres.log'
            $startArgs=@('-D',('"'+$data+'"'),'-l',('"'+$log+'"'),'-o',('"-p '+$settings.Port+' -h 127.0.0.1"'),'-w','start')
            $launcher=Start-Process (Join-Path $bin 'pg_ctl.exe') -ArgumentList $startArgs -WindowStyle Hidden -PassThru
            $launcher.WaitForExit()
            if($launcher.ExitCode -ne 0){throw "Database startup failed. See $log."}
        } elseif ($LASTEXITCODE -ne 0) { throw "Cannot inspect $data." }
        $base="Host=127.0.0.1;Port=$($settings.Port);Database=gc_website2"
        $pgArgs=@('-X','-w','-h','127.0.0.1','-p',"$($settings.Port)",'-U','postgres','-v','ON_ERROR_STOP=1')
        $oldPg=$env:PGPASSWORD
        $oldConnection=$env:ConnectionStrings__Gc
        try {
            $env:PGPASSWORD=Read-LocalSecret $settings.postgres
            foreach ($role in 'gc_web','gc_worker') {
                $secret=Read-LocalSecret $settings[$role]
                $sql="SELECT 'CREATE ROLE $role LOGIN PASSWORD ''$secret''' WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname='$role')"
                ($sql + [Environment]::NewLine + '\gexec') | & (Join-Path $bin 'psql.exe') @pgArgs -d postgres | Out-Null
                if($LASTEXITCODE -ne 0){throw 'Could not initialize runtime logins.'}
            }
            $env:ConnectionStrings__Gc="$base;Username=postgres;Password=$env:PGPASSWORD"
            & dotnet $dll --setup-database | Out-Host
            if($LASTEXITCODE -ne 0){throw 'Website database setup failed.'}
            Invoke-PgTool psql ($pgArgs+@('-d','gc_website2','-q','-f',(Join-Path $PSScriptRoot 'Grant-Runtime-Access.sql')))
        } finally { $env:PGPASSWORD=$oldPg; $env:ConnectionStrings__Gc=$oldConnection }
        return @{Web="$base;Username=gc_web;Password=$(Read-LocalSecret $settings.gc_web)";Worker="$base;Username=gc_worker;Password=$(Read-LocalSecret $settings.gc_worker)"}
    } finally { $lock.Dispose() }
}
