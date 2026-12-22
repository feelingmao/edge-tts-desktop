# 打包 TtsBar：编译 src，组装 dist\EdgeTTS-v<版本>\ 并压成同名 zip。
# 安装包结构：
#   bin\        TtsBar.exe、图标、python 脚本
#   python\     便携 Python 运行时
#   scrcpy\     scrcpy + adb + 同目录 dll / scrcpy-server（程序会优先用包内自带的）
#   README.md / 使用说明.md
#
# 用法：
#   pwsh -File package.ps1 -Version 1.0.2
# 可选参数：
#   -ScrcpyDir <目录>   指定 scrcpy 目录（默认自动找：项目内 → winget 安装目录 → PATH）
#   -PythonDir <目录>   指定便携 Python 目录（默认 ..\python）
#   -DistDir <目录>     输出目录（默认 ..\dist）
#   -NoZip              只生成目录，不压缩

param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$ScrcpyDir = "",
    [string]$PythonDir = "",
    [string]$DistDir = "",
    [switch]$NoZip
)

$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
$proj = Split-Path -Parent $repo
if (-not $PythonDir) { $PythonDir = Join-Path $proj 'python' }
if (-not $DistDir) { $DistDir = Join-Path $proj 'dist' }

# ---------- 1) 编译 src → repo\TtsBar.exe ----------
& (Join-Path $repo 'build.ps1')
$exe = Join-Path $repo 'TtsBar.exe'
if (-not (Test-Path $exe)) { throw "没找到编译产物：$exe" }

# ---------- 2) 找 scrcpy 目录 ----------
function Find-ScrcpyDir {
    param([string]$repoDir, [string]$projDir, [string]$explicit)

    if ($explicit) {
        if (Test-Path (Join-Path $explicit 'scrcpy.exe')) { return $explicit }
        $sub = Join-Path $explicit 'scrcpy'
        if (Test-Path (Join-Path $sub 'scrcpy.exe')) { return $sub }
        throw "指定的 scrcpy 目录里没有 scrcpy.exe：$explicit"
    }

    # bin\scrcpy_path.txt 里指过的位置
    foreach ($hint in @((Join-Path $projDir 'bin\scrcpy_path.txt'), (Join-Path $repoDir 'bin\scrcpy_path.txt'))) {
        if (-not (Test-Path $hint)) { continue }
        $p = (Get-Content $hint -Raw -Encoding UTF8).Trim().Trim('"')
        if (-not $p) { continue }
        if (Test-Path $p -PathType Leaf) { return (Split-Path -Parent $p) }
        if (Test-Path (Join-Path $p 'scrcpy.exe')) { return $p }
    }

    # 项目里自带的
    foreach ($p in @((Join-Path $projDir 'scrcpy'), (Join-Path $repoDir 'scrcpy'), (Join-Path $projDir 'tools\scrcpy'))) {
        if (Test-Path (Join-Path $p 'scrcpy.exe')) { return $p }
    }

    # winget 安装的（Genymobile.scrcpy\scrcpy-win64-vX.Y）
    $winget = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages'
    if (Test-Path $winget) {
        $cand = Get-ChildItem $winget -Directory -Filter 'Genymobile.scrcpy*' -ErrorAction SilentlyContinue | Sort-Object Name -Descending
        foreach ($d in $cand) {
            if (Test-Path (Join-Path $d.FullName 'scrcpy.exe')) { return $d.FullName }
            $sub = Get-ChildItem $d.FullName -Directory -Filter 'scrcpy-win*' -ErrorAction SilentlyContinue | Sort-Object Name -Descending
            foreach ($s in $sub) {
                if (Test-Path (Join-Path $s.FullName 'scrcpy.exe')) { return $s.FullName }
            }
        }
    }

    # PATH
    $cmd = Get-Command 'scrcpy.exe' -ErrorAction SilentlyContinue
    if ($cmd) { return (Split-Path -Parent $cmd.Source) }
    return $null
}

$src = Find-ScrcpyDir -repoDir $repo -projDir $proj -explicit $ScrcpyDir
if (-not $src) { throw "没找到 scrcpy（先装一个，或用 -ScrcpyDir 指定目录）" }
if (-not (Test-Path (Join-Path $PythonDir 'python.exe'))) { throw "没找到便携 Python：$PythonDir（可用 -PythonDir 指定）" }

# ---------- 3) 组装安装包目录 ----------
$name = "EdgeTTS-v$Version"
$stage = Join-Path $DistDir $name
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
$binDir = Join-Path $stage 'bin'
New-Item -ItemType Directory -Path $binDir -Force | Out-Null

# bin：exe + 图标 + python 脚本
Copy-Item $exe (Join-Path $binDir 'TtsBar.exe')
if (Test-Path (Join-Path $repo 'app.ico')) { Copy-Item (Join-Path $repo 'app.ico') $binDir }
foreach ($f in @('speak.py', 'synth.py', 'player_service.py', 'tts.cmd', 'tts.ps1')) {
    $p = Join-Path $repo "python\$f"
    if (Test-Path $p) { Copy-Item $p $binDir }
}
# 老流程用到的 player.py（项目 bin 里有就带上）
$legacyPlayer = Join-Path $proj 'bin\player.py'
if (Test-Path $legacyPlayer) { Copy-Item $legacyPlayer $binDir }

# 便携 Python
robocopy $PythonDir (Join-Path $stage 'python') /E /NFL /NDL /NJH /NJS /NP /XD __pycache__ | Out-Null
if ($LASTEXITCODE -ge 8) { throw "复制 python 失败（robocopy 退出码 $LASTEXITCODE）" }

# scrcpy（连同 adb.exe、scrcpy-server 和同目录 dll 一起打包）
robocopy $src (Join-Path $stage 'scrcpy') /E /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "复制 scrcpy 失败（robocopy 退出码 $LASTEXITCODE）" }

# 文档
Copy-Item (Join-Path $repo 'README.md') $stage
Copy-Item (Join-Path $repo 'docs\使用说明.md') $stage

# ---------- 4) 自检 ----------
foreach ($need in @('bin\TtsBar.exe', 'bin\speak.py', 'python\python.exe', 'scrcpy\scrcpy.exe', 'scrcpy\adb.exe', 'scrcpy\scrcpy-server')) {
    if (-not (Test-Path (Join-Path $stage $need))) { throw "安装包缺文件：$need" }
}

# ---------- 5) 压缩 ----------
Write-Host "scrcpy 来源：$src"
Write-Host "安装包目录：$stage"
if (-not $NoZip) {
    $zip = Join-Path $DistDir ($name + '.zip')
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    $mb = [math]::Round((Get-Item $zip).Length / 1MB, 1)
    Write-Host "完成：$zip（$mb MB）"
}

# robocopy 复制成功时退出码是 1/2/3，别让调用方把它当成脚本失败
$global:LASTEXITCODE = 0
