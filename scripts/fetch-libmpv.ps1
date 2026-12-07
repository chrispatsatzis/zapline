# Downloads the pinned native dependencies listed in lib\libmpv.lock.json, verifies their SHA-256 and extracts them
# into lib\win-x64\:
#   - libmpv-2.dll (shinchiro's mpv dev build)
#   - vulkan-1.dll (the Khronos Vulkan loader, LunarG runtime build). libmpv-2.dll hard-imports it, so without a
#     bundled copy libmpv fails to load on machines that have no Vulkan driver installed (VMs, RDP, CI runners).
#     Windows searches the application directory before System32, so this copy is the one that gets loaded.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
$lock = Get-Content (Join-Path $root 'lib\libmpv.lock.json') -Raw | ConvertFrom-Json
$destDir = Join-Path $root 'lib\win-x64'
New-Item -ItemType Directory -Force $destDir | Out-Null

function Get-Sha256([string]$Path) {
    (Get-FileHash $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Save-Download([string]$Url, [string]$Path) {
    $partial = "$Path.partial"
    Remove-Item $partial -Force -ErrorAction SilentlyContinue
    Write-Host "Downloading $Url"
    Invoke-WebRequest -Uri $Url -OutFile $partial -UseBasicParsing
    Move-Item -Path $partial -Destination $Path -Force
}

# Returns the path of a verified copy of the archive in %TEMP% (cached copies are re-downloaded once on mismatch).
function Get-VerifiedArchive([string]$Url, [string]$File, [string]$Sha256) {
    $archive = Join-Path ([System.IO.Path]::GetTempPath()) $File
    $wasCached = Test-Path $archive
    if (-not $wasCached) { Save-Download $Url $archive }
    $hash = Get-Sha256 $archive
    if ($hash -ne $Sha256 -and $wasCached) {
        Write-Host "Cached archive failed SHA-256 check; re-downloading once"
        Remove-Item $archive -Force
        Save-Download $Url $archive
        $hash = Get-Sha256 $archive
    }
    if ($hash -ne $Sha256) {
        Remove-Item $archive -Force
        throw "SHA-256 mismatch for ${File}: expected $Sha256, got $hash"
    }
    return $archive
}

# Downloads, verifies and extracts one DLL. $Extract receives (archive, dll path) and must create the DLL.
# A stamp file holding the archive hash marks a completed install, so an interrupted run is redone next time.
function Install-Pinned([string]$Name, $Pin, [string]$DllName, [string]$StampName, [scriptblock]$Extract) {
    $dll = Join-Path $destDir $DllName
    $stamp = Join-Path $destDir $StampName
    if ((Test-Path $dll) -and (Test-Path $stamp) -and ((Get-Content $stamp -Raw).Trim() -eq $Pin.sha256)) {
        Write-Host "$Name up to date: $dll"
        return
    }

    $archive = Get-VerifiedArchive $Pin.url $Pin.file $Pin.sha256

    # Never leave a stale DLL or stamp behind if extraction fails midway.
    Remove-Item $dll, $stamp -Force -ErrorAction SilentlyContinue
    & $Extract $archive $dll
    if (-not (Test-Path $dll)) { throw "$DllName was not found in $($Pin.file)" }
    if ($Pin.dllSha256 -and (Get-Sha256 $dll) -ne $Pin.dllSha256) {
        Remove-Item $dll -Force
        throw "SHA-256 mismatch for $DllName extracted from $($Pin.file): expected $($Pin.dllSha256)"
    }

    Set-Content -Path $stamp -Value $Pin.sha256 -NoNewline
    Remove-Item $archive -Force
    Write-Host "$Name ready: $dll"
}

Install-Pinned 'libmpv' $lock 'libmpv-2.dll' 'libmpv.sha256' {
    param($archive, $dll)
    $sevenZip = Get-Command 7z -ErrorAction SilentlyContinue
    if ($sevenZip) {
        & $sevenZip.Source e $archive "-o$destDir" 'libmpv-2.dll' -y | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "7z failed with exit code $LASTEXITCODE" }
    } else {
        # Windows' bundled tar (libarchive) reads 7z archives.
        tar -xf $archive -C $destDir 'libmpv-2.dll'
        if ($LASTEXITCODE -ne 0) { throw "tar failed with exit code $LASTEXITCODE" }
    }
}

$vulkan = $lock.vulkanLoader
Install-Pinned "Vulkan loader $($vulkan.version)" $vulkan 'vulkan-1.dll' 'vulkan-1.sha256' {
    param($archive, $dll)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $entry = $zip.GetEntry($vulkan.entry)
        if (-not $entry) { throw "$($vulkan.entry) is missing from $($vulkan.file)" }
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dll, $true)
    } finally {
        $zip.Dispose()
    }
}
