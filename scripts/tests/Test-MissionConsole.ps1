# Run from a signed-in Windows desktop. Only fixture batches are launched.
$ErrorActionPreference = 'Stop'
$script = (Resolve-Path "$PSScriptRoot\..\Start-DesktopMission.ps1").Path
$previous = $env:LOCALAPPDATA
$env:LOCALAPPDATA = Join-Path $env:TEMP ("gc-console-test-" + [guid]::NewGuid())
$root = Join-Path $env:LOCALAPPDATA 'GC Website\mission-launch'
$owner = Join-Path $root "console-$([Diagnostics.Process]::GetCurrentProcess().SessionId).pid"
function Wait-FixtureFile($path) {
    for ($i=0; $i -lt 100; $i++) {
        if ([IO.File]::Exists($path)) { return }
        Start-Sleep -Milliseconds 100
    }
    throw "Missing $path"
}
function Start-FixtureMission([string]$body) {
    $id = [guid]::NewGuid().ToString('N')
    $dir = [IO.Directory]::CreateDirectory("$root\$id").FullName
    [IO.File]::WriteAllText("$dir\parameters.json",'{}')
    $batch = @"
@echo off
if not "%~1"=="--website-launch" exit /b 1
if not "%GC_LOBBY_JOB%"=="%CD%\parameters.json" exit /b 2
powershell.exe -NoProfile -Command "if ([Console]::CursorTop -ne 0) { exit 1 }"
if errorlevel 1 exit /b 3
echo Launch $id >CON
copy /y nul launched >nul
$body
"@
    [IO.File]::WriteAllText("$dir\mission.bat",$batch)
    $info = New-Object Diagnostics.ProcessStartInfo "$PSHOME\powershell.exe"
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.Arguments = ('-NoProfile -ExecutionPolicy Bypass -File "{0}" -RequestId {1}' -f $script,$id)
    $sender = [Diagnostics.Process]::Start($info)
    Wait-FixtureFile "$dir\launched"
    $reader = [IO.File]::Open($owner,'Open','Read','ReadWrite')
    try { $script:console = Get-Process -Id ([int](New-Object IO.StreamReader $reader).ReadToEnd()) }
    finally { $reader.Dispose() }
    Write-Host "Launch $id on console PID $($script:console.Id)"
    return $dir
}
try {
    $first = Start-FixtureMission ":wait`r`nif exist release exit /b 0`r`n>nul ping -n 2 127.0.0.1`r`ngoto wait"
    $original = $console.Id
    foreach ($code in 0,1,0,0) {
        $dir = Start-FixtureMission "exit /b $code"
        Wait-FixtureFile "$dir\desktop-exited"
        if ($console.Id -ne $original -or [IO.File]::Exists("$first\desktop-exited")) { throw 'Console changed or first mission ended during planning.' }
    }
    [IO.File]::WriteAllText("$first\release",'')
    Wait-FixtureFile "$first\desktop-exited"
    $console.Kill()
    $console.WaitForExit()
    $dir = Start-FixtureMission 'exit /b 0'
    Wait-FixtureFile "$dir\desktop-exited"
    Write-Host 'Console reuse and recovery passed.'
} finally {
    if ($first) { [IO.File]::WriteAllText("$first\release",'') }
    if ($console -and !$console.HasExited) { $console.Kill() }
    $env:LOCALAPPDATA = $previous
}
