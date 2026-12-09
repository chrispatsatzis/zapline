# Builds the Windows packages (spec §9): a self-contained ReadyToRun publish, then vpk pack (Setup.exe, the portable zip, the
# full .nupkg, a delta .nupkg when the previous release's full package is already in the output folder, and releases.win.json).
# The playback engine is never in the package (spec §9, "Why libmpv isn't bundled"); Zapline downloads it on first run.
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$')]
    [string]$Version,
    # Compiles TestHooks.cs in (update feed, engine lock, forced failures, --check-engine) for scripts/test-local-update.ps1
    # and the M5 captures. Only for local test versions (x.y.z-local.N); never for a release.
    [switch]$TestHooks
)

$ErrorActionPreference = 'Stop'
$isLocal = $Version -match '-local\.\d+$'
if ($TestHooks -and -not $isLocal) { throw '-TestHooks is only for local test versions (x.y.z-local.N).' }
if ($isLocal -and -not $TestHooks) { throw 'Local test versions (x.y.z-local.N) are built with -TestHooks only.' }
$root = Split-Path -Parent $PSScriptRoot
$output = Join-Path $root "artifacts\release\$Version"
$publish = Join-Path ([System.IO.Path]::GetTempPath()) "zapline-publish-$([guid]::NewGuid())"
$hooks = if ($TestHooks) { 'true' } else { 'false' }

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE" }
}

# True when the file contains the text as UTF-16LE, which is how .NET stores string literals.
function Test-Utf16([string]$Path, [string]$Text) {
    $latin1 = [System.Text.Encoding]::GetEncoding(28591)
    $haystack = $latin1.GetString([System.IO.File]::ReadAllBytes($Path))
    $needle = $latin1.GetString([System.Text.Encoding]::Unicode.GetBytes($Text))
    $haystack.IndexOf($needle, [System.StringComparison]::Ordinal) -ge 0
}

Push-Location $root
try {
    Invoke-Dotnet tool restore
    $publishArgs = @(
        'publish', 'src/Zapline.App', '-c', 'Release', '-r', 'win-x64', '--self-contained',
        '-p:PublishReadyToRun=true', '-p:BundlePlaybackEngine=false', "-p:ZaplineTestHooks=$hooks", "-p:Version=$Version", '-o', $publish
    )
    Invoke-Dotnet @publishArgs

    foreach ($file in 'Zapline.exe', 'Zapline.dll', 'libEGL.dll', 'av_libglesv2.dll') {
        if (-not (Test-Path (Join-Path $publish $file) -PathType Leaf)) { throw "Published app is missing $file" }
    }
    foreach ($file in 'libmpv-2.dll', 'vulkan-1.dll', 'Install-PlaybackEngine.ps1', 'libmpv.lock.json') {
        if (Get-ChildItem -LiteralPath $publish -Filter $file -File -Recurse) { throw "The Windows package must not contain $file" }
    }
    $hooked = Test-Utf16 (Join-Path $publish 'Zapline.dll') 'ZAPLINE_TEST_'
    if ($hooked -ne [bool]$TestHooks) { throw "Zapline.dll test hooks: expected $([bool]$TestHooks), found $hooked" }
    Copy-Item LICENSE, THIRD-PARTY-NOTICES.md -Destination $publish
    Copy-Item licenses -Destination $publish -Recurse

    $packArgs = @(
        'tool', 'run', 'vpk', '--', 'pack', '--packId', 'Zapline', '--packVersion', $Version,
        '--packDir', $publish, '--mainExe', 'Zapline.exe', '--packTitle', 'Zapline',
        '--packAuthors', 'Zapline contributors', '--icon', 'src/Zapline.App/Assets/Zapline.ico',
        '--runtime', 'win-x64', '--outputDir', $output
    )
    Invoke-Dotnet @packArgs

    foreach ($file in 'Zapline-win-Setup.exe', 'Zapline-win-Portable.zip', "Zapline-$Version-full.nupkg", 'releases.win.json') {
        if (-not (Test-Path (Join-Path $output $file) -PathType Leaf)) { throw "Velopack did not produce $file" }
    }
    Write-Host "Release files: $output"
} finally {
    Pop-Location
    if (Test-Path $publish) { Remove-Item -LiteralPath $publish -Recurse -Force }
}
