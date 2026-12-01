# 09 — Decisions & risks

## Architecture Decision Records (short form)

### ADR-001 — CPU raster compositor, no GPU in v1
- **Context**: cross-platform GPU (GL/Metal/Vulkan) interop is the single largest
  source of complexity and platform-specific bugs; preview runs at ≤ 540p.
- **Decision**: Skia raster compositing; present via WriteableBitmap memcpy.
- **Consequences**: ~2 ms/frame composite, ~0.2 ms present — far inside budget.
  The compositor interface (`Render(snapshot, t, size, resolver)`) hides the
  backend, so a GPU path can be added later without touching callers. Revisit
  only if preview resolution beyond 1080p becomes a requirement.

### ADR-002 — FFmpeg: subprocess offline, in-process preview, worker-process export
- **Decision**: import/transcode/thumbs/waveforms via `ffmpeg` CLI
  (crash-isolated); preview decode via Sdcb.FFmpeg bindings on worker threads
  (frame-level pull control); **export decode + compositing run in a headless
  worker process** (same assemblies) that streams frames to the encode
  subprocess.
- **Rationale**: the app process only ever opens **our own proxy outputs**
  in-process — files we produced and can trust to be well-formed. Untrusted
  originals are decoded exclusively in the export worker, so a corrupt source can
  kill an export but never the app. Rule 4 holds on every path.
- **Consequences**: export pays one BGRA pipe hop (worker → ffmpeg), which is
  where the 4K throughput question lives (07). The escape hatch is unchanged:
  `IFrameResolver` lets preview decode move to a subprocess without touching the
  compositor if it ever bites in practice.

### ADR-003 — miniaudio + pure-C callback shim + managed feeder
- **Context**: .NET has no credible cross-platform real-time audio story
  (NAudio/CsCore are Windows-only; PortAudio/SDL bindings exist but are dated).
  Worse: executing managed code on a native RT callback thread makes that thread
  suspendable during GC stop-the-world phases triggered by *unrelated* threads
  (UI, Skia, job scheduler) — a dropout source this project exists to eliminate,
  and "zero allocations in the callback" does not protect against it.
- **Decision**: ~10-function P/Invoke over miniaudio (public-domain single-file C,
  WASAPI/CoreAudio/ALSA/Pulse under one API); natives vendored per OS/arch. The
  device callback is **tiny pure C** (vendored shim) draining a lock-free SPSC
  ring in pinned memory; a managed **feeder thread** mixes 100–200 ms ahead into
  the ring. The master clock is the C-side device-consumed sample counter.
  `IAudioOutput` keeps an SDL2 fallback one afternoon away.
- **Consequences**: the callback is GC-invisible by construction; page faults on
  mmapped audio land on the feeder (with slack); the mixer stays managed,
  preserving one-mixer determinism (rule 7). Costs: seek = ~10–20 ms silence gap;
  snapshot changes use a standby-ring swap (~40 ms, micro-crossfaded) — ring
  indices never move backwards, so the SPSC contract holds under all timing.

### ADR-004 — Proxies for all video, always (user decision)
- **Decision**: every video asset is transcoded to a ≤ 540p CFR short-GOP proxy
  on import; editing reads proxies, export reads originals.
- **Consequences**: scrubbing 4K VFR phone footage is as smooth as 480p; costs
  ~1–2 % disk of the source and background CPU at import time. Audio always comes
  from the original (WAV cache) — no generation loss, playback before proxy
  completes.

### ADR-005 — Custom-drawn TimelineControl
- **Decision**: one `Control`, one Skia pass, manual hit-testing. Rejected:
  per-clip `UserControl`s (layout + visual-tree cost explodes with clip count —
  the classic sluggish-timeline failure).
- **Consequences**: more manual code (interaction FSM), but the 60 fps criterion
  is achievable by construction and virtualization is trivial.

### ADR-006 — MVCC immutable snapshots
- **Decision**: mutations only on the UI thread via commands; readers (audio,
  compositor, prefetch) consume immutable published snapshots — zero locks.
- **Consequences**: consistency across threads for free; undo/redo and journal
  fall out of the command pattern; snapshot construction is cheap (record sharing).

### ADR-007 — Own the engine; no MLT / GStreamer / libmpv
- **Context**: MLT (Shotcut/Kdenlive) and GStreamer-GES would shortcut years of
  work; libmpv is a superb player.
- **Decision**: build the timeline engine ourselves.
- **Consequences**: the *specific* complaints this project exists to fix (preview
  jank, opaque performance behavior) live inside those frameworks' preview paths;
  owning the pipeline is the only way to guarantee the smoothness criteria.
  Cost: M2 is the biggest milestone. Accepted.

### ADR-008 — C#/.NET/Avalonia over Rust/Tauri
- **Context**: solo dev, no strong stack preference, personal tool, all-desktop.
- **Decision**: C# + Avalonia. Rust + Tauri remains a respected alternative
  (better memory-safety ceiling, no GC) but slower for a first-time Rust dev and
  lives across two runtimes with an IPC boundary for preview frames.
- **Consequences**: GC discipline matters (pinned/native buffers, server GC,
  zero LOH churn — enforced by soak-test assertions, criterion 9). Revisit only
  if performance criteria fail for language reasons (they won't: per-frame work
  is native-memory-bound).

### ADR-009 — Proxy transcode: hardware encode when probed, disposable quality
- **Context**: proxies are preview-only — export always decodes originals (07),
  so the proxy *encoder* cannot affect export determinism (criterion 8); the
  proxy time-mapping guarantee (03) is timestamp-based and encoder-independent.
  Pinning libx264 for "consistency" would buy nothing and cost 3–5× import speed
  on 4K sources.
- **Decision**: reuse the 07 startup hardware-encoder probe for proxy transcodes
  (`-hwaccel auto` before `-i` + the probed encoder at its fastest sensible
  preset); fall back to `libx264 -preset ultrafast -tune fastdecode`. Mid-job
  hardware failure retries once with the software arg set.
- **Consequences**: 4K imports transcode ~3–5× faster with the CPU left free for
  the UI (criterion 10); the software fallback is ~2× faster than the earlier
  `veryfast` and its simpler streams (no CABAC/deblock) scrub better via faster
  per-frame decode in ClipDecoder (04). Costs: slightly softer preview quality
  and ~20–40 % larger proxy files — acceptable for disposable cache media;
  GOP flags are best-effort on hardware encoders.

## Risk register

| # | Risk | L | I | Mitigation |
|---|---|---|---|---|
| 1 | macOS FFmpeg static binaries hard to source (evermeet/osxexperts builds are GPL, may lag) | M | M | Build script compiles FFmpeg from source on macOS as fallback; binaries + versions pinned in `tools/` |
| 2 | Linux audio (Pulse/PipeWire) latency varies | M | M | Master clock = sample counter (immune to device clock), latency calibrated at stream start (04); ALSA fallback config |
| 3 | 10-bit HEVC / ProRes decode slow on old CPUs | M | L | Proxy transcode absorbs the cost once at import; preview decode is 8-bit 540p |
| 4 | GC pauses glitch audio | L | H | Callback is pure C — GC-invisible by construction; feeder alloc-disciplined; forced-GC-storm playback test must show 0 dropouts (M2); pinned/pooled buffers; server GC (criterion 9) |
| 5 | WriteableBitmap copy path slow on some Linux GPU drivers | L | M | Measure in M2; fallbacks: lower present rate, half-res composite (ladder step 3), GL interop later |
| 6 | Huge timelines (hours, thousands of clips) | M | M | Virtualized single-pass draw; binary-search visible range; content degrades to flat fill when sub-pixel; property tests at 10× clip counts |
| 7 | Proxy/cache disk bloat | M | L | Size shown in inspector; manifest-based cache GC on open + "clean unused caches" + 30-day LRU grace (02); proxies ≈ 1–2 % of sources |
| 8 | Avalonia drag-and-drop quirks per platform | M | M | Feature-detect in M1 on all three OSes early; fallback: bin "insert at playhead" button |
| 9 | Proxy↔original time divergence (VFR sources) | L | H | One shared source-time mapping function (03) used by both resolvers + golden tests comparing proxy frame index vs original frame index at sample times |
| 10 | miniaudio device quirks (probed devices, hotplug) | L | M | `IAudioOutput` abstraction; SDL2 fallback implementation; device-loss handling = pause + toast |
| 11 | Scope creep ("just one more feature") | H | H | The non-goal list (00) is the contract; backlog lives in 08, not in the plan's in-scope |
| 12 | Solo-dev bus factor / motivation | M | M | Personal tool: milestones are usable products (M2 already plays video); vertical slices keep morale high |
| 13 | Untagged RGB↔YUV matrix conversions shift HD colors (BT.601 vs BT.709) | M | M | Pipeline-wide colorimetry: probe tags, explicit swscale matrices, BT.709 export flags + stream tags (07); golden color-hash test per release |

## Test strategy

| Layer | Tests | Cadence |
|---|---|---|
| Core model | Property tests: random command sequences → undo all → document identical; invariants (02) hold after every step | every build |
| Persistence | Kill-during-save harness; journal replay; roundtrip byte-stability | every build |
| Media pipeline | Hostile corpus fuzz (crash/hang watchdog); thumb index↔time mapping; peak binary format | every build |
| Compositor/export | Golden frame hashes for reference projects (incl. transitions); determinism across runs + machines | every build (software path) |
| Playback | Soak: 30-min loop, drift/drops/GC/memory assertions + forced-GC-storm playback (0 audio dropouts required) | nightly/manual |
| Cross-platform | Manual matrix: Win 10/11, Ubuntu 22.04/24.04 (X11 + Wayland), macOS 12+ (Intel + Apple Silicon) | per milestone |

## Definition of done (v1)

- All M0–M5 acceptance criteria pass on the reference machine (and the manual
  platform matrix has no open P0/P1 bugs).
- Every criterion in 00's table is measured and documented in a `docs/plans/results.md`
  with the numbers.
- The app is used by its author to edit a real video end-to-end, and the
  experience is boring — which is the whole point.
