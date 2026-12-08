# M2 user-gate check: is any credential stored in plain text anywhere in a Zapline data root?
# Default (safe for the agent to run): a structural scan that reports counts and file names only, never matched text.
#   - settings.json: every protected* field must be an opaque base64 blob
#   - every file under <Root>\data: Xtream credential paths (/live|movie|series/<u>/<p>/<id>) and username=/password=/token=/auth=/key=
#     query values (token=/auth=/key= not inside the .db files, where catalog logo URLs carry them) that are neither {zl:...} placeholders nor the *** mask that Redact writes
#   - cache\thumbs, cache\posters, cache\backdrops: file names must be hashes, never URL text
# -AskSecrets (for the user only): prompts for the real username and password with hidden input and searches every
#   file for them as UTF-8, UTF-16LE and URL-encoded bytes. The values never leave this PowerShell process.
param([Parameter(Mandatory = $true)][string]$Root, [switch]$AskSecrets)
$ErrorActionPreference = 'Stop'
$data = Join-Path $Root 'data'
# A portable root keeps its data in <Root>\data; an installed Zapline keeps it directly in %APPDATA%\Zapline.
if (-not (Test-Path $data)) {
  if (Test-Path (Join-Path $Root 'settings.json')) { $data = $Root } else { throw "no data folder under $Root" }
}
$latin1 = [System.Text.Encoding]::GetEncoding(28591)
$findings = 0

function ReadBytesShared($path) {
  $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]'ReadWrite, Delete')
  # The leading comma returns the byte[] whole; without it PowerShell unrolls it into millions of objects.
  try { $ms = New-Object System.IO.MemoryStream; $fs.CopyTo($ms); , $ms.ToArray() } finally { $fs.Dispose() }
}

$files = @(Get-ChildItem -Recurse -File $data)
Write-Host "scanning $($files.Count) files under $data"

$settingsPath = Join-Path $data 'settings.json'
if (Test-Path $settingsPath) {
  $json = [System.IO.File]::ReadAllText($settingsPath) | ConvertFrom-Json
  foreach ($p in @($json.profiles)) {
    foreach ($field in 'protectedM3uUrl', 'protectedXtreamUsername', 'protectedXtreamPassword', 'protectedStreamCredentials', 'protectedXmltvUrl') {
      $v = $p.$field
      if ($v -and ($v -notmatch '^[A-Za-z0-9+/=]+$' -or $v -match 'http')) {
        Write-Host "FINDING settings.json: profile '$($p.id)' field $field is not an opaque protected blob"; $findings++
      }
    }
  }
}

# Picture links (…/series/a/b/1234.jpg in a provider's poster field) are catalogue artwork paths, not stream links: the
# structural scan skips them. A provider that puts the account into a picture link is still caught by -AskSecrets.
$kindPath = [regex]'(?i)/(?:live|movie|series)/[^/\s"''{}?#*]+/[^/\s"''{}?#*]+/\d+(?!\d)(?![^\s"''?#]{0,40}\.(?:jpe?g|png|webp|gif|bmp|svg)\b)'
$query = [regex]'(?i)[?&](?:username|password|token|auth|key)=[^&\s"''#{*][^&\s"''#]*'
# Inside the databases only username=/password= count: catalog logo and poster URLs legitimately carry token=/key= query values
# (the guide address and playlist address in sync_state carry the account as username=/password=, which stays covered).
$accountQuery = [regex]'(?i)[?&](?:username|password)=[^&\s"''#{*][^&\s"''#]*'
foreach ($f in $files) {
  $text = $latin1.GetString((ReadBytesShared $f.FullName))
  $isDatabase = $f.Name -match '\.db(-wal|-shm|\.old)?$'
  $n = $kindPath.Matches($text).Count + $(if ($isDatabase) { $accountQuery } else { $query }).Matches($text).Count
  if ($n -gt 0) { Write-Host "FINDING $($f.FullName.Substring($data.Length + 1)): $n credential-shaped URL(s) without placeholders"; $findings++ }
}

# Image caches: a file name must be a hash, never URL text (a poster URL can carry the account). Names only are inspected.
foreach ($dir in 'thumbs', 'posters', 'backdrops') {
  foreach ($root in (Join-Path $data "cache\$dir"), (Join-Path $data "..\cache\$dir")) {
    if (-not (Test-Path $root)) { continue }
    foreach ($f in @(Get-ChildItem -Recurse -File $root)) {
      if ($f.BaseName -notmatch '^[A-Fa-f0-9_-]{16,}$' -or $f.Name -match '(?i)http|username|password|token') {
        Write-Host "FINDING cache\${dir}: a file name that is not a plain hash"; $findings++
      }
    }
  }
}

if ($AskSecrets) {
  $secure = @(
    (Read-Host 'Provider username (input hidden)' -AsSecureString),
    (Read-Host 'Provider password (input hidden)' -AsSecureString))
  foreach ($s in $secure) {
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($s)
    try { $secret = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    if ($secret.Length -lt 3) { Write-Host 'skipped a value shorter than 3 characters (too many false hits)'; continue }
    $needles = @(
      $latin1.GetString([System.Text.Encoding]::UTF8.GetBytes($secret)),
      $latin1.GetString([System.Text.Encoding]::Unicode.GetBytes($secret)),
      $latin1.GetString([System.Text.Encoding]::UTF8.GetBytes([Uri]::EscapeDataString($secret)))) | Select-Object -Unique
    foreach ($f in $files) {
      $text = $latin1.GetString((ReadBytesShared $f.FullName))
      foreach ($needle in $needles) {
        if ($text.IndexOf($needle, [System.StringComparison]::Ordinal) -ge 0) {
          Write-Host "FINDING $($f.FullName.Substring($data.Length + 1)): contains an entered value in plain text"; $findings++; break
        }
      }
    }
    $secret = $null
  }
}

if ($findings -eq 0) { Write-Host 'RESULT: clean'; exit 0 }
Write-Host "RESULT: $findings finding(s)"; exit 1
