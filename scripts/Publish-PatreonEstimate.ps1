# Publish only public USD campaign fields. Never use a creator token here.
$ErrorActionPreference = 'Stop'
$id = '5074062'
$repo = 'burn0ut7/GC-Website-2'
$tag = 'patreon-public-estimate'
$url = "https://www.patreon.com/api/campaigns/${id}?fields%5Bcampaign%5D=pledge_sum,pledge_sum_currency,earnings_visibility"
$data = (Invoke-RestMethod $url -TimeoutSec 20).data
if ($data.id -cne $id -or $data.type -cne 'campaign') { throw 'Unexpected campaign' }
$a = $data.attributes
$cents = $null
if ($a.earnings_visibility -ceq 'public' -and $a.pledge_sum_currency -ceq 'USD' -and
    ($a.pledge_sum -is [long] -or $a.pledge_sum -is [int]) -and $a.pledge_sum -ge 0) {
    $cents = $a.pledge_sum
}
$folder = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid()))
$file = Join-Path $folder 'estimate.json'
try {
    @{campaign=$id; currency='USD'; earningsCents=$cents; checkedAt=[datetimeoffset]::UtcNow.ToString('o')} |
        ConvertTo-Json -Compress | Set-Content $file -Encoding utf8NoBOM
    gh release view $tag --repo $repo --json tagName
    if ($LASTEXITCODE -ne 0) {
        gh release create $tag $file --repo $repo --target main --prerelease --latest=false --title 'Public Patreon estimate' --notes 'Automatically refreshed public USD estimate for the donations page.'
    } else {
        gh release upload $tag $file --repo $repo --clobber
    }
    if ($LASTEXITCODE -ne 0) { throw 'Estimate publication failed' }
} finally {
    Remove-Item -LiteralPath $file -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $folder.FullName -ErrorAction SilentlyContinue
}
