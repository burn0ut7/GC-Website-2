$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$name = 'gc-asset-stamp-' + [guid]::NewGuid().ToString('N')
$package = Join-Path $root $name
$dist = Join-Path $package 'dist'
$pages = Join-Path $package 'Pages'
try {
    [void][IO.Directory]::CreateDirectory($dist)
    [void][IO.Directory]::CreateDirectory($pages)
    $page = Join-Path $pages 'events.html'
    $module = Join-Path $dist 'main.mjs'
    [IO.File]::WriteAllText($page,'<link rel="modulepreload" href="/main.mjs"><script src="/main.mjs?v=07"></script><link href="/app.css"><a href="/other.js">Other</a>')
    [IO.File]::WriteAllText($module,"import './child.mjs'; const lazy = import('./child.mjs?v=2');")
    [IO.File]::WriteAllText((Join-Path $dist 'child.mjs'),'')
    [IO.File]::WriteAllText((Join-Path $dist 'app.css'),'')
    foreach ($revision in @(('a' * 40), ('b' * 40), ('b' * 40))) {
        & (Join-Path $PSScriptRoot '..\Stamp-WebsiteAssets.ps1') -Package $package -Revision $revision
        $html = [IO.File]::ReadAllText($page)
        $js = [IO.File]::ReadAllText($module)
        if (($html.Split('?').Length -ne 4) -or
            [regex]::Matches($html, "/main\.mjs\?rev=$revision").Count -ne 2 -or
            !$html.Contains("/app.css?rev=$revision") -or !$html.Contains('href="/other.js"') -or
            [regex]::Matches($js, "\./child\.mjs\?rev=$revision").Count -ne 2) {
            throw 'Published references do not all use the current revision.'
        }
    }
    Write-Host 'Asset stamping, restamping and idempotence passed.'
} finally {
    if (Test-Path -LiteralPath $package) {
        $target = (Resolve-Path -LiteralPath $package).ProviderPath
        if ($target -ne [IO.Path]::GetFullPath((Join-Path $root $name))) { throw 'Unexpected temp path.' }
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
