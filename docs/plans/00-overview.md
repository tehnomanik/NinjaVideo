# 00 — Overview & Goals

## What NinjaVideo is

A personal, cross-platform (Windows, macOS, Linux) non-linear video editor with a
**deliberately minimal feature set** and an obsessive focus on three qualities that
mainstream editors routinely fail at:

- **Butter-smooth** preview, scrubbing, and timeline interaction
- **Fast** startup, import, and general responsiveness
- **Stable** — no stutter, no force-close, no lost work

## Why existing editors fail at this (root causes we design against)

| Symptom users report | Actual root cause | NinjaVideo's countermeasure |
|---|---|---|
| Choppy preview | Video used as master clock; decode on UI thread; editing straight from 4K/VFR sources | Audio master clock; worker-thread decoders; proxies for all video |
| Stutter when scrubbing phone footage | VFR + long-GOP + 4K random access | All media transcoded to small, CFR, short-GOP proxies on import |
| Force closes | Corrupt/hostile media crashes in-process C decoders | All import/export work in `ffmpeg`/`ffprobe` subprocesses |
| Sluggish UI as timeline grows | Per-clip visual trees, non-virtualized lists | Single-pass custom-drawn timeline, virtualized everywhere |
| Lost work on crash | In-place file writes | Atomic save, rotating autosave, command journal |
| Cluttered, unintuitive UI | Feature accretion | Explicit non-goal list below; one rule: every UI element must earn its place |

## In scope (v1)

- **Import**: video (anything FFmpeg reads), audio (wav/mp3/m4a/flac/ogg…), images (png/jpg/webp)
- **Cut / split** clips (razor), **trim** edges, **move / rearrange** on timeline, snapping
- **Ripple vs gap** edit modes
- **Detach audio** from video clips; import audio and place freely on audio tracks
- **Transitions**: crossfade, dip-to-black, dip-to-white, wipe left, wipe right
- **Export** to a fixed table of presets (1080p30/60, 720p30, 4K30; software + hardware encoders)

## Non-goals (v1 — deliberate, revisit only after v1 ships)

- Effects stacks, keyframing (beyond clip fades/gain), color grading
- Titles / text tools
- Speed changes / retiming (speed is always 1.0)
- Multicam, nested sequences, markers, range export
- Render queue / farm, collaboration, cloud sync
- Editing while media is still transcoding to proxy (editing *position* is allowed; preview starts when proxy is ready)

## Technology stack

| Component | Choice | Role |
|---|---|---|
| Language/runtime | C# on .NET 8 LTS or newer | Single language for UI + engine |
| UI framework | Avalonia 11.x | Cross-platform UI, Skia-based |
| Compositor | SkiaSharp (raster) | Deterministic frame composition, preview **and** export |
| Preview decode | Sdcb.FFmpeg (in-process FFmpeg bindings) | Pull-model frame access on worker threads |
| Offline media | `ffmpeg` / `ffprobe` CLI, bundled static builds | Probe, proxy transcode, thumbnails, waveforms, audio cache, export encode |
| Audio device | miniaudio: pure-C callback shim + managed feeder thread | WASAPI / CoreAudio / ALSA / Pulse output, GC-immune device-side master clock |
| MVVM helpers | CommunityToolkit.Mvvm | ViewModels, property change |
| Serialization | System.Text.Json | Project files, ffprobe output |

Rationale and alternatives considered are recorded as ADRs in
[09-risks-and-decisions.md](09-risks-and-decisions.md).

## Measurable success criteria (release builds, mid-range 2019+ PC)

| # | Criterion | Target |
|---|---|---|
| 1 | Cold start → editable empty timeline | < 1.5 s |
| 2 | Timeline pan/zoom/drag with 200 clips | ≥ 60 fps sustained |
| 3 | 10-min mixed timeline, 30 fps proxy playback | 0 audio drops, ≤ 5 video drops total |
| 4 | A/V drift during playback | ≤ ±10 ms sustained |
| 5 | Scrub: first frame response | < 50 ms |
| 6 | Import of corrupt/hostile file | App unaffected, asset quarantined |
| 7 | Hard kill (`kill -9` / task manager) at any moment | ≤ 30 s of edits lost on reopen |
| 8 | Export determinism | Same inputs → frame-hash-identical output across runs and machines |
| 9 | Memory over 30-min playback soak | No upward trend |
| 10 | UI responsiveness during import transcode and export | ≥ 55 fps |

## Deliverable shape

- One .NET solution, 5 projects + tests (see [01-architecture.md](01-architecture.md))
- Per-platform published builds bundling FFmpeg binaries and miniaudio natives
- This plan folder kept current as decisions evolve
