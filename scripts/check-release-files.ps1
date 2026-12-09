# Checks a release folder before it is uploaded (spec §9): the Velopack update feed lists this version's packages with the right
# SHA-256 and size, and no playback-engine DLL slipped in. -WriteSums writes SHA256SUMS.txt over this version's files only (a
# previous release's full package, downloaded for the delta, stays out). Used by .github/workflows/windows-release.yml and
# scripts/test-local-update.ps1.
param(
  [Parameter(Mandatory = $true)][string]$Dir,
  [Parameter(Mandatory = $true)][string]$Version,
  [switch]$RequireDelta,
  [switch]$WriteSums
)
$ErrorActionPreference = 'Stop'
$full = "Zapline-$Version-full.nupkg"
$delta = "Zapline-$Version-delta.nupkg"
foreach ($f in 'Zapline-win-Setup.exe', 'Zapline-win-Portable.zip', $full, 'releases.win.json') {
  if (-not (Test-Path -LiteralPath (Join-Path $Dir $f) -PathType Leaf)) { throw "The release folder lacks $f" }
}
if ($RequireDelta -and -not (Test-Path -LiteralPath (Join-Path $Dir $delta) -PathType Leaf)) { throw "The release folder lacks $delta" }
foreach ($dll in 'libmpv-2.dll', 'vulkan-1.dll') {
  if (Get-ChildItem -LiteralPath $Dir -Filter $dll -File -Recurse) { throw "The release folder must not contain $dll" }
}

$feed = Get-Content -LiteralPath (Join-Path $Dir 'releases.win.json') -Raw | ConvertFrom-Json
$assets = @($feed.Assets)
$listed = @($full) + $(if (Test-Path -LiteralPath (Join-Path $Dir $delta)) { @($delta) } else { @() })
foreach ($name in $listed) {
  $matches = @($assets | Where-Object { $_.FileName -eq $name })
  if ($matches.Count -ne 1) { throw "releases.win.json must list $name exactly once" }
  $asset = $matches[0]
  $file = Get-Item -LiteralPath (Join-Path $Dir $name)
  $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
  if ($hash -ne $asset.SHA256) { throw "releases.win.json's SHA-256 for $name doesn't match the file" }
  if ([long]$asset.Size -ne $file.Length -or $file.Length -eq 0) { throw "releases.win.json's size for $name doesn't match" }
  "listed: $name ($($file.Length) bytes)"
}

if ($WriteSums) {
  $files = @('Zapline-win-Setup.exe', 'Zapline-win-Portable.zip') + $listed
  $lines = foreach ($name in $files) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $Dir $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $name"
  }
  [System.IO.File]::WriteAllText((Join-Path $Dir 'SHA256SUMS.txt'), (($lines -join "`n") + "`n"), [System.Text.Encoding]::ASCII)
  Get-Content -LiteralPath (Join-Path $Dir 'SHA256SUMS.txt')
}
'Release files OK'
