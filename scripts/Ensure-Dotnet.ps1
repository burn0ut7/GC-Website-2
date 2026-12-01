function Ensure-WebsiteDotnet {
    $install = Join-Path (Split-Path $PSScriptRoot -Parent) 'data\tools\dotnet'
    if (Test-Path (Join-Path $install 'dotnet.exe')) {
        $env:DOTNET_ROOT = $install
        $env:Path = "$install;$env:Path"
    }
    if ((Get-Command dotnet.exe -ErrorAction SilentlyContinue) -and (dotnet --list-sdks | Select-String '^10\.')) { return }
    Install-WebsiteDotnet $install
}
function Install-WebsiteDotnet($install) {
    Write-Host 'Installing the .NET 10 SDK for this website (first launch)...'
    $feed = 'https://builds.dotnet.microsoft.com/dotnet'
    $index = Invoke-RestMethod "$feed/release-metadata/10.0/releases.json" -UseBasicParsing
    $sdk = $index.releases.sdk | Where-Object version -eq $index.'latest-sdk' | Select-Object -First 1
    $asset = $sdk.files | Where-Object { $_.rid -eq 'win-x64' -and $_.url.EndsWith('.zip') } | Select-Object -First 1
    if (!$asset -or $asset.hash -notmatch '^[a-fA-F0-9]{128}$') { throw 'No verified Windows x64 .NET 10 SDK package found.' }
    $tools = Split-Path $install -Parent
    $stage = Join-Path $tools ("dotnet-" + [guid]::NewGuid())
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    try {
        $zip = Join-Path $stage 'sdk.zip'
        & curl.exe --fail --location --silent --show-error --retry 2 -o $zip $asset.url
        if ($LASTEXITCODE -or (Get-FileHash $zip -Algorithm SHA512).Hash -ne $asset.hash) { throw '.NET SDK download failed verification.' }
        $sdkDir = New-Item -ItemType Directory -Path (Join-Path $stage 'sdk')
        & tar.exe -xf $zip -C $sdkDir.FullName
        if ($LASTEXITCODE) { throw 'Could not unpack the .NET SDK.' }
        Publish-LocalToolDirectory $sdkDir.FullName $install
        $env:DOTNET_ROOT = $install
        $env:Path = "$install;$env:Path"
    } finally {
        if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($stage)) -eq [IO.Path]::GetFullPath($tools)) {
            Remove-Item -LiteralPath $stage -Recurse -Force
        }
    }
}
