# A bounded ETW trace of short-lived version probes. The report contains only thread
# creators for these exact probe processes. Run under an elevated Windows account.
param([Parameter(Mandatory)][string]$Bin)
$ErrorActionPreference = 'Stop'
$exe = (Get-Item -LiteralPath (Join-Path $Bin 'postgres.exe')).FullName
$name = 'GcPgTrace-' + [guid]::NewGuid().ToString('N')
$folder = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) $name)).FullName
$etl = Join-Path $folder 'probe.etl'
$created = $false
$started = $false
$probes = @()
$events = @()
$sources = @{}
# Query only the PID in the kernel event, with Windows' limited query access.
# Verify creation time through the same handle before trusting the image name.
if (!('GcTraceImage' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
public static class GcTraceImage {
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    public static string At(uint pid, DateTime eventUtc) {
        using (var h = OpenProcess(0x1000, false, pid)) {
            if (h.IsInvalid) return null;
            long created, exited, kernel, user;
            if (!GetProcessTimes(h, out created, out exited, out kernel, out user) ||
                DateTime.FromFileTimeUtc(created) > eventUtc) return null;
            int size = 32768;
            var path = new StringBuilder(size);
            return QueryFullProcessImageName(h, 0, path, ref size) ? path.ToString() : null;
        }
    }
}
'@
}
function Invoke-TraceControl([string[]]$Arguments) {
    $output = & "$env:SystemRoot\System32\logman.exe" @Arguments
    if ($LASTEXITCODE) { throw "Trace controller exited $LASTEXITCODE. $output" }
}
try {
    # PLA enforces the time and disk bounds even if this shell exits during collection.
    Invoke-TraceControl @('create','trace',$name,'-p','Microsoft-Windows-Kernel-Process','0x20','0xff',
        '-o',$etl,'-f','bincirc','-max','8','-rf','00:00:20')
    $created = $true
    Invoke-TraceControl @('start',$name)
    $started = $true
    for ($i=0; $i -lt 12; $i++) {
        $process = Start-Process $exe -ArgumentList '-V' -WindowStyle Hidden -PassThru
        try {
            $begin = $process.StartTime.ToUniversalTime()
            if (!$process.WaitForExit(1500)) {
                $process.Kill()
                if (!$process.WaitForExit(1000)) { throw 'The standalone probe timed out.' }
            }
            $probes += [pscustomobject]@{ Id=$process.Id; Begin=$begin; End=$process.ExitTime.ToUniversalTime(); Code=$process.ExitCode }
        } finally { $process.Dispose() }
        Start-Sleep -Milliseconds 100
    }
    Invoke-TraceControl @('stop',$name)
    $started = $false
    $logs = @(Get-ChildItem -LiteralPath $folder -File -Filter '*.etl')
    if ($logs.Count -ne 1) { throw "Expected one trace file, found $($logs.Count)." }
    $etl = $logs[0].FullName
    $events = @(Get-WinEvent -Path $etl -Oldest |
        Where-Object { $_.ProviderName -eq 'Microsoft-Windows-Kernel-Process' -and $_.Id -eq 3 } |
        ForEach-Object {
            $targetId = [int]$_.Properties[0].Value
            $time = $_.TimeCreated.ToUniversalTime()
            foreach ($probe in $probes) {
                if ($probe.Id -ne $targetId -or $time -lt $probe.Begin.AddMilliseconds(-2) -or $time -gt $probe.End.AddMilliseconds(2)) { continue }
                $sourceId = $_.ProcessId
                $sourceName = $null
                if ($sourceId -eq $PID) { $sourceName = 'probe-launcher' }
                elseif ($sourceId -eq $targetId) { $sourceName = 'postgres' }
                else {
                    $path = [GcTraceImage]::At($sourceId, $time)
                    $sourceName = [IO.Path]::GetFileName($path)
                    if ($path -and !$sources.ContainsKey($sourceId)) {
                        $version = $null
                        try { $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($path) } catch {}
                        $services = @(Get-CimInstance Win32_Service -Filter "ProcessId=$sourceId" -ErrorAction SilentlyContinue | ForEach-Object Name)
                        $info = Get-CimInstance Win32_Process -Filter "ProcessId=$sourceId" -ErrorAction SilentlyContinue
                        $parent = $null
                        $comId = $null
                        $comName = $null
                        if ($info -and $info.CreationDate -and $info.CreationDate.ToUniversalTime() -le $time) {
                            $parent = [IO.Path]::GetFileName([GcTraceImage]::At($info.ParentProcessId,$info.CreationDate.ToUniversalTime()))
                            if ($sourceName -eq 'dllhost.exe' -and $info.CommandLine -match '(?i)/processid:(\{[a-f0-9-]{36}\})') {
                                $comId = $Matches[1]
                                $key = Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\AppID\$comId" -ErrorAction SilentlyContinue
                                if ($key) { $comName = $key.GetValue('') }
                            }
                        }
                        $sources[$sourceId] = [pscustomobject]@{ creator=$sourceId; image=$sourceName
                            company=$version.CompanyName; product=$version.ProductName; version=$version.FileVersion; services=$services
                            windowsSystemImage=($path -in @("$env:windir\System32\$sourceName","$env:windir\SysWOW64\$sourceName"))
                            parent=$parent; comId=$comId; comName=$comName }
                    }
                }
                $xml = [xml]$_.ToXml()
                $address = ($xml.Event.EventData.Data | Where-Object Name -eq 'Win32StartAddr').'#text'
                $offset = [uint64]$address -band 65535
                [pscustomobject]@{ target=$targetId; creator=$sourceId; image=$sourceName; thread=[int]$_.Properties[1].Value; startLow16=('{0:x4}' -f $offset) }
            }
        })
    [pscustomobject]@{ format=2; status='ok'; utc=[DateTime]::UtcNow.ToString('o'); probes=$probes.Count
        failures=@($probes | Where-Object Code -ne 0).Count; threads=$events; sources=@($sources.Values) }
} finally {
    if ($started) { & "$env:SystemRoot\System32\logman.exe" stop $name *> $null }
    if ($created) { & "$env:SystemRoot\System32\logman.exe" delete $name *> $null }
    foreach ($file in (Get-ChildItem -LiteralPath $folder -File -Filter '*.etl')) { $file.Delete() }
    [IO.Directory]::Delete($folder)
}
