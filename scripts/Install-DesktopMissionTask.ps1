param([Parameter(Mandatory)][string]$Checkout)
$ErrorActionPreference = 'Stop'
$owner = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$principal = New-ScheduledTaskPrincipal -UserId $owner -LogonType Interactive -RunLevel Limited
$arguments = '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "{0}\scripts\Start-DesktopMission.ps1" -RequestId "$(Arg0)"' -f $Checkout
$action = New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument $arguments
$settings = New-ScheduledTaskSettingsSet -MultipleInstances Parallel -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName 'GC Website Desktop Mission' -Action $action -Principal $principal -Settings $settings -Force | Out-Null
# Enrollment is elevated, but the background worker calls Run with a limited token.
$scheduler = New-Object -ComObject Schedule.Service
$scheduler.Connect()
$task = $scheduler.GetFolder('\').GetTask('GC Website Desktop Mission')
$ownerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$task.SetSecurityDescriptor("D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;$ownerSid)", 0)
