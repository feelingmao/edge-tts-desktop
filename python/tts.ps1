<#
  edge-tts 便捷朗读工具
  ---------------------------------------------------------------
  tts "要朗读的文字"
  tts D:\文章.txt
  tts -Web https://example.com/post
  tts -Clip                     朗读剪贴板
  tts D:\文章.txt -Out D:\a.mp3  只导出音频不播放
  tts -Voices                   列出中文音色
  tts -Stop                     停止播放
  tts "文字" -Voice zh-CN-XiaoxiaoNeural -Rate +20%
#>
param(
    [Parameter(Position = 0, ValueFromRemainingArguments = $true)]
    [string[]]$Text,
    [string]$File,
    [string]$Web,
    [string]$Out,
    [string]$Voice,
    [string]$Rate,
    [string]$Volume,
    [string]$Pitch,
    [int]$MaxLen = 20000,
    [switch]$Stop,
    [switch]$Voices,
    [switch]$All,
    [switch]$Clip,
    [switch]$Help
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$Root     = Split-Path -Parent (Split-Path -Parent $PSCommandPath)
$Bin      = Join-Path $Root 'bin'
$Py       = Join-Path $Root 'python\python.exe'
$ReadDir  = Join-Path $Root 'read'
$AudioDir = Join-Path $Root 'audio'
$PidFile  = Join-Path $env:TEMP 'edge-tts-player.pid'
$ApiBase    = 'http://127.0.0.1:8765'
$SvcScript  = Join-Path $Bin 'player_service.py'
$PyW        = Join-Path $Root 'python\pythonw.exe'

foreach ($d in @($ReadDir, $AudioDir)) {
    if (-not (Test-Path $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null }
}

# ---------- 读取默认配置 ----------
$cfg = @{ voice = 'zh-CN-YunxiNeural'; rate = '+0%'; volume = '+0%'; pitch = '+0Hz' }
$cfgPath = Join-Path $Bin 'config.json'
if (Test-Path $cfgPath) {
    try {
        $j = Get-Content $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($k in @('voice', 'rate', 'volume', 'pitch')) {
            if ($j.$k) { $cfg[$k] = $j.$k }
        }
    } catch { }
}
if ($Voice)  { $cfg.voice  = $Voice }
if ($Rate)   { $cfg.rate   = $Rate }
if ($Volume) { $cfg.volume = $Volume }
if ($Pitch)  { $cfg.pitch  = $Pitch }

# ---------- 音色表 ----------
$voiceTable = @(
    @{ id = 'zh-CN-YunxiNeural';        name = '云希 · 男声 · 自然（默认）' },
    @{ id = 'zh-CN-YunjianNeural';      name = '云健 · 男声 · 体育解说' },
    @{ id = 'zh-CN-YunyangNeural';      name = '云扬 · 男声 · 新闻播报' },
    @{ id = 'zh-CN-YunxiaNeural';       name = '云夏 · 男声 · 少年' },
    @{ id = 'zh-CN-XiaoxiaoNeural';     name = '晓晓 · 女声 · 温柔' },
    @{ id = 'zh-CN-XiaoyiNeural';       name = '晓伊 · 女声 · 活泼' },
    @{ id = 'zh-CN-liaoning-XiaobeiNeural'; name = '晓北 · 女声 · 东北话' },
    @{ id = 'zh-CN-shaanxi-XiaoniNeural';   name = '晓妮 · 女声 · 陕西话' },
    @{ id = 'zh-HK-HiuMaanNeural';      name = '曉曼 · 粤语女声' },
    @{ id = 'zh-TW-HsiaoChenNeural';    name = '曉臻 · 台湾女声' },
    @{ id = 'en-US-AriaNeural';         name = 'Aria · 英文女声' },
    @{ id = 'en-US-GuyNeural';          name = 'Guy · 英文男声' }
)

function Show-Voices {
    Write-Host "`n常用音色（-Voice 后面填编号或完整名称）`n" -ForegroundColor Cyan
    for ($i = 0; $i -lt $voiceTable.Count; $i++) {
        $mark = if ($voiceTable[$i].id -eq $cfg.voice) { ' ←当前' } else { '' }
        Write-Host ("  {0,2}. {1,-34} {2}{3}" -f ($i + 1), $voiceTable[$i].id, $voiceTable[$i].name, $mark)
    }
    Write-Host "`n全部音色列表: tts -Voices -All`n" -ForegroundColor DarkGray
}

# ---------- 播放服务（可暂停 / 拖动进度 / 调节音量） ----------
function Test-PlayerService {
    try {
        $req = [Net.HttpWebRequest]::Create("$ApiBase/status")
        $req.Method = 'GET'
        $req.Timeout = 1200
        $req.Proxy = $null
        $resp = $req.GetResponse()
        $resp.Close()
        return $true
    } catch { return $false }
}

function Start-PlayerService {
    if (-not (Test-Path $PyW)) { return $false }
    Start-Process -FilePath $PyW -ArgumentList @($SvcScript) -WindowStyle Hidden
    for ($i = 0; $i -lt 24; $i++) {
        Start-Sleep -Milliseconds 250
        if (Test-PlayerService) { return $true }
    }
    return $false
}

function Invoke-PlayerApi([string]$Path, [string]$Json = '{}') {
    $req = [Net.HttpWebRequest]::Create("$ApiBase/$Path")
    $req.Method = 'POST'
    $req.Timeout = 8000
    $req.ReadWriteTimeout = 8000
    $req.Proxy = $null
    $bytes = [Text.Encoding]::UTF8.GetBytes($Json)
    $req.ContentType = 'application/json; charset=utf-8'
    $req.ContentLength = $bytes.Length
    $st = $req.GetRequestStream()
    $st.Write($bytes, 0, $bytes.Length)
    $st.Close()
    $resp = $req.GetResponse()
    $sr = New-Object IO.StreamReader($resp.GetResponseStream(), [Text.Encoding]::UTF8)
    $txt = $sr.ReadToEnd()
    $sr.Close()
    $resp.Close()
    return ($txt | ConvertFrom-Json)
}

function Stop-Playback {
    $did = $false
    if (Test-PlayerService) {
        try { Invoke-PlayerApi 'stop' | Out-Null; $did = $true } catch { }
    }
    # 清理历史遗留的独立播放进程（旧版 player.py）
    Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Where-Object {
            $_.CommandLine -and
            $_.CommandLine -like '*player.py*' -and
            $_.CommandLine -like '*EdgeTTS*'
        } |
        ForEach-Object {
            Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
            $did = $true
        }
    if (Test-Path $PidFile) {
        $oldId = Get-Content $PidFile -ErrorAction SilentlyContinue
        if ($oldId) { Stop-Process -Id $oldId -Force -ErrorAction SilentlyContinue; $did = $true }
        Remove-Item $PidFile -Force -ErrorAction SilentlyContinue
    }
    if ($did) { Start-Sleep -Milliseconds 250 }
    return [int]$did
}

# ---------- 文本清洗：让朗读不念出排版符号 ----------
function Clean-Text([string]$s) {
    if (-not $s) { return '' }
    $s = $s -replace '(?s)```.*?```', ' '
    $s = $s -replace '(?s)<script.*?</script>', ' '
    $s = $s -replace '(?s)<style.*?</style>', ' '
    $s = $s -replace '(?s)<!--.*?-->', ' '
    $s = $s -replace '<br\s*/?>', '。'
    $s = $s -replace '</(p|div|li|h[1-6]|tr)>', '。'
    $s = $s -replace '<[^>]+>', ' '
    $s = $s -replace '!\[[^\]]*\]\([^)]*\)', ' '
    $s = $s -replace '\[([^\]]+)\]\([^)]*\)', '$1'
    $s = $s -replace 'https?://\S+', ' （链接） '
    $s = $s -replace '(?m)^\s{0,3}#{1,6}\s*', ''
    $s = $s -replace '(?m)^\s*[-*+]\s+', ''
    $s = $s -replace '(?m)^\s*>\s?', ''
    $s = $s -replace '[`*_~|]', ''
    $s = $s -replace '&nbsp;', ' '
    $s = $s -replace '&amp;', '和'
    $s = $s -replace '&lt;|&gt;|&quot;', ' '
    $s = $s -replace '[\u200B-\u200F\uFEFF]', ''
    $s = $s -replace '[ \t]+', ' '
    $s = $s -replace '(\r?\n){2,}', "`n"
    return $s.Trim()
}

function Get-WebText([string]$url) {
    Write-Host "  抓取网页..." -ForegroundColor DarkGray
    try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch { }
    $wc = New-Object System.Net.WebClient
    $wc.Headers.Add('User-Agent', 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36')
    $bytes = $wc.DownloadData($url)

    # 按页面声明的字符集解码，避免中文乱码
    $headLen = [Math]::Min(4096, $bytes.Length - 1)
    $head = [Text.Encoding]::ASCII.GetString($bytes, 0, $headLen)
    $html = $null
    $cs = [regex]::Match($head, '(?i)charset\s*=\s*["'']?([\w\-]+)')
    if ($cs.Success) {
        try { $html = [Text.Encoding]::GetEncoding($cs.Groups[1].Value).GetString($bytes) } catch { }
    }
    if (-not $html) {
        try { $html = (New-Object Text.UTF8Encoding($false)).GetString($bytes) } catch { $html = [Text.Encoding]::Default.GetString($bytes) }
    }

    $m = [regex]::Match($html, '(?s)<article[^>]*>(.*?)</article>')
    if ($m.Success -and $m.Groups[1].Value.Length -gt 200) { return $m.Groups[1].Value }
    $m = [regex]::Match($html, '(?s)<body[^>]*>(.*?)</body>')
    if ($m.Success) { return $m.Groups[1].Value }
    return $html
}

function Get-PlainName([string]$s, [int]$len = 18) {
    $t = ($s -replace '[\\/:*?"<>|\r\n\t ]', '').Trim()
    if ($t.Length -gt $len) { $t = $t.Substring(0, $len) }
    if (-not $t) { $t = 'tts' }
    return $t
}

function Play-Mp3([string]$path, [string]$title = '') {
    $svc = Test-PlayerService
    if (-not $svc) { $svc = Start-PlayerService }
    if ($svc) {
        try {
            $body = @{ file = $path; title = $title } | ConvertTo-Json -Compress
            Invoke-PlayerApi 'play' $body | Out-Null
            return $true
        } catch { }
    }
    # 服务不可用时退回单次播放
    Start-Process -FilePath $Py `
        -ArgumentList @((Join-Path $Bin 'player.py'), $path) `
        -WindowStyle Hidden -PassThru | ForEach-Object {
            $_.Id | Set-Content -Path $PidFile -Encoding ASCII
        }
    return $false
}

# ================= 主流程 =================
if ($Help) {
    Get-Help $PSCommandPath -Detailed
    return
}

if ($Stop) {
    $n = Stop-Playback
    if ($n -gt 0) { Write-Host "已停止播放" -ForegroundColor Yellow }
    else { Write-Host "当前没有在播放的内容" -ForegroundColor DarkGray }
    return
}

if ($Voices) {
    if ($All) { & $Py -m edge_tts -l }
    else { Show-Voices }
    return
}

# 1. 采集文本
$raw = $null
$label = 'tts'

if ($Web) {
    $raw = Get-WebText $Web
    $label = 'web'
}
elseif ($File) {
    if (-not (Test-Path -LiteralPath $File)) { Write-Host "文件不存在: $File" -ForegroundColor Red; return }
    $raw = Get-Content -LiteralPath $File -Raw -Encoding UTF8
    $label = [IO.Path]::GetFileNameWithoutExtension($File)
}
elseif ($Clip) {
    $raw = Get-Clipboard -Raw
    $label = 'clipboard'
}
elseif ($Text -and $Text.Count -gt 0) {
    $joined = ($Text -join ' ').Trim()
    if (Test-Path -LiteralPath $joined -PathType Leaf) {
        $raw = Get-Content -LiteralPath $joined -Raw -Encoding UTF8
        $label = [IO.Path]::GetFileNameWithoutExtension($joined)
    } else {
        $raw = $joined
        $label = $joined
    }
}
else {
    if ([Console]::IsInputRedirected) {
        $raw = [Console]::In.ReadToEnd()
        $label = 'stdin'
    } else {
        $raw = Get-Clipboard -Raw
        $label = 'clipboard'
    }
}

if (-not $raw -or $raw.Trim().Length -eq 0) {
    Write-Host "没有可朗读的内容。用法: tts `"文字`"  或  tts -Clip" -ForegroundColor Red
    return
}

$clean = Clean-Text $raw
if ($clean.Length -eq 0) {
    Write-Host "清洗后没有有效文字（可能全是代码或符号）" -ForegroundColor Red
    return
}

$truncated = $false
if ($MaxLen -gt 0 -and $clean.Length -gt $MaxLen) {
    $clean = $clean.Substring(0, $MaxLen)
    $truncated = $true
}

Write-Host ("  文本 {0} 字 · 音色 {1} · 语速 {2}" -f $clean.Length, $cfg.voice, $cfg.rate) -ForegroundColor DarkGray

# 2. 合成
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$txtPath = Join-Path $ReadDir 'input.txt'
[IO.File]::WriteAllText($txtPath, $clean, (New-Object Text.UTF8Encoding($false)))

# 清理旧的临时音频，避免堆积
Get-ChildItem $ReadDir -Filter '*.mp3' -ErrorAction SilentlyContinue |
    Where-Object { $_.LastWriteTime -lt (Get-Date).AddDays(-1) } |
    Remove-Item -Force -ErrorAction SilentlyContinue

$mp3 = Join-Path $ReadDir ("tts-$stamp.mp3")

# 分段并发合成（200 字一段，最多 4 段同时请求），比整段一次性请求快 2~3 倍
$synthScript = Join-Path $Bin 'synth.py'
$synthArgs = @(
    $synthScript, $txtPath, $mp3,
    '--voice', $cfg.voice,
    '--rate', $cfg.rate,
    '--volume', $cfg.volume,
    '--pitch', $cfg.pitch,
    '--max-len', '200',
    '--concurrency', '4',
    '--tmp', (Join-Path $ReadDir '_parts')
)
if ($env:EDGE_TTS_PROXY) { $synthArgs += @('--proxy', $env:EDGE_TTS_PROXY) }

$sw = [Diagnostics.Stopwatch]::StartNew()
Write-Host "  正在合成..." -ForegroundColor DarkGray -NoNewline
$synthOut = (& $Py @synthArgs 2>&1 | Select-Object -Last 1)

$synthRes = $null
try { $synthRes = $synthOut | ConvertFrom-Json } catch { }

if (-not $synthRes -or -not $synthRes.ok) {
    # 分段方式失败时退回整段一次性合成
    $ttsArgs = @(
        '-m', 'edge_tts', '-f', $txtPath, '-v', $cfg.voice,
        '--rate', $cfg.rate, '--volume', $cfg.volume, '--pitch', $cfg.pitch,
        '--write-media', $mp3, '--no-progress'
    )
    if ($env:EDGE_TTS_PROXY) { $ttsArgs += @('--proxy', $env:EDGE_TTS_PROXY) }
    & $Py @ttsArgs 2>&1 | Out-Null
}
$sw.Stop()

if (-not (Test-Path $mp3) -or (Get-Item $mp3).Length -lt 1024) {
    Write-Host "`r  合成失败。检查网络是否可达 speech.platform.bing.com" -ForegroundColor Red
    return
}

if ($synthRes -and $synthRes.ok) {
    $dur = $synthRes.duration
    Write-Host ("`r  合成完成 · {0} 字分 {1} 段并行 · 音频 {2} 秒 · 耗时 {3:N1}s     " -f $clean.Length, $synthRes.parts, $dur, $sw.Elapsed.TotalSeconds) -ForegroundColor Green
} else {
    $dur = [math]::Round((Get-Item $mp3).Length / 6000, 1)
    Write-Host ("`r  合成完成 · 约 {0} 秒音频 · 耗时 {1:N1}s     " -f $dur, $sw.Elapsed.TotalSeconds) -ForegroundColor Green
}

if ($truncated) {
    Write-Host ("  注意: 超过 {0} 字已截断，可用 -MaxLen 0 取消限制" -f $MaxLen) -ForegroundColor Yellow
}

# 3. 输出或播放
if ($Out) {
    $dest = $Out
    if (-not [IO.Path]::IsPathRooted($dest)) { $dest = Join-Path (Get-Location).Path $dest }
    if (-not $dest.ToLower().EndsWith('.mp3')) { $dest = $dest + '.mp3' }
    $destDir = Split-Path -Parent $dest
    if ($destDir -and -not (Test-Path $destDir)) { New-Item -ItemType Directory -Path $destDir -Force | Out-Null }
    Copy-Item -LiteralPath $mp3 -Destination $dest -Force
    Write-Host ("  已保存: " + $dest) -ForegroundColor Cyan
    Remove-Item -LiteralPath $mp3 -Force -ErrorAction SilentlyContinue
    return
}

$svcMode = Play-Mp3 $mp3 $label
if ($svcMode) {
    Write-Host "  播放中 · 暂停/进度/音量用桌面「朗读控制条」" -ForegroundColor Cyan
} else {
    Write-Host "  播放中 · 停止请用: tts -Stop" -ForegroundColor Cyan
}
