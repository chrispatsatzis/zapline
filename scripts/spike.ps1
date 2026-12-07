# Render spike (spec §5.2): plays each test file per hwdec mode, measures mpv stats + GPU engine load.
param(
    [int]$Seconds = 60,
    [string[]]$Hwdec = @('auto-safe', 'auto-copy'),
    [string[]]$Gl = @('angle'),
    [string[]]$Files = @('1080p-h264', '4k-hevc8', '4k-hevc10')
)
# With -File, 'a,b' arrives as one string: split it so comma lists work.
$Hwdec = @($Hwdec | ForEach-Object { $_ -split ',' })
$Gl = @($Gl | ForEach-Object { $_ -split ',' })
$Files = @($Files | ForEach-Object { $_ -split ',' })
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'src\Zapline.App\bin\Release\net10.0\Zapline.exe'
if (-not (Test-Path $exe)) { throw "Build first: dotnet build src\Zapline.App -c Release ($exe is missing)" }

$media = Join-Path $env:LOCALAPPDATA 'ZaplineSpike\media'
$out = Join-Path $root 'artifacts\spike'
New-Item -ItemType Directory -Force $media, $out | Out-Null

$base = 'https://repo.jellyfin.org/test-videos/SDR'
$allFiles = [ordered]@{
    '1080p-h264' = "$base/AVC/Test%20Jellyfin%201080p%20AVC%2020M.mp4"
    '4k-hevc8'   = "$base/HEVC%208bit/Test%20Jellyfin%204K%20HEVC%208bit%2050M.mp4"
    '4k-hevc10'  = "$base/HEVC%2010bit/Test%20Jellyfin%204K%20HEVC%2010bit%2050M.mp4"
}
$selected = [ordered]@{}
foreach ($key in $Files) {
    if (-not $allFiles.Contains($key)) { throw "Unknown file key '$key'. Valid: $($allFiles.Keys -join ', ')" }
    $selected[$key] = $allFiles[$key]
}
foreach ($name in $selected.Keys) {
    $path = Join-Path $media "$name.mp4"
    if (-not (Test-Path $path)) {
        Write-Host "Downloading $name..."
        Invoke-WebRequest -Uri $selected[$name] -OutFile $path -UseBasicParsing
    }
}

# GPU engine load from the raw WMI counters: UtilizationPercentage is a PERF_100NSEC_TIMER (cumulative busy time in
# 100 ns units), so utilisation = delta(raw) / delta(Timestamp_Sys100NS) * 100 per engine instance.
# Sampling starts when the app writes "<out>.start" (its own measurement clock start) and lasts $DurationSeconds.
function Measure-Gpu([int]$ProcessId, [int]$DurationSeconds, [string]$Marker) {
    $markerDeadline = (Get-Date).AddSeconds(60)
    while (-not (Test-Path $Marker) -and (Get-Date) -lt $markerDeadline -and (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) {
        Start-Sleep -Milliseconds 100
    }
    $read = {
        $table = @{}
        Get-CimInstance Win32_PerfRawData_GPUPerformanceCounters_GPUEngine -Filter "Name LIKE 'pid_$($ProcessId)[_]%'" -ErrorAction SilentlyContinue |
            ForEach-Object { $table[$_.Name] = @{ Busy = [double]$_.UtilizationPercentage; Time = [double]$_.Timestamp_Sys100NS } }
        $table
    }
    $threeD = @(); $decode = @(); $videoOther = @(); $types = @{}
    $previous = & $read
    $deadline = (Get-Date).AddSeconds($DurationSeconds)
    while ((Get-Date) -lt $deadline -and (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) {
        Start-Sleep -Seconds 1
        $current = & $read
        $sum3d = 0.0; $sumDec = 0.0; $sumOther = 0.0
        foreach ($instance in $current.Keys) {
            $type = if ($instance -match 'engtype_(.+)$') { $Matches[1] } else { 'unknown' }
            $types[$type] = $true
            if (-not $previous.ContainsKey($instance)) { continue }
            $dt = $current[$instance].Time - $previous[$instance].Time
            if ($dt -le 0) { continue }
            $util = ($current[$instance].Busy - $previous[$instance].Busy) / $dt * 100
            if ($type -match '^3D$') { $sum3d += $util }
            elseif ($type -match '^(Video ?Decode|Video ?Codec|VCN)') { $sumDec += $util }
            elseif ($type -match 'Video') { $sumOther += $util }
        }
        $threeD += $sum3d; $decode += $sumDec; $videoOther += $sumOther
        $previous = $current
    }
    $avg = { param($v) if ($v.Count) { [math]::Round(($v | Measure-Object -Average).Average, 1) } else { 0.0 } }
    [pscustomobject]@{
        gpu3dAvg = [double](& $avg $threeD)
        gpuDecodeAvg = [double](& $avg $decode)
        gpuVideoOtherAvg = [double](& $avg $videoOther)
        gpuSamples = $threeD.Count
        gpuEngineTypes = @($types.Keys | Sort-Object)
    }
}

function Stop-IfRunning($Process) {
    if ($Process -and -not $Process.HasExited) { $Process.Kill(); [void]$Process.WaitForExit(5000) }
}

$results = @()
foreach ($glMode in $Gl) {
    foreach ($hw in $Hwdec) {
        foreach ($name in $selected.Keys) {
            $json = Join-Path $out "$name-$hw-$glMode.json"
            $marker = "$json.start"
            Remove-Item $json, $marker -ErrorAction SilentlyContinue
            $file = Join-Path $media "$name.mp4"
            $appArgs = @('--spike', "`"$file`"", '--seconds', $Seconds, '--out', "`"$json`"", '--hwdec', $hw, '--gl', $glMode)
            Write-Host "Running $name hwdec=$hw gl=$glMode for $Seconds s..."
            $process = $null
            try {
                $process = Start-Process -FilePath $exe -ArgumentList $appArgs -PassThru
                $gpu = Measure-Gpu -ProcessId $process.Id -DurationSeconds $Seconds -Marker $marker
                if (-not $process.WaitForExit(30000)) { Stop-IfRunning $process; throw 'App did not exit within 30 s after measuring; killed' }
                if (-not (Test-Path $json)) { throw "No result written for $name / $hw / $glMode" }
                $result = Get-Content $json -Raw | ConvertFrom-Json
                foreach ($field in 'gpu3dAvg', 'gpuDecodeAvg', 'gpuVideoOtherAvg', 'gpuSamples', 'gpuEngineTypes') {
                    $result | Add-Member -NotePropertyName $field -NotePropertyValue $gpu.$field -Force
                }
            } catch {
                Stop-IfRunning $process
                $result = [pscustomobject]@{ name = $name; gl = $glMode; hwdecRequested = $hw; error = $_.Exception.Message }
            }
            $result | ConvertTo-Json -Depth 4 | Set-Content $json
            $results += $result
        }
    }
}

ConvertTo-Json -InputObject @($results) -Depth 4 | Set-Content (Join-Path $out 'summary.json')
$results | Format-Table name, hwdecRequested, hwdecCurrent, droppedFrames, decoderDroppedFrames, cpuPercent, cpuPercentOfOneCore, renderedFps, frameTimeP99Ms, gpu3dAvg, gpuDecodeAvg, error -AutoSize | Out-String -Width 250 | Write-Host

# Toggle test: 20 preview<->fullscreen flips must keep one render context and one file load.
$toggle = Join-Path $out 'toggle.json'
Remove-Item $toggle -ErrorAction SilentlyContinue
$toggleFile = Join-Path $media '1080p-h264.mp4'
if (-not (Test-Path $toggleFile)) {
    Write-Host 'Downloading 1080p-h264 for the toggle test...'
    Invoke-WebRequest -Uri $allFiles['1080p-h264'] -OutFile $toggleFile -UseBasicParsing
}
$toggleArgs = @('--spike', "`"$toggleFile`"", '--windowed', '--toggle-test', '--out', "`"$toggle`"")
$process = Start-Process -FilePath $exe -ArgumentList $toggleArgs -PassThru
if (-not $process.WaitForExit(60000)) { Stop-IfRunning $process; Write-Warning 'Toggle test did not exit within 60 s; killed' }
if (Test-Path $toggle) { Get-Content $toggle } else { Write-Warning 'Toggle test wrote no toggle.json' }
