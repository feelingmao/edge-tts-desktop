# Build the TTS bar with the csc.exe that ships with Windows (.NET Framework 4.x).
# No Visual Studio / .NET SDK needed. Source files are read as UTF-8 regardless of BOM.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) {
    throw "csc.exe not found: $csc (.NET Framework 4.x required)"
}

$cscArgs = @(
    '/nologo'
    '/target:winexe'
    '/optimize+'
    '/codepage:65001'
    "/out:$root\TtsBar.exe"
    '/r:System.dll'
    '/r:System.Windows.Forms.dll'
    '/r:System.Drawing.dll'
    '/r:System.Web.Extensions.dll'
    '/r:System.Management.dll'
    "$root\src\TtsBar.cs"
    "$root\src\TtsBar.Playlist.cs"
    "$root\src\UiKit.cs"
)

if (Test-Path "$root\app.ico") {
    $cscArgs = @("/win32icon:$root\app.ico") + $cscArgs
}

& $csc $cscArgs
if ($LASTEXITCODE -ne 0) {
    throw "build failed with exit code $LASTEXITCODE"
}

Write-Host "Built $root\TtsBar.exe"
