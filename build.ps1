# 编译朗读控制条
# 用系统自带的 csc.exe，不需要 Visual Studio 或 .NET SDK

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) {
    throw "找不到 csc.exe：$csc（需要 .NET Framework 4.x）"
}

$cscArgs = @(
    '/nologo'
    '/target:winexe'
    '/optimize+'
    "/out:$root\TtsBar.exe"
    '/r:System.dll'
    '/r:System.Windows.Forms.dll'
    '/r:System.Drawing.dll'
    '/r:System.Web.Extensions.dll'
    "$root\src\TtsBar.cs"
    "$root\src\PlaylistForm.cs"
)

if (Test-Path "$root\app.ico") {
    $cscArgs = @("/win32icon:$root\app.ico") + $cscArgs
}

& $csc $cscArgs
if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码 $LASTEXITCODE"
}

Write-Host "已生成 $root\TtsBar.exe"
