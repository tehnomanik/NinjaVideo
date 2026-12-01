$ErrorActionPreference = "Stop"

$srcDir = Join-Path $PSScriptRoot "src"
$outDir = Join-Path $PSScriptRoot "win64"
New-Item -ItemType Directory -Force $outDir | Out-Null

$gcc = "C:\ProgramData\mingw64\mingw64\bin\gcc.exe"
if (!(Test-Path $gcc)) {
    $cmd = Get-Command gcc -ErrorAction SilentlyContinue
    if ($cmd) { $gcc = $cmd.Source } else { throw "gcc not found." }
}

$cFile = Join-Path $srcDir "ninjavideo_audio.c"
$dllOut = Join-Path $outDir "ninjavideo_audio.dll"

& $gcc -O2 -std=c11 -shared -Wall -Wextra -I"$srcDir" "$cFile" -o "$dllOut" -lole32 -luuid
if ($LASTEXITCODE -ne 0) { throw "Compilation failed with exit code $LASTEXITCODE" }
Write-Host "Built $dllOut ($((Get-Item $dllOut).Length) bytes)"
