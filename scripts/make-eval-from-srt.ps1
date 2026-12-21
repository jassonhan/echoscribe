# 把「带字幕的音视频」切成回归试题（wav + txt 对）
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File scripts\make-eval-from-srt.ps1 `
#       -Media "D:\video\demo.mp4" -Srt "D:\video\demo.srt" `
#       -OutDir "testdata\asr-eval\real-demo" [-Ffmpeg "C:\path\ffmpeg.exe"] [-MinDuration 1.5]
#
# 产物：OutDir\seg001.wav + seg001.txt（16 kHz / 单声道 / 16 bit），可直接被
#        EchoScribe.exe --asr-eval <OutDir> 读取。
#
# 说明：字幕时间轴不精确（常比语音早/晚 100~300 ms），所以每段两端各留 120 ms 余量；
#       单段短于 MinDuration 的跳过（碎字幕的 CER 噪声太大）。

param(
    [Parameter(Mandatory = $true)][string] $Media,
    [Parameter(Mandatory = $true)][string] $Srt,
    [Parameter(Mandatory = $true)][string] $OutDir,
    [string] $Ffmpeg = "",
    [double] $MinDuration = 1.5,
    [int] $PadMs = 120
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $Media)) { throw "找不到音视频：$Media" }
if (-not (Test-Path $Srt))   { throw "找不到字幕：$Srt" }

if (-not $Ffmpeg) {
    $cand = @(
        'ffmpeg.exe',
        "$env:LOCALAPPDATA\JianyingPro\Apps\11.6.0.14552\ffmpeg.exe",
        'C:\ffmpeg\bin\ffmpeg.exe'
    ) | Where-Object { $_ -and (Test-Path $_) }
    if (-not $cand) { throw "找不到 ffmpeg.exe，请用 -Ffmpeg 指定（剪映自带的那份也行）" }
    $Ffmpeg = @($cand)[0]
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# ---- 解析 SRT（兼容 BOM / CRLF / 逗号或点号毫秒分隔）----
$raw = Get-Content -Path $Srt -Raw -Encoding UTF8
$blocks = $raw -split "(\r?\n){2,}"
$items = @()
foreach ($b in $blocks) {
    $lines = ($b -split "\r?\n") | Where-Object { $_.Trim() -ne "" }
    if ($lines.Count -lt 2) { continue }
    $timeLine = $lines | Where-Object { $_ -match '-->' } | Select-Object -First 1
    if (-not $timeLine) { continue }
    $idx = [array]::IndexOf($lines, $timeLine)
    $text = ($lines[($idx + 1)..($lines.Count - 1)] -join " ").Trim()
    if (-not $text) { continue }

    if ($timeLine -match '(\d+):(\d+):(\d+)[,.](\d+)\s*-->\s*(\d+):(\d+):(\d+)[,.](\d+)') {
        $start = [double]$matches[1] * 3600 + [double]$matches[2] * 60 + [double]$matches[3] + [double]$matches[4] / 1000
        $end   = [double]$matches[5] * 3600 + [double]$matches[6] * 60 + [double]$matches[7] + [double]$matches[8] / 1000
        if ($end - $start -ge $MinDuration) {
            $items += [pscustomobject]@{ Start = $start; End = $end; Text = $text }
        }
    }
}

Write-Host ("字幕段：{0}（≥ {1}s 的才保留）" -f $items.Count, $MinDuration) -ForegroundColor Cyan

# ---- 逐段切片 ----
$pad = $PadMs / 1000.0
$i = 0
foreach ($it in $items) {
    $i++
    $name = "seg{0:000}" -f $i
    $wav = Join-Path $OutDir ($name + ".wav")
    $txt = Join-Path $OutDir ($name + ".txt")
    $ss = [Math]::Max(0, $it.Start - $pad)
    $dur = ($it.End + $pad) - $ss

    & $Ffmpeg -hide_banner -loglevel error -y -ss $ss -t $dur -i $Media `
        -vn -ac 1 -ar 16000 -c:a pcm_s16le $wav
    if ($LASTEXITCODE -ne 0) {
        Write-Host ("  {0} 切片失败，跳过" -f $name) -ForegroundColor Yellow
        continue
    }
    Set-Content -Path $txt -Value $it.Text -Encoding UTF8
    Write-Host ("  {0}.wav  {1:0.0}-{2:0.0}s  {3}" -f $name, $ss, ($ss + $dur), $it.Text)
}

Write-Host ""
Write-Host ("完成：{0} 段 → {1}" -f $i, (Resolve-Path $OutDir)) -ForegroundColor Green
Write-Host ("跑评测： .\EchoScribe.exe --asr-eval `"{0}`" zh" -f (Resolve-Path $OutDir)) -ForegroundColor Green
