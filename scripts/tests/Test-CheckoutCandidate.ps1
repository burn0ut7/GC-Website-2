# Test the same archive that will be published. No IIS or local site required.
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Revision
)
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'Checkout-Iis.ps1')
$Package = (Get-Item -LiteralPath $Package).FullName
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$folder = 'gc-candidate-' + [guid]::NewGuid().ToString('N')
$root = Join-Path $temp $folder

function Assert-CandidateRejected([scriptblock]$Check, [string]$reason) {
    try { & $Check } catch { return }
    throw "Candidate validation accepted $reason."
}

try {
    $blue = Join-Path $root 'artifacts\iis\blue'
    $target = [pscustomobject]@{Path=$blue}
    [void][IO.Directory]::CreateDirectory($blue)
    [IO.File]::WriteAllText("$blue\.launcher-slot",'live')
    $green = New-CheckoutCandidate $target $root $Revision $Package
    if ($green -ne "$root\artifacts\iis\green") { throw 'Staging did not use the inactive slot.' }
    Assert-CheckoutCandidate $target $root $Revision $green
    $wrong = if ($Revision -eq ('0' * 40)) { '1' * 40 } else { '0' * 40 }
    Assert-CandidateRejected { Assert-CheckoutCandidate $target $root $wrong $green } 'the wrong revision'
    Assert-CandidateRejected { Assert-CheckoutCandidate ([pscustomobject]@{Path=$green}) $root $Revision $green } 'the serving slot'
    Assert-CandidateRejected { Assert-CheckoutCandidate $target $root $Revision "$green\.." } 'an unexpected path'
    [IO.File]::Delete("$green\GC.Infrastructure.dll")
    Assert-CandidateRejected { Assert-CheckoutCandidate $target $root $Revision $green } 'an incomplete package'
    $retry = New-CheckoutCandidate $target $root $Revision $Package
    if ($retry -ne $green -or [IO.File]::ReadAllText("$blue\.launcher-slot") -ne 'live') { throw 'Retry modified the live slot.' }
    [IO.File]::Delete("$green\.launcher-slot")
    Assert-CandidateRejected { Assert-CheckoutCandidate $target $root $Revision $green } 'an unmarked directory'
    Write-Host 'Verified package, inactive slot, revision, missing files, ownership and retry.'
} finally {
    if (Test-Path -LiteralPath $root) {
        $dir = Get-Item -LiteralPath $root -Force
        if ($dir.FullName -ne (Join-Path $temp $folder) -or $dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected fixture path.' }
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}
