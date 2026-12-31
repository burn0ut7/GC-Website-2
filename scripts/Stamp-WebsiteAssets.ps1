param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Revision
)
# Stamp the published copy only. Use one URL per module across import, preload
# and script tags, including nested imports and worker entry points.
$ErrorActionPreference = 'Stop'
$dist = Join-Path $Package 'dist'
$assets = @{}
foreach ($file in Get-ChildItem -LiteralPath $dist -File) {
    if ($file.Extension -in '.js','.mjs','.css') { $assets[$file.Name] = $true }
}
$pattern = [regex]'(?<quote>["''])(?<prefix>\./|/)?(?<name>[\w.-]+\.(?:m?js|css))(?:\?(?:v|rev)=[\w.-]+)?\k<quote>'
foreach ($file in Get-ChildItem -LiteralPath $dist,(Join-Path $Package 'Pages') -File) {
    if ($file.Extension -notin '.html','.js','.mjs') { continue }
    $source = [IO.File]::ReadAllText($file.FullName)
    $output = $pattern.Replace($source, [Text.RegularExpressions.MatchEvaluator]{
        param($match)
        $name = $match.Groups['name'].Value
        if (!$assets.ContainsKey($name)) { return $match.Value }
        $quote = $match.Groups['quote'].Value
        return $quote + $match.Groups['prefix'].Value + $name + '?rev=' + $Revision + $quote
    })
    if ($output -cne $source) { [IO.File]::WriteAllText($file.FullName, $output) }
}
