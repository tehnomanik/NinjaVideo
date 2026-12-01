# NinjaVideo — Implementation Plans

A deliberately small, cross-platform (Windows / macOS / Linux) non-linear video editor.
Built for one purpose: **buttery smooth, fast, and stable** editing with a lean feature set.

## ⚠️ Two candidate plans — stack decision pending

This folder contains **two complete plans for the same product**:

| Plan | Stack | Status |
|---|---|---|
| `00-overview.md` … `09-risks-and-decisions.md` (this index) | **C# / .NET + Avalonia**, CPU raster compositor @ 540p preview | Current session's recommendation |
| [`implementation_plan.md`](implementation_plan.md) | **Rust + egui + wgpu + cpal**, GPU shader compositor | Earlier session's recommendation; notes `rustc`/`cargo` are already installed locally |

**Both plans agree on the architecture that delivers the smoothness goals** — audio master
clock, proxy-on-import, bounded LRU frame cache, non-destructive command/undo model,
atomic autosave, subprocess FFmpeg isolation. They differ **only in the implementation
vehicle** (see ADR-008 in 09-risks-and-decisions.md for the trade-off).

Until one is chosen, treat `implementation_plan.md` as the alternative option, not
conflicting guidance. Whichever wins, the shared architectural decisions in the 00–09
documents (clock, pipeline, caching, persistence) apply as-is.

## Reading order

| File | Contents |
|------|----------|
| [00-overview.md](00-overview.md) | Goals, non-goals, tech stack, measurable success criteria |
| [01-architecture.md](01-architecture.md) | Process/thread layout, state flow, solution structure, performance budgets |
| [02-data-model.md](02-data-model.md) | Timeline data model, edit commands, undo/redo, project persistence, disk layout |
| [03-media-pipeline.md](03-media-pipeline.md) | Import, ffprobe, proxy transcode, thumbnails, waveforms, audio cache, subprocess farm |
| [04-playback-engine.md](04-playback-engine.md) | Master clock, audio engine, decode workers, compositor, present loop, degradation ladder |
| [05-timeline-ui.md](05-timeline-ui.md) | Window layout, custom timeline control, interaction state machine, shortcuts |
| [06-transitions.md](06-transitions.md) | Transition model, rendering, audio crossfade, UI |
| [07-export.md](07-export.md) | Offline render pipeline, presets, determinism, progress/cancel |
| [08-milestones.md](08-milestones.md) | M0–M5 with task checklists and acceptance criteria |
| [09-risks-and-decisions.md](09-risks-and-decisions.md) | ADRs (why these choices), risk register, test strategy |

## Status

- [x] Product scope & feature set decided (lean NLE: import/cut/rearrange, transitions, audio split, export presets)
- [x] Architecture decided: proxies on import, audio master clock, subprocess isolation, deterministic shared compositor, atomic autosave *(shared by both plans)*
- [ ] **Implementation stack decision pending: C# + Avalonia vs Rust + egui + wgpu** (see note above)
- [ ] M0..M5 implementation (see 08-milestones.md / implementation_plan.md phases)

### Revision history

- **Rev 2 — post-review amendments**: corrected transition source-time mapping (removed
  the ±D/2 offsets — they caused a D/2 content skip at both window edges and
  contradicted the handle invariant); GC-immune audio path (pure-C callback shim +
  managed feeder + SPSC ring — managed code never runs on the real-time thread);
  export moved to a crash-isolated worker process with explicit BT.709 colorimetry
  pipeline-wide; rotation metadata handled end to end; time base switched to Flicks;
  global fingerprint-keyed cache with manifest-based GC; image clips exempted from
  duration invariants; Alt/Shift shortcut split; audio-track transitions specified;
  miniaudio spelling fixed; amf/vaapi added to the encoder probe; UI threshold and
  drop-vs-glitch wording corrected.
- **Rev 3 — post-review round 2**: ring "truncation" replaced with a
  consumer-applied **standby-ring swap** protocol (SPSC indices never rewind;
  late-swap position correction; 5 ms seam crossfade); head→full proxy
  **decoder handoff** + Windows delete/rename lock tolerance in cache GC; export
  pipeline reordered (WAV render → spawn → frame loop) with a mandatory
  **concurrent stdout/stderr drain** guard (pipe-deadlock is mathematically
  certain without it); two Rev 1 leftover sentences removed (duplicate
  command-mutation bullet, stale audio-thread syscall claim); 01's stale
  `cache/tmp/` path fixed; regression tests added to M2/M5 acceptance.
- **Rev 3.1 — proxy transcode acceleration**: proxy transcodes now prefer the
  hardware encoder path (reusing the 07 startup probe, `-hwaccel auto` before
  `-i`, per-encoder quality args) with `libx264 -preset ultrafast -tune
  fastdecode` as the software fallback; proxy-encoder determinism recorded as a
  deliberate non-requirement (ADR-009) since export never reads proxies — 4K
  imports ~3–5× faster, CPU freed for the UI, software fallback ~2× faster with
  better-scrubbing simpler streams.
- **Rev 3.2 — round 3 review fixes**: NVENC quality args made driver-robust —
  `-rc vbr -b:v 0` alongside `-cq` in both the proxy path and the export
  "(fast)" twins (avoids the silent 2 Mbps default-bitrate cap on some driver
  versions), with the startup probe's test encode now validating quality args
  by achieved bitrate; the standby-ring swap gains the **reuse handshake** —
  the feeder waits for the callback's `activeRing` acknowledgment before
  reusing the retired ring, one swap in flight at a time, rapid edits coalesce
  to the latest snapshot (M2 rapid-edit burst acceptance test added).

## The seven rules

Everything in these documents traces back to:

1. Never block the UI thread.
2. Audio is the master clock; video chases audio.
3. Edit from proxies; export from originals.
4. Corrupt media can never crash the app (subprocess isolation).
5. The user never loses work (atomic autosave + journal).
6. Every UI pixel must earn its place — lean by default.
7. Preview and export share one deterministic compositor.
