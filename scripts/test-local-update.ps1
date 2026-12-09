# M5 local update test (spec §9, §8 "Updates"). Never touches the installed Zapline, the user's roaming data folder or the network beyond
# 127.0.0.1, and never runs Setup.exe:
#   1. packs 0.2.0-local.1 and 0.2.0-local.2 with test hooks (local.2 gets a delta against local.1);
#   2. extracts local.1's PORTABLE zip into artifacts\m5-update\<scenario> with a demo source and a sentinel file;
#   3. first run: the engine window downloads the pinned archives from scripts\test-file-server.ps1 (loopback, local copies);
#   4. the updater reads the local.2 folder as its feed (ZAPLINE_TEST_UPDATE_FEED); the quiet check runs after 2 s;
#   5. through Zapline's own window (UI Automation and a targeted window message): notice, consent, Download,
#      then "Restart to update" (scenario Restart) or closing the window (scenario OnClose);
#   6. checks: version 2 runs (file version and Settings → About), engine\ is byte-identical and wasn't downloaded again,
#      data\ (settings and the sentinel) is unchanged.
# Window captures (-CaptureDir) use PrintWindow on this script's own Zapline windows only. No global input, no desktop capture.
param(
  [ValidateSet('Restart', 'OnClose', 'Both')][string]$Scenario = 'Both',
  [string]$Work = '',
  [string]$CaptureDir = '',
  [int]$Port = 8797,
  [switch]$SkipPack,
  [switch]$Keep
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (-not $Work) { $Work = Join-Path $repo 'artifacts\m5-update' }
$Work = [IO.Path]::GetFullPath($Work)
if ((Split-Path -Parent $Work) -ne (Join-Path $repo 'artifacts') -or (Split-Path -Leaf $Work) -notlike 'm5-*') {
  throw 'Use an m5-* work folder directly inside this checkout''s artifacts directory.'
}
$v1 = '0.2.0-local.1'; $v2 = '0.2.0-local.2'
$rel1 = Join-Path $repo "artifacts\release\$v1"; $rel2 = Join-Path $repo "artifacts\release\$v2"
$archives = Join-Path $repo 'artifacts\m5-archive'

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type -ReferencedAssemblies System.Drawing @'
using System; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class LU {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr h, ref POINT p);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  public static IntPtr[] Windows(uint pid) {
    var list = new List<IntPtr>();
    EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid && IsWindowVisible(h)) list.Add(h); return true; }, IntPtr.Zero);
    return list.ToArray();
  }
}
'@
[void][LU]::SetProcessDPIAware()
$AE = [System.Windows.Automation.AutomationElement]; $TS = [System.Windows.Automation.TreeScope]
$clock = [System.Diagnostics.Stopwatch]::StartNew()
function Log($m) { Write-Host ('{0,7} ms  {1}' -f $clock.ElapsedMilliseconds, $m) }
function Fail($m) { throw "LOCAL UPDATE TEST FAILED: $m" }

function Invoke-Script([string]$path, [string[]]$arguments) {
  & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $path @arguments
  if ($LASTEXITCODE -ne 0) { Fail "$(Split-Path -Leaf $path) exited with $LASTEXITCODE" }
}

# --- 1. Packages -------------------------------------------------------------------------------------------------------
if (-not $SkipPack) {
  foreach ($d in $rel1, $rel2) { if (Test-Path $d) { Remove-Item -Recurse -Force $d } }
  Invoke-Script (Join-Path $repo 'scripts\package-windows.ps1') @('-Version', $v1, '-TestHooks')
  New-Item -ItemType Directory -Force $rel2 | Out-Null
  # The delta base: local.1's full package and feed in local.2's output folder, as the workflow's `vpk download github` does.
  Copy-Item (Join-Path $rel1 "Zapline-$v1-full.nupkg"), (Join-Path $rel1 'releases.win.json') $rel2
  Invoke-Script (Join-Path $repo 'scripts\package-windows.ps1') @('-Version', $v2, '-TestHooks')
}
Invoke-Script (Join-Path $repo 'scripts\check-release-files.ps1') @('-Dir', $rel2, '-Version', $v2, '-RequireDelta')
$feed = $rel2
Log "feed: $feed ($((Get-ChildItem $feed -File | ForEach-Object Name) -join ', '))"

# --- helpers -----------------------------------------------------------------------------------------------------------
function Find-Element($proc, [string]$id) {
  foreach ($h in [LU]::Windows([uint32]$proc.Id)) {
    try {
      $e = $AE::FromHandle($h).FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, $id)))
      if ($e -and -not $e.Current.IsOffscreen) { return $e }
    } catch { }
  }
  return $null
}
function Wait-Element($proc, [string]$id, [int]$ms = 60000) {
  $sw = [System.Diagnostics.Stopwatch]::StartNew()
  while ($sw.ElapsedMilliseconds -lt $ms) {
    if ($proc.HasExited) { Fail "Zapline exited (code $($proc.ExitCode)) while waiting for $id" }
    $e = Find-Element $proc $id
    if ($e) { return $e }
    Start-Sleep -Milliseconds 250
  }
  Fail "timeout waiting for $id"
}
function Activate($e) {
  $p = $null
  if ($e.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$p)) { $p.Invoke(); return }
  if ($e.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p)) { $p.Select(); return }
  if ($e.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$p)) { $p.Toggle(); return }
  Fail "$($e.Current.AutomationId) can't be invoked"
}
function Shot($proc, [string]$name) {
  if (-not $CaptureDir) { return }
  New-Item -ItemType Directory -Force $CaptureDir | Out-Null
  $proc.Refresh(); $h = $proc.MainWindowHandle
  if ($h -eq [IntPtr]::Zero) { return }
  $r = New-Object LU+RECT; [void][LU]::GetWindowRect($h, [ref]$r)
  $bmp = New-Object System.Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T)
  $g = [System.Drawing.Graphics]::FromImage($bmp); $dc = $g.GetHdc()
  [void][LU]::PrintWindow($h, $dc, 2)
  $g.ReleaseHdc($dc); $g.Dispose()
  $path = Join-Path $CaptureDir "update-$name.png"
  $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
  Log "shot $path"
}
function Close-Zapline($proc) {
  $proc.Refresh()
  [void][LU]::PostMessage($proc.MainWindowHandle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero) # WM_CLOSE to its own window
  if (-not $proc.WaitForExit(30000)) { Fail "Zapline $($proc.Id) didn't close" }
}
function Under($root) {
  @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) })
}
function Hashes($dir) {
  Get-ChildItem -LiteralPath $dir -File | Sort-Object Name | ForEach-Object { "$($_.Name)=$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)" }
}
function Version-Of($root) { try { [string](Get-Item (Join-Path $root 'current\Zapline.exe')).VersionInfo.ProductVersion } catch { '' } } # '' while Velopack swaps current\
function Check-About($proc, [string]$expected) {
  # SelectionItem.Select on the Settings radio button selects it without running its navigation command.
  $bounds = (Wait-Element $proc 'SettingsNav' 60000).Current.BoundingRectangle
  $proc.Refresh()
  $window = $proc.MainWindowHandle
  $point = New-Object LU+POINT
  $point.X = [int]($bounds.X + $bounds.Width / 2)
  $point.Y = [int]($bounds.Y + $bounds.Height / 2)
  if (-not [LU]::ScreenToClient($window, [ref]$point)) { Fail 'could not locate the Settings button' }
  $coordinates = [IntPtr](($point.Y -shl 16) -bor $point.X)
  [void][LU]::PostMessage($window, 0x200, [IntPtr]::Zero, $coordinates)
  [void][LU]::PostMessage($window, 0x201, [IntPtr]1, $coordinates)
  Start-Sleep -Milliseconds 30
  [void][LU]::PostMessage($window, 0x202, [IntPtr]::Zero, $coordinates)
  $sections = Wait-Element $proc 'SectionIndex' 10000
  $aboutSection = $sections.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, 'About')))
  if (-not $aboutSection) { Fail 'Settings has no About section' }
  Activate $aboutSection
  $about = Wait-Element $proc 'AboutVersion' 30000
  if ($about.Current.Name -ne "Zapline $expected") { Fail "About says '$($about.Current.Name)', expected 'Zapline $expected'" }
  Log "About: $($about.Current.Name)"
}

# --- 2. One scenario ---------------------------------------------------------------------------------------------------
function Run-Scenario([string]$name) {
  $root = Join-Path $Work $name
  if (Under $root) { Fail "processes are still running under $root" }
  if (Test-Path $root) { Remove-Item -Recurse -Force $root }
  Expand-Archive (Join-Path $rel1 'Zapline-win-Portable.zip') $root
  if (-not (Test-Path (Join-Path $root 'Update.exe'))) { Fail 'the portable zip has no Update.exe' }
  # Without the marker Zapline would use the user's roaming data folder: stop before anything starts.
  if (-not (Test-Path -LiteralPath (Join-Path $root '.portable'))) { Fail 'the portable zip has no .portable marker' }
  $data = Join-Path $root 'data'
  New-Item -ItemType Directory -Force $data | Out-Null
  $m3u = Join-Path $root 'demo.m3u'
  $lines = @('#EXTM3U')
  foreach ($i in 1..12) { $lines += "#EXTINF:-1 group-title=`"Demo`",Demo $i"; $lines += 'av://lavfi:testsrc2=size=1280x720:rate=25' }
  [System.IO.File]::WriteAllLines($m3u, $lines)
  $settings = [ordered]@{
    version = 1; activeProfileId = 'demo'
    profiles = @([ordered]@{ id = 'demo'; name = 'Demo TV'; kind = 'M3uFile'; m3uFilePath = $m3u; userAgent = 'Zapline/0.2'; liveFormat = 'Ts'; refreshHours = 24 })
    window = [ordered]@{ x = 80; y = 60; width = 1360; height = 820; maximized = $false }
  }
  [System.IO.File]::WriteAllText((Join-Path $data 'settings.json'), ($settings | ConvertTo-Json -Depth 5), (New-Object System.Text.UTF8Encoding $false))
  $sentinel = Join-Path $data 'm5-sentinel.txt'
  Set-Content -LiteralPath $sentinel "M5 local update test $name $(Get-Date -Format o)"
  $sentinelText = Get-Content -LiteralPath $sentinel -Raw

  # The engine comes from the loopback server: the pinned archives, kept from Task 3 / Task 4.
  $lock = Get-Content (Join-Path $repo 'lib\libmpv.lock.json') -Raw | ConvertFrom-Json
  foreach ($f in $lock.file, $lock.vulkanLoader.file) { if (-not (Test-Path (Join-Path $archives $f))) { Fail "missing local archive $f" } }
  $lock.url = "http://127.0.0.1:$Port/$($lock.file)"
  $lock.vulkanLoader.url = "http://127.0.0.1:$Port/$($lock.vulkanLoader.file)"
  $testLock = Join-Path $Work "$name-engine.lock.json"
  $lock | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $testLock -Encoding UTF8
  $requests = Join-Path $Work "$name-requests.log"
  [IO.File]::WriteAllText($requests, '')
  $serverArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $repo 'scripts\test-file-server.ps1'), '-Root', $archives, '-Port', $Port, '-Log', $requests)
  if ($CaptureDir) { $serverArgs += @('-BytesPerSecond', 8000000) } # slow enough to capture the progress bar
  $server = Start-Process powershell.exe -ArgumentList $serverArgs -PassThru -WindowStyle Hidden
  $env:ZAPLINE_TEST_ENGINE_LOCK = $testLock
  $env:ZAPLINE_TEST_UPDATE_FEED = $feed
  $env:ZAPLINE_TEST_UPDATE_DELAY_MS = '2000'
  $started = @()
  try {
    # First run: the engine window, then the main window.
    $p = Start-Process (Join-Path $root 'current\Zapline.exe') -PassThru; $started += $p
    $download = Wait-Element $p 'EngineDownloadButton' 30000
    Shot $p 'engine-ready'
    Activate $download
    if ($CaptureDir) { [void](Wait-Element $p 'EngineProgress' 10000); Start-Sleep -Milliseconds 1500; Shot $p 'engine-progress' }
    $notice = Wait-Element $p 'UpdateDownloadButton' 180000
    $text = (Wait-Element $p 'UpdateNoticeText' 5000).Current.Name
    if ($text -ne "Zapline $v2 is available") { Fail "notice says '$text'" }
    Log "notice: $text"
    Shot $p 'notice-available'
    $engine = Join-Path $root 'engine'
    $engineBefore = Hashes $engine
    if (@($engineBefore).Count -ne 4) { Fail "engine\ has $(@($engineBefore).Count) files, expected 4" }

    # Consent: nothing of version 2 is downloaded before Download (decision 4), even after waiting.
    Start-Sleep -Seconds 5
    $packages = Join-Path $root 'packages'
    if (Test-Path $packages) {
      $early = @(Get-ChildItem $packages -File | Where-Object { $_.Name -like "*$v2*" })
      if ($early) { Fail "downloaded before consent: $($early.Name -join ', ')" }
    }
    Log 'consent: nothing downloaded before Download'

    Activate $notice
    $restart = Wait-Element $p 'UpdateRestartButton' 120000
    Shot $p 'notice-ready'
    $got = @(Get-ChildItem $packages -File | Where-Object { $_.Name -like "*$v2*" } | ForEach-Object Name)
    if (-not $got) { Fail 'Download finished but packages\ has nothing of version 2' }
    Log "downloaded: $($got -join ', ')"

    $oldId = $p.Id
    if ($name -eq 'Restart') {
      Activate $restart
      if (-not $p.WaitForExit(60000)) { Fail 'Zapline did not exit after Restart to update' }
      Log "old process $oldId exited with $($p.ExitCode)"
      $sw = [System.Diagnostics.Stopwatch]::StartNew(); $new = $null
      while (-not $new -and $sw.ElapsedMilliseconds -lt 90000) {
        $new = Under $root | Where-Object { $_.ProcessName -eq 'Zapline' -and $_.Id -ne $oldId } | Select-Object -First 1
        if (-not $new) { Start-Sleep -Milliseconds 500 }
      }
      if (-not $new) { Fail 'Zapline did not come back after the update' }
      $started += $new
    } else {
      Close-Zapline $p
      Log "closed $oldId; waiting for the update to apply"
      $sw = [System.Diagnostics.Stopwatch]::StartNew()
      while (-not (Version-Of $root).StartsWith($v2) -and $sw.ElapsedMilliseconds -lt 90000) { Start-Sleep -Milliseconds 500 }
      while ((Under $root).Count -gt 0 -and $sw.ElapsedMilliseconds -lt 120000) { Start-Sleep -Milliseconds 500 }
      if (Under $root | Where-Object { $_.ProcessName -eq 'Zapline' }) { Fail 'applying on close must not start Zapline' }
      $new = Start-Process (Join-Path $root 'current\Zapline.exe') -PassThru; $started += $new
    }

    $version = Version-Of $root
    if (-not $version.StartsWith($v2)) { Fail "current\Zapline.exe is $version, expected $v2" }
    Log "current\Zapline.exe: $version"
    [void](Wait-Element $new 'SettingsNav' 60000)
    if (Find-Element $new 'EngineDownloadButton') { Fail 'the engine window opened again after the update' }
    Check-About $new $v2
    Shot $new 'about-after-update'

    $engineAfter = Hashes $engine
    if (($engineBefore -join ';') -ne ($engineAfter -join ';')) { Fail "engine\ changed:`n$($engineBefore -join "`n")`n--`n$($engineAfter -join "`n")" }
    $requestCount = @(Get-Content $requests).Count
    if ($requestCount -ne 2) { Fail "the engine server saw $requestCount requests, expected 2 (first run only)" }
    if ((Get-Content -LiteralPath $sentinel -Raw) -ne $sentinelText) { Fail 'data\m5-sentinel.txt changed' }
    if (-not (Select-String -LiteralPath (Join-Path $data 'settings.json') -SimpleMatch '"Demo TV"' -Quiet)) { Fail 'the demo source is gone from data\settings.json' }
    Log 'engine\ unchanged, no second engine download, data\ unchanged'
    Close-Zapline $new
    "SCENARIO $name`: PASS"
  } finally {
    foreach ($k in 'ZAPLINE_TEST_ENGINE_LOCK', 'ZAPLINE_TEST_UPDATE_FEED', 'ZAPLINE_TEST_UPDATE_DELAY_MS') { Remove-Item "Env:\$k" -ErrorAction SilentlyContinue }
    if (-not $server.HasExited) { Stop-Process -Id $server.Id }
    # Only what this scenario started, or what runs from its own folder (Velopack's Update.exe, the restarted Zapline).
    foreach ($proc in @($started) + @(Under $root)) { if ($proc -and -not $proc.HasExited) { $proc.Kill(); [void]$proc.WaitForExit(10000) } }
  }
  if (-not $Keep) { Remove-Item -Recurse -Force $root }
}

New-Item -ItemType Directory -Force $Work | Out-Null
"other Zapline processes (left alone): $((Get-Process Zapline -ErrorAction SilentlyContinue | ForEach-Object { "$($_.Id) $($_.Path)" }) -join '; ')"
$scenarios = if ($Scenario -eq 'Both') { 'Restart', 'OnClose' } else { @($Scenario) }
foreach ($s in $scenarios) { Run-Scenario $s }
'LOCAL UPDATE TEST: PASS'
