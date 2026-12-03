[CmdletBinding()]
param(
    [ValidateSet("SelfContained", "FrameworkDependent")]
    [string]$Mode = "SelfContained",

    [switch]$ExcludeFfmpegCli,

    [string]$SharedFfmpegDir = "",

    [switch]$SkipArchive,

    [switch]$Zip,

    [switch]$Offline
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    [xml]$props = Get-Content (Join-Path $repoRoot "Directory.Build.props")
    $version = [string]$props.Project.PropertyGroup.VersionPrefix
    if ([string]::IsNullOrWhiteSpace($version)) { $version = "0.0.0" }

    $profileName = if ($Mode -eq "SelfContained") { "win-x64-selfcontained" } else { "win-x64-framework-dependent" }
    $suffix = if ($Mode -eq "SelfContained") { "win-x64" } else { "win-x64-fd" }
    $bundleCli = $true
    if ($ExcludeFfmpegCli -or -not [string]::IsNullOrWhiteSpace($SharedFfmpegDir)) {
        $bundleCli = $false
        $suffix = "$suffix-slim"
    }

    $publishDir = Join-Path $repoRoot "publish\$suffix"
    if (Test-Path $publishDir) {
        Remove-Item $publishDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $publishDir -Force | Out-Null

    Write-Host "Publishing NinjaVideo v$version ($Mode, BundleFfmpegCli=$bundleCli) -> $publishDir" -ForegroundColor Cyan

    $proj = Join-Path $repoRoot "src\NinjaVideo.App\NinjaVideo.App.csproj"
    if ($Offline) {
        $localNuget = Join-Path $env:USERPROFILE ".nuget\packages"
        dotnet restore $proj -r win-x64 -p:PublishProfile=$profileName --source $localNuget -p:UseSharedCompilation=false -m:1
        if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed ($LASTEXITCODE)." }
    }
    else {
        dotnet restore $proj -r win-x64 -p:PublishProfile=$profileName -p:UseSharedCompilation=false -m:1
        if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed ($LASTEXITCODE)." }
    }

    dotnet publish $proj `
        -c Release `
        -p:PublishProfile=$profileName `
        -p:PublishDir="$publishDir\" `
        -p:BundleFfmpegCli=$bundleCli `
        --no-restore `
        -p:UseSharedCompilation=false `
        -m:1
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }

    if (-not [string]::IsNullOrWhiteSpace($SharedFfmpegDir)) {
        foreach ($bin in @("ffmpeg.exe", "ffprobe.exe")) {
            $src = Join-Path $SharedFfmpegDir $bin
            if (-not (Test-Path $src)) {
                throw "Shared FFmpeg binary not found: $src"
            }
            Copy-Item $src (Join-Path $publishDir $bin) -Force
        }
    }

    # Remove any symbol files brought in by dependencies
    Get-ChildItem $publishDir -Recurse -Filter "*.pdb" -File | Remove-Item -Force -ErrorAction SilentlyContinue

    $exePath = Join-Path $publishDir "NinjaVideo.App.exe"
    if (-not (Test-Path $exePath)) {
        throw "Published executable missing: $exePath"
    }
    $audioDll = Join-Path $publishDir "tools\miniaudio\win64\ninjavideo_audio.dll"
    if (-not (Test-Path $audioDll)) {
        throw "Published native audio library missing: $audioDll"
    }
    if ($bundleCli) {
        $ff = Join-Path $publishDir "tools\ffmpeg\win64\ffmpeg.exe"
        $fp = Join-Path $publishDir "tools\ffmpeg\win64\ffprobe.exe"
        if (-not (Test-Path $ff) -or -not (Test-Path $fp)) {
            throw "Bundled ffmpeg.exe/ffprobe.exe missing from publish directory."
        }
    }

    Write-Host "Running smoke startup verification..." -ForegroundColor Cyan
    & $exePath --smoke-startup
    if ($LASTEXITCODE -ne 0) {
        throw "Published app --smoke-startup failed ($LASTEXITCODE)."
    }

    $files = Get-ChildItem $publishDir -Recurse -File
    $totalMb = [math]::Round((($files | Measure-Object Length -Sum).Sum) / 1MB, 2)
    Write-Host "Published folder: $totalMb MB ($($files.Count) files)" -ForegroundColor Green

    if (-not $SkipArchive) {
        $distDir = Join-Path $repoRoot "dist"
        New-Item -ItemType Directory -Path $distDir -Force | Out-Null

        $sevenZip = (Get-Command 7z -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1)
        if (-not $sevenZip -and (Test-Path "C:\Program Files\7-Zip\7z.exe")) {
            $sevenZip = "C:\Program Files\7-Zip\7z.exe"
        }

        if ($sevenZip -and -not $Zip) {
            $archivePath = Join-Path $distDir "NinjaVideo-v$version-$suffix.7z"
            if (Test-Path $archivePath) { Remove-Item $archivePath -Force }
            & $sevenZip a -t7z -mx=9 -mmt=on $archivePath "$publishDir\*" | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "7z compression failed ($LASTEXITCODE)." }
        }
        else {
            $archivePath = Join-Path $distDir "NinjaVideo-v$version-$suffix.zip"
            if (Test-Path $archivePath) { Remove-Item $archivePath -Force }
            Compress-Archive -Path "$publishDir\*" -DestinationPath $archivePath -CompressionLevel Optimal
        }

        $archMb = [math]::Round((Get-Item $archivePath).Length / 1MB, 2)
        Write-Host "Created archive: $archivePath ($archMb MB)" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
