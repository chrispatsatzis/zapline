param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$')]
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = Join-Path $root "artifacts\release\$Version"
$publish = Join-Path ([System.IO.Path]::GetTempPath()) "zapline-publish-$([guid]::NewGuid())"

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE" }
}

Push-Location $root
try {
    Invoke-Dotnet tool restore
    $publishArgs = @(
        'publish', 'src/Zapline.App', '-c', 'Release', '-r', 'win-x64', '--self-contained',
        '-p:PublishReadyToRun=true', '-p:BundlePlaybackEngine=false', "-p:Version=$Version", '-o', $publish
    )
    Invoke-Dotnet @publishArgs

    foreach ($file in 'Zapline.exe', 'libEGL.dll', 'av_libglesv2.dll') {
        if (-not (Test-Path (Join-Path $publish $file) -PathType Leaf)) {
            throw "Published app is missing $file"
        }
    }
    foreach ($file in 'libmpv-2.dll', 'vulkan-1.dll') {
        if (Get-ChildItem -LiteralPath $publish -Filter $file -File -Recurse) {
            throw "Public Windows package unexpectedly contains $file"
        }
    }
    Copy-Item LICENSE, THIRD-PARTY-NOTICES.md -Destination $publish
    Copy-Item licenses -Destination $publish -Recurse
    Copy-Item lib/libmpv.lock.json -Destination $publish
    Copy-Item scripts/fetch-libmpv.ps1 -Destination (Join-Path $publish 'Install-PlaybackEngine.ps1')

    $packArgs = @(
        'tool', 'run', 'vpk', '--', 'pack', '--packId', 'Zapline', '--packVersion', $Version,
        '--packDir', $publish, '--mainExe', 'Zapline.exe', '--packTitle', 'Zapline',
        '--packAuthors', 'Zapline contributors', '--icon', 'src/Zapline.App/Assets/Zapline.ico',
        '--runtime', 'win-x64', '--outputDir', $output
    )
    Invoke-Dotnet @packArgs

    foreach ($file in 'Zapline-win-Setup.exe', 'Zapline-win-Portable.zip') {
        if (-not (Test-Path (Join-Path $output $file) -PathType Leaf)) {
            throw "Velopack did not produce $file"
        }
    }
    Write-Host "Release files: $output"
} finally {
    Pop-Location
    if (Test-Path $publish) { Remove-Item -LiteralPath $publish -Recurse -Force }
}
