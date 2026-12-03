<p align="center">
  <img src="src/NinjaVideo.App/Assets/app-icon.png" alt="NinjaVideo logo" width="112" />
</p>

# NinjaVideo

Fast desktop timeline video editor built with **.NET 10**, **Avalonia UI**, **SkiaSharp**, **miniaudio**, and **FFmpeg 7**.

## Features

- **Multi-track timeline & editing**: Frame-accurate Flicks timebase (`TimeCode`), razor/split, ripple & snap modes, copy/paste/duplicate, gap closing, audio detach, waveform rendering, and full atomic Undo/Redo command journal (`CommandStack` + autosave recovery).
- **Transitions**: CrossFade, Dip to Black, Dip to White, Wipe Left/Right/Up/Down, Linear & Smoothstep easing, and automatic minimal handle trimming (`AutoHandleTransition`).
- **Transforms & interactive preview**: Fit/letterbox vs. Fill/Crop (`9:16` on `16:9`), Scale (`10%–400%`), Position X/Y, Rotation (`-180°` to `+180°`), Opacity, plus an interactive preview overlay with body-drag, corner/edge handles, and independent border/center snapping.
- **Video/Image Fades & Audio Controls**: Shaded timeline fade handles, frame/preset fade controls, clip gain up to `4.0×`, peak normalization (`-1.0 dBFS`), and track/clip mute & lock.
- **Clip Speed / Retime (`0.02×` – `100×`)**: Custom speed & presets from extreme slow-motion to timelapse, real-time audio resampling (`0.25×–4.0×`), and FFmpeg `atempo` filter-chain export across the full `0.02×–100×` range.
- **Direct (Zero-Cache) Mode & Cache Manager**: Optional per-import or global skip-transcode & skip-audio-extract modes for instant In/Out trimming of large files, right-click proxy transcoding with live preview swap, and a Media Bin disk-cache browser.
- **Isolated Out-of-Process Export & Snapshots**: Export full timelines or In–Out ranges in an isolated worker process (`--export-worker`), hardware/software encoder probing, and single-frame PNG export.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- **Windows**: Static `ffmpeg.exe` + `ffprobe.exe` in `tools/ffmpeg/win64/` (or on `PATH`):
  ```powershell
  .\tools\ffmpeg\fetch-ffmpeg.ps1
  ```
- **Linux (Debian / Ubuntu / Fedora)**:
  - `gcc`/`clang` to build `libninjavideo_audio.so`:
    ```bash
    ./tools/miniaudio/build-posix.sh
    ```
  - FFmpeg 7 shared libraries (`libavcodec61` / `libavformat61`) and `ffmpeg` / `ffprobe` on `PATH` (or bundled in `tools/ffmpeg/linux64/`).

## Build & Run

```powershell
# Build & launch
dotnet build NinjaVideo.sln -c Release
dotnet run --project src/NinjaVideo.App/NinjaVideo.App.csproj -c Release

# Run test suites
dotnet test tests/NinjaVideo.Core.Tests/NinjaVideo.Core.Tests.csproj -c Release
dotnet test tests/NinjaVideo.Audio.Tests/NinjaVideo.Audio.Tests.csproj -c Release
dotnet test tests/NinjaVideo.Media.Tests/NinjaVideo.Media.Tests.csproj -c Release
dotnet test tests/NinjaVideo.GoldenTests/NinjaVideo.GoldenTests.csproj -c Release
```

## Packaging Releases

### Windows (`win-x64`)

```powershell
# Standalone single-file portable .7z (or .zip if 7-Zip is absent)
.\scripts\package-win64.ps1

# Compact framework-dependent build without bundled ffmpeg.exe/ffprobe.exe
.\scripts\package-win64.ps1 -Mode FrameworkDependent -ExcludeFfmpegCli
```

### Linux (`.tar.gz`, Debian `.deb`, Fedora `.rpm`)

```bash
# Builds libninjavideo_audio.so, publishes linux-x64, and builds .tar.gz (+ .deb / .rpm if nfpm is installed)
./scripts/package-linux.sh
```

## License

Released under the [MIT License](LICENSE). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for third-party component and FFmpeg licensing details.
