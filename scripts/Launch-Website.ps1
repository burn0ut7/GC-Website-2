# Keep the checkout lock across the pull and the execution of the newly downloaded launcher.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $root
try {
    $canonical = $root -eq 'C:\www\GC-Website-2'
    if ($canonical) {
        $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
        if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            $run = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
            exit $run.ExitCode
        }
    }
    . (Join-Path $PSScriptRoot 'Checkout-Iis.ps1')
    $target = Get-CheckoutIisSite $root
    if ($canonical -and !$target) { throw 'The production IIS binding for new.globalconflicts.net does not point to this checkout.' }
    if ($target) {
        $dir = New-Item -ItemType Directory -Force -Path (Join-Path $root '.local')
        $lock = [IO.File]::Open((Join-Path $dir.FullName 'iis-launch.lock'),'OpenOrCreate','Write','None')
        $sha = & (Join-Path $PSScriptRoot 'Update-Checkout.ps1') -Production
        & (Join-Path $PSScriptRoot 'Launch-Local.ps1') -ReleaseLock $lock -ExpectedSha $sha
    } else {
        & (Join-Path $PSScriptRoot 'Launch-Local.ps1')
    }
    exit $LASTEXITCODE
} catch {
    Write-Host "Launch failed: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
} finally { if ($lock) { $lock.Dispose() } }
