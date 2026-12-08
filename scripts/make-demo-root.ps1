# Builds a self-contained portable Zapline folder for captures and timings, without touching %APPDATA%:
#   <Root>\portable.txt, <Root>\app\ (copy of the Release build), <Root>\data\settings.json, <Root>\demo.m3u
# -Empty leaves out the profile (first-run onboarding). Channel URLs are mpv lavfi test sources (no network);
# every 50th channel is unreachable on purpose (reconnect and error states); group 5 has a very long name (ellipsis). Logos come from demo-logo-server.ps1.
# -Guide adds an 8-day XMLTV guide (guide.xml.gz, plus guide-cut.xml.gz cut at 40 %) for the first -GuideChannels channels, named by the playlist's
# url-tvg header and served by demo-logo-server.ps1 -GuideDir <Root>. Every 7th channel has no guide entry, every 10th is matched by name only
# (its guide id differs), every 3rd uses +0100 times.
# -Library adds the M4 demo library for demo-xtream-server.ps1 -Root <Root>: <Root>\library\get_*.json (57,600 live channels in 480 categories,
# 120,000 movies in 900, 12,000 series in 300; names with diacritics, Greek and Cyrillic, very long names, years 1950-2026, ratings some missing,
# every 97th movie without a poster) and <Root>\media\clip.mkv (the one media file every movie and episode plays, written once by the
# DemoMediaTests generator). The Xtream profile itself is NOT written to settings.json: add it in the demo window with "Add a source"
# (http://127.0.0.1:8798, demo / demo) so its secrets are stored exactly as the app stores real ones.
param(
  [Parameter(Mandatory = $true)][string]$Root,
  [string]$Build = 'C:\dev\zapline\src\Zapline.App\bin\Release\net10.0',
  [int]$Count = 25576,
  [int]$Groups = 462,
  [string]$LogoBase = 'http://127.0.0.1:8799',
  [switch]$Empty,
  [switch]$Guide,
  [int]$GuideChannels = 2000,
  [switch]$Library,
  [int]$Movies = 120000,
  [int]$SeriesCount = 12000,
  [int]$LiveCount = 57600
)
$ErrorActionPreference = 'Stop'
if (Test-Path $Root) { Remove-Item -Recurse -Force $Root }
New-Item -ItemType Directory -Force -Path "$Root\app", "$Root\data" | Out-Null
Copy-Item -Recurse -Force "$Build\*" "$Root\app"
Set-Content "$Root\portable.txt" ''

$u = { param($s) [regex]::Unescape($s) }
$countries = 'UK', 'DE', 'FR', 'IT', 'ES', 'NL', 'PL', 'PT', 'GR', 'TR', 'AR', 'US'
$genres = 'News', 'Sports', 'Movies', 'Kids', 'Music', 'Documentary', 'Entertainment', 'Lifestyle', 'Religious', 'Regional', '4K', 'Radio'
$variants = '', ' HD', ' FHD', (& $u ' \u1d3f\u1d2c\u1d42')
$brands = 'Channel One', 'Sky News', 'Euro Sport', 'Cinema Plus', 'Kids Zone', 'Hit Music', 'Discovery World', 'Travel & Living',
  'Arena Sport', 'Nova', 'Rai Uno', 'TVE Internacional', 'France 24', 'DW English', 'TRT World', 'BBC One', 'Das Erste', 'TF1',
  'Canal+ Sport', 'beIN Sports 1', 'CCTV-4', 'NHK World',
  (& $u '\u0395\u03bb\u03bb\u03b7\u03bd\u03b9\u03ba\u03ae \u03a4\u03b7\u03bb\u03b5\u03cc\u03c1\u03b1\u03c3\u03b7'),
  (& $u '\u0420\u043e\u0441\u0441\u0438\u044f 24'),
  (& $u '\u0627\u0644\u062c\u0632\u064a\u0631\u0629'),
  (& $u 'NHK \u7dcf\u5408')
$sources = 'av://lavfi:testsrc2=size=1280x720:rate=25', 'av://lavfi:smptehdbars=size=1920x1080:rate=25',
  'av://lavfi:mandelbrot=size=1280x720:rate=25', 'av://lavfi:rgbtestsrc=size=1280x720:rate=25',
  'av://lavfi:testsrc=size=1920x1080:rate=50'

$names = New-Object string[] $Count
$sb = New-Object System.Text.StringBuilder
[void]$sb.Append($(if ($Guide) { "#EXTM3U url-tvg=`"$LogoBase/guide.xml.gz`"`n" } else { "#EXTM3U`n" }))
for ($i = 0; $i -lt $Count; $i++) {
  $g = $i % $Groups
  $country = $countries[$g % 12]
  $group = '{0} | {1}{2}' -f $country, $genres[[math]::Floor($g / 12) % 12], $variants[[math]::Floor($g / 144) % 4]
  if ($g -eq 5) { $group = 'NL | An Extremely Long Category Name That Must Ellipsize Cleanly In The Narrow Pane' }
  if ($i % 97 -eq 96) { $name = "##### $group #####" }
  elseif ($i % 211 -eq 210) { $name = "${country}: An Extremely Long Channel Name That Keeps Going To Test Ellipsis And Tooltips $i" }
  else { $name = '{0}: {1} {2}' -f $country, $brands[$i % $brands.Count], ([math]::Floor($i / $brands.Count) + 1) }
  $names[$i] = $name
  $logo = switch ($i % 10) { 8 { " tvg-logo=`"$LogoBase/missing/$i.png`"" } 9 { '' } default { " tvg-logo=`"$LogoBase/logo/$i.png`"" } }
  $url = if ($i % 50 -eq 49) { "http://127.0.0.1:9/dead/$i.ts" } else { $sources[$i % $sources.Count] }
  [void]$sb.Append("#EXTINF:-1 tvg-id=`"demo$i`" tvg-chno=`"$($i + 1)`"$logo group-title=`"$group`",$name`n$url`n")
}
[System.IO.File]::WriteAllText("$Root\demo.m3u", $sb.ToString(), (New-Object System.Text.UTF8Encoding $false))

if ($Guide) {
  $esc = { param($s) [System.Security.SecurityElement]::Escape($s) }
  $titles = 'Morning News', 'World Report', 'Live: Champions League', 'Cooking Together', 'Weather', 'Music Hits', 'Talk Tonight',
    'Kids Club', 'Late Movie: The Return', 'The Very Long Documentary About Many Things That Must Ellipsize In A Narrow Block',
    (& $u '\u0395\u03b9\u03b4\u03ae\u03c3\u03b5\u03b9\u03c2 \u03c4\u03b7\u03c2 \u03b7\u03bc\u03ad\u03c1\u03b1\u03c2'), (& $u '\u041d\u043e\u0432\u043e\u0441\u0442\u0438')
  $lengths = 30, 60, 90, 120, 45, 15
  $from = [DateTimeOffset]::new([DateTime]::UtcNow.Date.AddDays(-1), [TimeSpan]::Zero)
  $until = $from.AddDays(8)
  $stamp = {
    param([DateTimeOffset]$t, [bool]$plusOne)
    if ($plusOne) { $t.ToOffset([TimeSpan]::FromHours(1)).ToString('yyyyMMddHHmmss') + ' +0100' } else { $t.ToString('yyyyMMddHHmmss') + ' +0000' }
  }
  $plain = "$Root\guide.xml"
  $w = New-Object System.IO.StreamWriter $plain, $false, (New-Object System.Text.UTF8Encoding $false)
  $w.Write("<?xml version=`"1.0`" encoding=`"UTF-8`"?>`n<!DOCTYPE tv SYSTEM `"xmltv.dtd`">`n<tv generator-info-name=`"zapline-demo`">`n")
  $n = [math]::Min($GuideChannels, $Count)
  $ids = @{}
  for ($i = 0; $i -lt $n; $i++) {
    if ($i % 7 -eq 6) { continue }
    $ids[$i] = if ($i % 10 -eq 9) { "byname-$i" } else { "demo$i" }
    $w.Write("<channel id=`"$($ids[$i])`"><display-name>$(& $esc $names[$i])</display-name></channel>`n")
  }
  foreach ($i in $ids.Keys | Sort-Object) {
    $t = $from.AddMinutes(($i * 7) % 60 - 60)
    $k = 0
    while ($t -lt $until) {
      $len = $lengths[($i + $k) % $lengths.Count]
      $end = $t.AddMinutes($len)
      $title = $titles[($i + $k) % $titles.Count]
      $w.Write("<programme start=`"$(& $stamp $t ($i % 3 -eq 0))`" stop=`"$(& $stamp $end ($i % 3 -eq 0))`" channel=`"$($ids[$i])`"><title lang=`"en`">$(& $esc $title)</title><desc lang=`"en`">Episode $k of $(& $esc $title) on $(& $esc $names[$i]).</desc></programme>`n")
      $t = $end
      $k++
    }
  }
  $w.Write("</tv>`n")
  $w.Close()

  $gzip = {
    param([string]$target, [long]$bytes)
    $in = [System.IO.File]::OpenRead($plain)
    $out = [System.IO.File]::Create($target)
    $z = New-Object System.IO.Compression.GZipStream $out, ([System.IO.Compression.CompressionLevel]::Optimal)
    $buffer = New-Object byte[] 1048576
    $left = $bytes
    while ($left -gt 0 -and ($read = $in.Read($buffer, 0, [int][math]::Min($buffer.Length, $left))) -gt 0) { $z.Write($buffer, 0, $read); $left -= $read }
    $z.Close(); $out.Close(); $in.Close()
  }
  $size = (Get-Item $plain).Length
  & $gzip "$Root\guide.xml.gz" $size
  & $gzip "$Root\guide-cut.xml.gz" ([long]($size * 0.4))
  Remove-Item $plain
  Write-Host ("demo guide: {0} channels, {1:N1} MB gz (cut copy {2:N1} MB)" -f $ids.Count, ((Get-Item "$Root\guide.xml.gz").Length / 1MB), ((Get-Item "$Root\guide-cut.xml.gz").Length / 1MB))
}

if ($Library) {
  $xt = 'http://127.0.0.1:8798'
  New-Item -ItemType Directory -Force -Path "$Root\library", "$Root\media" | Out-Null
  $utf8 = New-Object System.Text.UTF8Encoding $false
  $ci = [cultureinfo]::InvariantCulture
  $titles = 'The Matrix', 'New York Stories', 'The Last Harbour', 'Night Train', 'Amelie', 'Zorba', 'Das Boot', 'Le Fabuleux Destin',
    'The Return', 'Cinema Paradiso', 'Wild Strawberries', 'The Great Escape', 'Nine Lives', 'Neon Rain', 'The New World', 'Summer of 84',
    (& $u 'Ni\u00f1o de Oro'), (& $u '\u00dcber den Wolken'), (& $u 'Za\u017c\u00f3\u0142\u0107 g\u0119\u015bl\u0105 ja\u017a\u0144'), (& $u '\u00c7i\u00e7ek Da\u011f\u0131'),
    (& $u '\u039f \u0391\u03c1\u03c7\u03bf\u03bd\u03c4\u03b1\u03c2 \u03c4\u03c9\u03bd \u0394\u03b1\u03ba\u03c4\u03c5\u03bb\u03b9\u03c9\u03bd'), (& $u '\u0395\u03bb\u03bb\u03ac\u03b4\u03b1 \u03c3\u03c4\u03bf \u03a6\u03c9\u03c2'),
    (& $u '\u041c\u0430\u0441\u0442\u0435\u0440 \u0438 \u041c\u0430\u0440\u0433\u0430\u0440\u0438\u0442\u0430'), (& $u '\u0421\u0442\u0430\u043b\u043a\u0435\u0440'),
    'Sunset Boulevard', 'Midnight in the City', 'A Quiet Place Called Home', 'Rear Window', 'The Third Man', 'Red River', 'Blue Horizon', 'Gold Rush',
    'Family Business', 'Kids on the Run', 'The Family Next Door', 'The Final Cut', 'Film Noir Nights', 'Paris, Texas', ('Les Mis' + (& $u '\u00e9') + 'rables'), 'Doctor Zhivago'
  $veryLong = 'The Extraordinarily Long And Winding Title Of A Film That Somebody Decided Should Be Named After Its Entire Plot Including The Ending And The Sequel'
  $cats = 'Action', 'Drama', ('Com' + (& $u '\u00e9') + 'die'), (& $u 'Th\u00e4triller'), 'Documentary', 'Kids', 'Family', 'Sci-Fi', 'Romance', 'Horror', (& $u '\u03a4\u03b1\u03b9\u03bd\u03af\u03b5\u03c2'), (& $u '\u0411\u043e\u0435\u0432\u0438\u043a\u0438'), 'Classics', 'Premieres', '4K'

  function Cats([string]$file, [int]$count, [string]$prefix) {
    $w = New-Object System.IO.StreamWriter "$Root\library\$file.json", $false, $utf8
    $w.Write('[')
    for ($c = 0; $c -lt $count; $c++) {
      $nm = '{0} | {1} {2}' -f $countries[$c % 12], $cats[$c % $cats.Count], ([math]::Floor($c / 12) + 1)
      if ($c -eq 7) { $nm = "$prefix | An Extremely Long Category Name That Must Ellipsize Cleanly In The Narrow Pane Of The Library" }
      if ($c) { $w.Write(',') }
      $w.Write(('{{"category_id":"{0}","category_name":"{1}","parent_id":0}}' -f $c, $nm))
    }
    $w.Write(']'); $w.Close()
  }
  Cats 'get_live_categories' 480 'Live'
  Cats 'get_vod_categories' 900 'Movies'
  Cats 'get_series_categories' 300 'Series'

  $w = New-Object System.IO.StreamWriter "$Root\library\get_live_streams.json", $false, $utf8
  $w.Write('[')
  for ($i = 0; $i -lt $LiveCount; $i++) {
    $country = $countries[$i % 12]
    $nm = '{0}: {1} {2}' -f $country, $brands[$i % $brands.Count], ([math]::Floor($i / $brands.Count) + 1)
    if ($i -gt 0) { $w.Write(',') }
    $w.Write(('{{"num":{0},"name":"{1}","stream_type":"live","stream_id":{2},"stream_icon":"{3}/logo/{4}.png","epg_channel_id":"","added":"1700000000","category_id":"{5}","category_ids":[{5}]}}' -f ($i + 1), $nm, ($i + 1), 'http://127.0.0.1:8799', $i, ($i % 480)))
  }
  $w.Write(']'); $w.Close()

  $w = New-Object System.IO.StreamWriter "$Root\library\get_vod_streams.json", $false, $utf8
  $w.Write('[')
  for ($i = 0; $i -lt $Movies; $i++) {
    $t = $titles[$i % $titles.Count]
    $nm = if ($i % 211 -eq 210) { "$veryLong $i" } elseif ($i -lt $titles.Count) { $t } else { '{0} {1}' -f $t, ([math]::Floor($i / $titles.Count) + 1) }
    $year = 1950 + ($i * 7) % 77
    $rating = if ($i % 9 -eq 0) { '' } else { (5 + ($i * 7) % 50 / 10.0).ToString('0.0', $ci) }
    $poster = if ($i % 97 -eq 96) { '' } else { ',"stream_icon":"{0}/poster/{1}.png"' -f $xt, ($i + 1) }
    if ($i -gt 0) { $w.Write(',') }
    $w.Write(('{{"num":{0},"name":"{1}","stream_type":"movie","stream_id":{2}{3},"rating":"{4}","year":"{5}","added":"{6}","category_id":"{7}","category_ids":[{7}],"container_extension":"mkv"}}' -f ($i + 1), $nm, ($i + 1), $poster, $rating, $year, (1700000000 + $i * 60), ($i % 900)))
  }
  $w.Write(']'); $w.Close()

  $w = New-Object System.IO.StreamWriter "$Root\library\get_series.json", $false, $utf8
  $w.Write('[')
  for ($i = 0; $i -lt $SeriesCount; $i++) {
    $t = $titles[($i * 3) % $titles.Count]
    $nm = if ($i % 211 -eq 210) { "$veryLong $i" } elseif ($i -lt $titles.Count) { "$t (Series)" } else { '{0} {1}' -f $t, ([math]::Floor($i / $titles.Count) + 1) }
    $rating = if ($i % 9 -eq 0) { '' } else { (5 + ($i * 7) % 50 / 10.0).ToString('0.0', $ci) }
    if ($i -gt 0) { $w.Write(',') }
    $w.Write(('{{"num":{0},"name":"{1}","series_id":{2},"cover":"{3}/poster/{2}.png","rating":"{4}","year":"{5}","last_modified":"{6}","category_id":"{7}","category_ids":[{7}]}}' -f ($i + 1), $nm, ($i + 1), $xt, $rating, (1950 + ($i * 7) % 77), (1700000000 + $i * 60), ($i % 300)))
  }
  $w.Write(']'); $w.Close()

  $clip = "$Root\media\clip.mkv"
  if (-not (Test-Path $clip)) {
    $repo = Split-Path -Parent $PSScriptRoot
    $keep = "$repo\artifacts\m4-demo-clip.mkv" # one 10-minute encode is reused by later demo roots
    if (Test-Path $keep) { Copy-Item $keep $clip }
    else {
      $env:ZAPLINE_DEMO_MEDIA = $clip
      Push-Location $repo
      try { & dotnet test tests\Zapline.Player.Tests --filter FullyQualifiedName~DemoMediaTests; if ($LASTEXITCODE -ne 0) { throw 'demo clip generation failed' } }
      finally { Pop-Location; Remove-Item Env:\ZAPLINE_DEMO_MEDIA }
      Copy-Item $clip $keep
    }
  }
  Write-Host ("demo library: {0} live, {1} movies, {2} series, clip {3:N1} MB" -f $LiveCount, $Movies, $SeriesCount, ((Get-Item $clip).Length / 1MB))
}

if (-not $Empty) {
  $settings = [ordered]@{
    version = 1
    activeProfileId = 'demo'
    profiles = @([ordered]@{ id = 'demo'; name = 'Demo TV'; kind = 'M3uFile'; m3uFilePath = "$Root\demo.m3u"; userAgent = 'Zapline/0.2'; liveFormat = 'Ts'; refreshHours = 24 })
    window = [ordered]@{ x = 80; y = 60; width = 1360; height = 820; maximized = $false }
  }
  [System.IO.File]::WriteAllText("$Root\data\settings.json", ($settings | ConvertTo-Json -Depth 5), (New-Object System.Text.UTF8Encoding $false))
}
Write-Host "demo root ready: $Root ($Count channels, $Groups groups, empty=$Empty)"
