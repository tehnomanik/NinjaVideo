param(
    [string]$OutDir = (Join-Path $PSScriptRoot "win64")
)

$ErrorActionPreference = "Stop"
$zip = Join-Path $env:TEMP "ffmpeg-essentials.zip"
$ext = Join-Path $env:TEMP "ffmpeg-extract"

Write-Host "Downloading static FFmpeg essentials..."
Invoke-WebRequest -Uri "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip" -OutFile $zip -TimeoutSec 120
Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $ext
Expand-Archive -Path $zip -DestinationPath $ext -Force
$bin = Get-ChildItem -Path $ext -Directory | Select-Object -First 1

New-Item -ItemType Directory -Force $OutDir | Out-Null
Copy-Item (Join-Path $bin.FullName "bin\ffmpeg.exe") (Join-Path $OutDir "ffmpeg.exe") -Force
Copy-Item (Join-Path $bin.FullName "bin\ffprobe.exe") (Join-Path $OutDir "ffprobe.exe") -Force
Remove-Item -Force $zip
Remove-Item -Recurse -Force $ext
Write-Host "Installed ffmpeg.exe & ffprobe.exe to $OutDir"
