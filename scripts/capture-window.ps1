# Zapline window capture/drive helper for the M2 visual review. Touches ONLY the windows of the Zapline
# process this script starts:
#   - PrintWindow(PW_RENDERFULLCONTENT) of that process's own top-level windows (the main window plus any open
#     popup, flyout or menu window), composited at their offsets. Never the desktop or a screen device context.
#   - PostMessage of key/mouse messages to the main HWND. Never global input: nothing is injected into the system
#     input queue and the real cursor never moves. Posted Ctrl/Shift are invisible to GetKeyboardState, so modified
#     shortcuts can't be driven (use the context menu or UIA instead).
#   The Task 11 verify greps this file for the global-input and desktop-capture API names; keep them out of it.
#   - UI Automation on that window's own elements; MoveWindow on that HWND for the minimum-size check.
# Never script real credentials: 'set:' refuses user/password fields unless the value is the literal 'demo', and server, URL and guide address
# fields unless the value is a http://127.0.0.1 loopback address.
#
# Steps, separated by ';':
#   wait:MS  shot:NAME  key:NAME[*N]  click:FX,FY  rclick:FX,FY  move:FX,FY  clickid:ID  invoke:ID  focus:ID
#   set:ID=TEXT  invokename:NAME  select:LISTID=ITEMNAME  log:ID  until:ID[:MS]  untilrows[:MS]  untilname:ID=TEXT[:MS]
#   untilpaint[:MS]  resize:WxH  close
# untilrows asks UIA, which makes the app build its automation tree (and waits for its UI thread), so it overstates
# launch -> rows. untilpaint looks at the window's own pixels instead (PrintWindow of the channel column) and
# returns as soon as channel names are painted: the figure to quote for launch -> rows.
# FX,FY are fractions of the client area. ID is an AutomationId (the x:Name in XAML).
param(
  [Parameter(Mandatory = $true)][string]$Exe,
  [Parameter(Mandatory = $true)][string]$Steps,
  [string]$Out = 'C:\dev\zapline\artifacts\m2-review',
  [string]$Prefix = 'cap',
  [string[]]$AppArgs = @()
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type -ReferencedAssemblies System.Drawing @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class ZW {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr h, ref POINT p);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int hh, bool repaint);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  // Counts bright pixels (any channel > thr) on a coarse grid of a 32bpp bitmap region: a cheap "has it painted yet" probe.
  public static int BrightCount(System.Drawing.Bitmap bmp, int x0, int y0, int x1, int y1, int stepX, int stepY, int thr) {
    var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
    int n = 0;
    try {
      for (int y = y0; y < y1 && y < bmp.Height; y += stepY)
        for (int x = x0; x < x1 && x < bmp.Width; x += stepX) {
          int v = System.Runtime.InteropServices.Marshal.ReadInt32(data.Scan0, y * data.Stride + x * 4);
          if (((v >> 16) & 255) > thr || ((v >> 8) & 255) > thr || (v & 255) > thr) n++;
        }
    } finally { bmp.UnlockBits(data); }
    return n;
  }
  // Visible top-level windows of one process, topmost first.
  public static IntPtr[] ProcessWindows(uint pid) {
    var list = new List<IntPtr>();
    EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid && IsWindowVisible(h)) list.Add(h); return true; }, IntPtr.Zero);
    return list.ToArray();
  }
}
'@
[void][ZW]::SetProcessDPIAware()
New-Item -ItemType Directory -Force -Path $Out | Out-Null
$log = Join-Path $Out "$Prefix-log.txt"
Set-Content $log ''
$clock = [System.Diagnostics.Stopwatch]::StartNew()
function Log($m) { $line = '{0,7} ms  {1}' -f $clock.ElapsedMilliseconds, $m; Add-Content $log $line; Write-Host $line }

function Capture($h, $name) {
  $main = New-Object ZW+RECT; [void][ZW]::GetWindowRect($h, [ref]$main)
  $others = @([ZW]::ProcessWindows([uint32]$proc.Id) | Where-Object { $_ -ne $h })
  [array]::Reverse($others)
  # The picture covers the main window and any open popup, flyout or menu of this process, even where one hangs out past the window edge.
  $l = $main.L; $t = $main.T; $r = $main.R; $b = $main.B
  foreach ($w in $others) {
    $q = New-Object ZW+RECT; [void][ZW]::GetWindowRect($w, [ref]$q)
    if ($q.R - $q.L -le 0 -or $q.B - $q.T -le 0) { continue }
    $l = [math]::Min($l, $q.L); $t = [math]::Min($t, $q.T); $r = [math]::Max($r, $q.R); $b = [math]::Max($b, $q.B)
  }
  $bmp = New-Object System.Drawing.Bitmap ($r - $l), ($b - $t)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $count = 0
  foreach ($w in @($h) + @($others)) {
    $q = New-Object ZW+RECT; [void][ZW]::GetWindowRect($w, [ref]$q)
    $ww = $q.R - $q.L; $wh = $q.B - $q.T
    if ($ww -le 0 -or $wh -le 0) { continue }
    $part = New-Object System.Drawing.Bitmap $ww, $wh
    $pg = [System.Drawing.Graphics]::FromImage($part); $dc = $pg.GetHdc()
    $ok = [ZW]::PrintWindow($w, $dc, 2)
    $pg.ReleaseHdc($dc); $pg.Dispose()
    if ($ok) { $g.DrawImage($part, $q.L - $l, $q.T - $t); $count++ }
    $part.Dispose()
  }
  $g.Dispose()
  $path = Join-Path $Out "$Prefix-$name.png"
  $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
  Log "shot $name windows=$count -> $path"
}

# name = virtual key, scan code, extended-key flag
$Keys = @{
  Up = 0x26, 0x48, 1; Down = 0x28, 0x50, 1; Left = 0x25, 0x4B, 1; Right = 0x27, 0x4D, 1; PageUp = 0x21, 0x49, 1; PageDown = 0x22, 0x51, 1
  Home = 0x24, 0x47, 1; End = 0x23, 0x4F, 1; Apps = 0x5D, 0x5D, 1; Enter = 0x0D, 0x1C, 0; Esc = 0x1B, 0x01, 0
  A = 0x41, 0x1E, 0; M = 0x4D, 0x32, 0; Add = 0x6B, 0x4E, 0; Subtract = 0x6D, 0x4A, 0; OemPlus = 0xBB, 0x0D, 0; OemMinus = 0xBD, 0x0C, 0
  Space = 0x20, 0x39, 0; Back = 0x08, 0x0E, 0; Tab = 0x09, 0x0F, 0; F = 0x46, 0x21, 0; I = 0x49, 0x17, 0; R = 0x52, 0x13, 0; S = 0x53, 0x1F, 0
  D0 = 0x30, 0x0B, 0; D1 = 0x31, 0x02, 0; D2 = 0x32, 0x03, 0; D3 = 0x33, 0x04, 0; D4 = 0x34, 0x05, 0
  D5 = 0x35, 0x06, 0; D6 = 0x36, 0x07, 0; D7 = 0x37, 0x08, 0; D8 = 0x38, 0x09, 0; D9 = 0x39, 0x0A, 0
}
function Key($h, $name) {
  $k = $Keys[$name]; if ($null -eq $k) { throw "unknown key '$name'" }
  $l = 1 -bor ($k[1] -shl 16); if ($k[2]) { $l = $l -bor (1 -shl 24) }
  [void][ZW]::PostMessage($h, 0x100, [IntPtr]$k[0], [IntPtr]$l)
  Start-Sleep -Milliseconds 40
  [void][ZW]::PostMessage($h, 0x101, [IntPtr]$k[0], [IntPtr]([long]$l -bor (1 -shl 30) -bor 0x80000000L))
}
function ClientPoint($h, [string]$arg) {
  $f = $arg.Split(','); $r = New-Object ZW+RECT; [void][ZW]::GetClientRect($h, [ref]$r)
  $x = [int](($r.R - $r.L) * [double]::Parse($f[0], [cultureinfo]::InvariantCulture))
  $y = [int](($r.B - $r.T) * [double]::Parse($f[1], [cultureinfo]::InvariantCulture))
  [IntPtr](($y -shl 16) -bor $x)
}
function Mouse($h, [IntPtr]$point, [int]$down, [int]$button) {
  [void][ZW]::PostMessage($h, 0x200, [IntPtr]::Zero, $point)
  [void][ZW]::PostMessage($h, $down, [IntPtr]$button, $point); Start-Sleep -Milliseconds 30
  [void][ZW]::PostMessage($h, $down + 1, [IntPtr]::Zero, $point); Start-Sleep -Milliseconds 60
}

$AE = [System.Windows.Automation.AutomationElement]
$TS = [System.Windows.Automation.TreeScope]
function Find($id) { if ($null -eq $script:root) { $script:root = $AE::FromHandle($hwnd) }; $script:root.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, $id))) }
function Need($id) { $e = Find $id; if ($null -eq $e) { throw "no element '$id'" }; $e }
function ElementPoint($h, $e) {
  $b = $e.Current.BoundingRectangle
  $pt = New-Object ZW+POINT; $pt.X = [int]($b.X + $b.Width / 2); $pt.Y = [int]($b.Y + $b.Height / 2)
  [void][ZW]::ScreenToClient($h, [ref]$pt)
  [IntPtr](($pt.Y -shl 16) -bor $pt.X)
}
function FirstRow() {
  $list = Find 'ChannelList'; if ($null -eq $list) { return $null }
  $cond = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
  foreach ($item in $list.FindAll($TS::Descendants, $cond)) { if ($item.Current.Name) { return $item } }
  $null
}
# True once the channel column shows rows: bright pixels (names, logos) where only dark skeleton/background was before.
function RowsPainted($h) {
  $r = New-Object ZW+RECT; [void][ZW]::GetWindowRect($h, [ref]$r)
  $w = $r.R - $r.L; $hh = $r.B - $r.T
  if ($w -le 0 -or $hh -le 0) { return $false }
  $bmp = New-Object System.Drawing.Bitmap $w, $hh
  $g = [System.Drawing.Graphics]::FromImage($bmp); $dc = $g.GetHdc()
  $ok = [ZW]::PrintWindow($h, $dc, 2)
  $g.ReleaseHdc($dc); $g.Dispose()
  $bright = 0
  if ($ok) { $bright = [ZW]::BrightCount($bmp, [int]($w * 0.30), [int]($hh * 0.22), [int]($w * 0.52), [int]($hh * 0.95), 3, 6, 140) }
  $bmp.Dispose()
  $bright -gt 40
}
function WaitFor([scriptblock]$cond, [int]$timeout, [string]$what) {
  $sw = [System.Diagnostics.Stopwatch]::StartNew()
  while ($sw.ElapsedMilliseconds -lt $timeout) {
    if (& $cond) { Log "$what after $($sw.ElapsedMilliseconds) ms (since launch $($clock.ElapsedMilliseconds) ms)"; return }
    Start-Sleep -Milliseconds 50
  }
  throw "timeout waiting for $what"
}
function Timeout([string]$ms, [int]$fallback) { if ($ms) { [int]$ms } else { $fallback } }

$launch = @($AppArgs)
$clock.Restart() # the launch -> X figures include process creation
$proc = if ($launch.Count -gt 0) { Start-Process -FilePath $Exe -ArgumentList $launch -PassThru } else { Start-Process -FilePath $Exe -PassThru }
Log "started pid=$($proc.Id) $Exe $($launch -join ' ')"
$hwnd = [IntPtr]::Zero
for ($i = 0; $i -lt 150 -and $hwnd -eq [IntPtr]::Zero; $i++) { Start-Sleep -Milliseconds 100; $proc.Refresh(); $hwnd = $proc.MainWindowHandle }
if ($hwnd -eq [IntPtr]::Zero) { throw 'no main window' }
Log "main window hwnd=$hwnd"
$root = $null # UIA is connected on first use (the connection itself makes the app build its automation tree)
try {
  :steps foreach ($raw in $Steps.Split(';')) {
    $step = $raw.Trim(); if (-not $step) { continue }
    $cmd, $arg = $step.Split(':', 2)
    switch ($cmd) {
      'wait' { Start-Sleep -Milliseconds ([int]$arg) }
      'shot' { Capture $hwnd $arg }
      'key' {
        $name, $n = $arg.Split('*')
        for ($i = 0; $i -lt (Timeout $n 1); $i++) { Key $hwnd $name; Start-Sleep -Milliseconds 60 }
      }
      'click' { Mouse $hwnd (ClientPoint $hwnd $arg) 0x201 1 }
      'rclick' { Mouse $hwnd (ClientPoint $hwnd $arg) 0x204 2 }
      'move' { [void][ZW]::PostMessage($hwnd, 0x200, [IntPtr]::Zero, (ClientPoint $hwnd $arg)) }
      'clickid' { Mouse $hwnd (ElementPoint $hwnd (Need $arg)) 0x201 1 }
      'invoke' { (Need $arg).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
      'invokename' { # a button without an AutomationId (the flyout's Save), found by its Name
        if ($null -eq $script:root) { $script:root = $AE::FromHandle($hwnd) }
        $e = $script:root.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $arg)))
        if ($null -eq $e) { throw "no element named '$arg'" }
        $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
      }
      'focus' { (Need $arg).SetFocus() }
      'set' {
        $id, $text = $arg.Split('=', 2)
        if (($id -match 'Password|User' -and $text -ne 'demo') -or ($id -match 'GuideAddress|Server|Url' -and $text -notmatch '^http://127\.0\.0\.1:\d+/')) { throw "refusing to script a credential into '$id'" }
        $target = Need $id
        $pattern = $null
        if ($target.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) { $pattern.SetValue($text) }
        else { $target.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern).SetValue([double]::Parse($text, [cultureinfo]::InvariantCulture)) } # numeric boxes
      }
      'select' {
        $id, $name = $arg.Split('=', 2)
        $item = (Need $id).FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $name)))
        if ($null -eq $item) { throw "no item '$name' in '$id'" }
        $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
      }
      'log' { $e = Find $arg; Log "$arg = [$(if ($e) { $e.Current.Name } else { '<absent>' })]" }
      'until' {
        $id, $ms = $arg.Split(':')
        WaitFor { $e = Find $id; $null -ne $e -and -not $e.Current.IsOffscreen } (Timeout $ms 10000) "until $id"
      }
      'untilrows' { WaitFor { $null -ne (FirstRow) } (Timeout $arg 30000) 'first channel row' }
      'untilpaint' { WaitFor { RowsPainted $hwnd } (Timeout $arg 30000) 'channel rows painted' }
      'untilname' {
        $spec, $ms = $arg.Split(':'); $id, $text = $spec.Split('=', 2)
        WaitFor { $e = Find $id; $null -ne $e -and $e.Current.Name -like "*$text*" } (Timeout $ms 10000) "until $id ~ $text"
      }
      'resize' {
        $w, $hh = $arg.Split('x'); $r = New-Object ZW+RECT; [void][ZW]::GetWindowRect($hwnd, [ref]$r)
        [void][ZW]::MoveWindow($hwnd, $r.L, $r.T, [int]$w, [int]$hh, $true)
      }
      'close' { break steps }
      default { throw "unknown step '$step'" }
    }
  }
}
finally {
  [void][ZW]::PostMessage($hwnd, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
  if ($proc.WaitForExit(10000)) { Log "exited code=$($proc.ExitCode)" } else { Log 'did not exit in 10 s; killing'; $proc.Kill() }
}
