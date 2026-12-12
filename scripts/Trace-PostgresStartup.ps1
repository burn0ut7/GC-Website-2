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
                    $source = Get-Process -Id $sourceId -ErrorAction SilentlyContinue
                    if ($source) {
                        try { if ($source.StartTime -and $source.StartTime.ToUniversalTime() -le $time) { $sourceName = $source.ProcessName } }
                        finally { $source.Dispose() }
                    }
                }
                [pscustomobject]@{ target=$targetId; creator=$sourceId; image=$sourceName; thread=[int]$_.Properties[1].Value }
            }
        })
    [pscustomobject]@{ status='ok'; utc=[DateTime]::UtcNow.ToString('o'); probes=$probes.Count
        failures=@($probes | Where-Object Code -ne 0).Count; threads=$events }
} finally {
    if ($started) { & "$env:SystemRoot\System32\logman.exe" stop $name *> $null }
    if ($created) { & "$env:SystemRoot\System32\logman.exe" delete $name *> $null }
    foreach ($file in (Get-ChildItem -LiteralPath $folder -File -Filter '*.etl')) { $file.Delete() }
    [IO.Directory]::Delete($folder)
}
