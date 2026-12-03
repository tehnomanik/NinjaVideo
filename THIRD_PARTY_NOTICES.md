# Third-Party Notices

NinjaVideo is licensed under the [MIT License](LICENSE) and makes use of the following open-source projects:

| Component | License | Usage |
|---|---|---|
| [Avalonia UI](https://github.com/AvaloniaUI/Avalonia) | MIT | Cross-platform desktop UI framework |
| [SkiaSharp](https://github.com/mono/SkiaSharp) | MIT | 2D compositing, scaling, blending, and PNG rendering |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MIT | MVVM commands and observable properties |
| [Tmds.DBus.Protocol](https://github.com/tmds/Tmds.DBus) | MIT | Linux D-Bus integration (transitive desktop integration) |
| [miniaudio](https://github.com/mackron/miniaudio) | Unlicense / MIT-0 | Real-time low-latency audio playback (`tools/miniaudio/src/miniaudio.h`) |
| [Sdcb.FFmpeg](https://github.com/sdcb/Sdcb.FFmpeg) | MIT | Managed FFmpeg 7.x interop for frame decoding and export |
| [FFmpeg](https://ffmpeg.org/) | LGPL 2.1+ / GPL 2+ *(depends on build)* | External CLI transcoding, audio extraction, `atempo`, and hardware/software encoding |
| [xUnit.net](https://github.com/xunit/xunit) | Apache-2.0 | Unit, media pipeline, and golden compositor tests |

## Note on Binary Distributions with FFmpeg
- The NinjaVideo source repository itself does **not** commit FFmpeg binaries (`tools/ffmpeg/` is gitignored).
- Pre-built Windows releases that bundle GPL-configured FFmpeg builds (for example, Gyan.dev `ffmpeg-release-essentials` with `libx264` enabled, or `Sdcb.FFmpeg.runtime.windows-x64`) are subject to the corresponding FFmpeg LGPL/GPL license terms for the distributed FFmpeg components.
- Both [package-win64.ps1](scripts/package-win64.ps1) (`-ExcludeFfmpegCli`) and [package-linux.sh](scripts/package-linux.sh) (`--exclude-ffmpeg-cli`) allow producing slim packages that use a system-installed FFmpeg binary on `PATH` instead of bundling FFmpeg executables.
