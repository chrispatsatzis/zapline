# Tiny loopback HTTP server for the demo root (captures only):
#   /logo/N.png   a generated logo: square, wide, small or 16:9, opaque or transparent, varying colours
#   /missing/N.png  404, so the monogram fallback shows
#   /playlist.m3u   the -Playlist file (for the onboarding "M3U link" capture)
#   /guide.xml.gz, /guide-cut.xml.gz  the -GuideDir demo guide (make-demo-root.ps1 -Guide)
# Single-threaded, Connection: close, 127.0.0.1 only. Stop it with Stop-Process.
param([int]$Port = 8799, [string]$Playlist = '', [string]$GuideDir = '')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$colors = '#E53935', '#1E88E5', '#43A047', '#FB8C00', '#8E24AA', '#00897B', '#3949AB', '#F4511E'
$sizes = @(256, 256), @(400, 160), @(160, 160), @(320, 180)

function Logo([int]$i) {
  $w, $h = $sizes[$i % $sizes.Count]
  $bmp = New-Object System.Drawing.Bitmap $w, $h, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
  $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
  $color = [System.Drawing.ColorTranslator]::FromHtml($colors[$i % $colors.Count])
  if ($i % 3 -eq 0) { $g.Clear([System.Drawing.Color]::Transparent); $brush = New-Object System.Drawing.SolidBrush $color }
  else { $g.Clear($color); $brush = [System.Drawing.Brushes]::White }
  $font = New-Object System.Drawing.Font 'Segoe UI', ([float]($h / 3.2)), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
  $fmt = New-Object System.Drawing.StringFormat
  $fmt.Alignment = [System.Drawing.StringAlignment]::Center
  $fmt.LineAlignment = [System.Drawing.StringAlignment]::Center
  $g.DrawString("TV$($i % 100)", $font, $brush, (New-Object System.Drawing.RectangleF 0, 0, $w, $h), $fmt)
  $g.Dispose()
  $ms = New-Object System.IO.MemoryStream
  $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
  , $ms.ToArray() # the comma keeps the byte[] whole instead of unrolling it
}

$listener = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), $Port
$listener.Start()
Write-Host "demo logo server on http://127.0.0.1:$Port/"
while ($true) {
  $client = $listener.AcceptTcpClient()
  try {
    $stream = $client.GetStream()
    $reader = New-Object System.IO.StreamReader $stream, ([System.Text.Encoding]::ASCII), $false, 1024, $true
    $request = $reader.ReadLine()
    while ($true) { $line = $reader.ReadLine(); if ([string]::IsNullOrEmpty($line)) { break } }
    $path = if ($request) { $request.Split(' ')[1] } else { '/' }
    $status = '200 OK'; $type = 'image/png'
    if ($path -match '^/logo/(\d+)\.png$') { $body = Logo ([int]$Matches[1]) }
    elseif ($path -eq '/playlist.m3u' -and $Playlist) { $body = [System.IO.File]::ReadAllBytes($Playlist); $type = 'audio/x-mpegurl' }
    elseif ($path -match '^/(guide|guide-cut)\.xml\.gz$' -and $GuideDir) { $body = [System.IO.File]::ReadAllBytes("$GuideDir\$($Matches[1]).xml.gz"); $type = 'application/gzip' }
    else { $body = [byte[]]@(); $status = '404 Not Found'; $type = 'text/plain' }
    $head = [System.Text.Encoding]::ASCII.GetBytes("HTTP/1.1 $status`r`nContent-Type: $type`r`nContent-Length: $($body.Length)`r`nConnection: close`r`n`r`n")
    $stream.Write($head, 0, $head.Length)
    if ($body.Length -gt 0) { $stream.Write($body, 0, $body.Length) }
    $stream.Flush()
  }
  catch { Write-Host "request failed: $_" }
  finally { $client.Close() }
}
