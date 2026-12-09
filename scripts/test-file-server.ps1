# Loopback file server for M5's local checks (first-run engine download, captures): GET /<name> serves <Root>\<name>
# (names only, no folders), anything else is a 404. 127.0.0.1 only, one request at a time, Connection: close.
# -BytesPerSecond throttles the body (so a capture can catch the progress bar); -Log appends one line per request.
# Never serves anything but the files in -Root. Stop it with Stop-Process on the PID its starter recorded.
param(
  [Parameter(Mandatory = $true)][string]$Root,
  [int]$Port = 8797,
  [int]$BytesPerSecond = 0,
  [string]$Log = ''
)
$ErrorActionPreference = 'Stop'
$listener = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), $Port
$listener.Start()
Write-Host "test file server on http://127.0.0.1:$Port/ serving $Root"
$buffer = New-Object byte[] 65536
while ($true) {
  $client = $listener.AcceptTcpClient()
  try {
    $stream = $client.GetStream()
    $reader = New-Object System.IO.StreamReader $stream, ([System.Text.Encoding]::ASCII), $false, 1024, $true
    $request = $reader.ReadLine()
    while ($true) { $line = $reader.ReadLine(); if ([string]::IsNullOrEmpty($line)) { break } }
    $name = if ($request) { [System.Uri]::UnescapeDataString($request.Split(' ')[1].TrimStart('/')) } else { '' }
    $path = Join-Path $Root $name
    $ok = $name -match '^[A-Za-z0-9._-]+$' -and (Test-Path -LiteralPath $path -PathType Leaf)
    if ($Log) { Add-Content -LiteralPath $Log ("{0:O} {1} {2}" -f (Get-Date), $client.Client.RemoteEndPoint, $request) }
    if (-not $ok) {
      $head = [System.Text.Encoding]::ASCII.GetBytes("HTTP/1.1 404 Not Found`r`nContent-Length: 0`r`nConnection: close`r`n`r`n")
      $stream.Write($head, 0, $head.Length)
      continue
    }
    $file = [System.IO.File]::OpenRead($path)
    try {
      $head = [System.Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Type: application/octet-stream`r`nContent-Length: $($file.Length)`r`nConnection: close`r`n`r`n")
      $stream.Write($head, 0, $head.Length)
      $clock = [System.Diagnostics.Stopwatch]::StartNew(); $sent = 0L
      while (($read = $file.Read($buffer, 0, $buffer.Length)) -gt 0) {
        $stream.Write($buffer, 0, $read); $sent += $read
        if ($BytesPerSecond -gt 0) {
          $due = [int](1000.0 * $sent / $BytesPerSecond - $clock.ElapsedMilliseconds)
          if ($due -gt 0) { Start-Sleep -Milliseconds $due }
        }
      }
    } finally { $file.Dispose() }
    $stream.Flush()
  }
  catch { Write-Host "request failed: $_" }
  finally { $client.Close() }
}
