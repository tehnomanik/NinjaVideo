# 08 — Milestones

Each milestone ends in a **verifiable state** (measurable acceptance criteria, not
"works on my machine"). Task sizes: S (< half day), M (~1 day), L (multi-day) for
a solo dev. Within a milestone, build vertical slices — a thin end-to-end path
first, then widen it.

## M0 — Skeleton & foundation

**Goal**: the app runs, saves, undoes — the stability foundation everything else
stands on.

- [ ] S — Solution scaffold: 5 projects per 01, `dotnet test` wired, release-mode
      runs
- [ ] M — Avalonia shell: window, layout regions (bin/preview/timeline/inspector),
      Fluent dark theme, empty states
- [ ] M — `TimeCode` + project frame grid + quantization (02)
- [ ] M — `TimelineDocument` + immutable `TimelineSnapshot` MVCC publish (01/02)
- [ ] M — `CommandStack` with transactions (begin/commit/cancel) + undo/redo
- [ ] M — JSON save/load with `AtomicFile` helper (fsync + rename/replace) +
      `.bak` rotation + 30 s autosave
- [ ] S — Journal (command log) + replay-on-open + truncate
- [ ] S — Global exception handler: log, crash journal, autosave, restart offer
- [ ] S — Placeholder timeline strip (static ruler + playhead) so the shell feels real

**Acceptance**
- Cold start → editable empty timeline < 1.5 s (criterion 1)
- Save/load roundtrip is byte-stable for unchanged documents
- 500 random commands → 500 undos → document equals the original (property test)
- Kill -9 injected at random points during save/autosave → reopen always yields a
  valid project (harness test), loss ≤ 30 s (≤ 1 command with journal)

## M1 — Media in

**Goal**: import anything, nothing blocks, nothing crashes.

- [ ] M — `ffprobe` subprocess wrapper: JSON parse, VFR heuristic, displaymatrix
      rotation → display dims + color tags, `MediaAsset` registry + state machine
- [ ] L — Job farm: priority queue, concurrency caps, `-progress` parsing,
      cancellation (kill), retry-once, quarantine with stderr tail, tmp+rename
- [ ] M — Audio cache: WAV transcode job + mmapped reader (`MemoryMappedFile`)
- [ ] M — Proxy transcode job (03 command line: hardware path when probed,
      rotation baked by CLI auto-rotate) + progress → asset state + **two-phase
      scheduling** (head proxy ~15 s round-robin, then full proxies in
      timeline-relevance order)
- [ ] S — Filmstrip thumbnails job + per-index time mapping unit test
- [ ] M — Waveform peak extraction: pipe reader, min/max buckets, `.bin` format
- [ ] M — Media bin UI: virtualized list, search, status chips, drag payload,
      toasts
- [ ] M — Bundled binaries: ffmpeg/ffprobe static per platform, runtime
      resolution (app-local first, PATH fallback), `tools/ffmpeg/VERSION.txt`
- [ ] S — Window-level file drop + import dialog
- [ ] S — Cache layout + orphan GC on open + relink flow (02)

**Acceptance**
- 4K VFR phone clip import: UI stays ≥ 55 fps during transcode (criterion 10);
  proxy/thumbs/waveform/audio all appear without user action
- With a hardware encoder present: 4K proxy transcode runs on the hardware path
  (logged in the job record), ≥ 3× faster than the measured software baseline on
  the same machine (one-time measurement, documented in results.md); hardware
  failure falls back to software args within the existing retry budget
- A 30-min multi-file import: clips become previewable (head proxies) within
  seconds of probe; full proxies continue in background, timeline-relevance order
- Vertical phone footage: bin thumbnails and placeholder-free preview show
  portrait orientation (display dims + baked rotation verified)
- Hostile corpus (truncated/header-only/huge/zero-byte) → zero crashes/hangs,
  assets quarantined with stderr (criterion 6)
- Reopen: relinks by fingerprint; identical file reuses caches; missing file
  triggers relink prompt
- Two projects importing the same file share ONE cache folder (global,
  fingerprint-keyed — verified on disk); deleting one project leaves the cache
  intact, the clean tool reclaims it

## M2 — Playback core  ← *the "buttery" milestone*

**Goal**: proof that playback is smooth before the editor exists.

- [ ] L — miniaudio P/Invoke (`IAudioOutput`) + **pure-C callback shim** draining
      a lock-free SPSC ring (pinned native memory); device lifecycle; vendored
      natives
- [ ] M — **Audio feeder thread**: managed mixer 100–200 ms ahead into the ring;
      standby-ring swap on snapshot version change (≤ 100 ms edit latency,
      indices never rewind, one swap in flight with `activeRing` acknowledgment);
      seek generation protocol
- [ ] M — MasterClock: C-side device-consumed sample counter, latency calibration,
      seek semantics (04)
- [ ] L — Mixer: sub-block mixing, s16→f32, gain envelopes, fades, track/master
      gain, clamp; `MixMode.Offline` reuse
- [ ] S — Audit: the shim stays pure C (code review); the feeder is
      alloc-disciplined (profiler + assertion mode)
- [ ] L — ClipDecoder: open proxy, seek + decode-forward algorithm, request
      protocol, pinned pooled RGBA buffers, per-decoder + global LRU budgets
- [ ] M — Prefetcher (playing/scrubbing modes) + decoder lifecycle window
- [ ] L — Compositor v1: video-track compositing, letterbox, fades, still images
- [ ] M — Present loop + WriteableBitmap copy path + dirty tracking
- [ ] M — PlaybackController state machine + transport UI + time display
- [ ] S — Drift/drop counters + quality indicator chip
- [ ] M — Degradation ladder (auto down/up-shift)
- [ ] M — Soak test harness: loop playback with telemetry (drops, drift, GC, memory)

**Acceptance** (criterion 3/4/5, release build, mid-range 2019+ PC)
- 10-min mixed timeline (cuts 2–20 s, 2 audio tracks) @30 fps proxy playback:
  0 audio drops, ≤ 5 video drops, sustained |A/V drift| ≤ 10 ms
- Scrub: < 50 ms first response, < 250 ms exact frame
- Play/pause/seek under load: < 30 ms latency to audible/visible change
- 30-min soak: memory flat, gen2 bounded, 0 LOH allocations
- **GC-storm test**: forced gen2/LOH collections during playback → 0 audio
  dropouts (proves the pure-C callback is GC-invisible; see 09)
- **Standby-ring swap test**: edits during playback become audible ≤ 100 ms
  with no clicks, no garbage, no underruns (04 swap protocol — indices never
  rewind); includes a **rapid-edit burst** (60 Hz snapshot changes for 5 s,
  e.g. a gain-slider drag): the reuse handshake holds (no retired-ring
  reinitialization before acknowledgment), every swap lands within one period
  of its ack, no torn audio, intermediate snapshots coalesce
- **Head→full proxy handoff**: a clip playing from `proxy-head.mkv` when the
  full proxy lands continues seamlessly past 15 s (decoder-generation reopen)
- Weak-machine ladder engages and recovers automatically (forced by test load)

## M3 — Editing

**Goal**: it's an editor now.

- [ ] L — TimelineControl: single-pass draw (lanes, clips, thumbs, waveform,
      ruler, playhead) + virtualization + zoom/pan
- [ ] M — Hit-testing + interaction state machine (hover/press/drag/cancel)
- [ ] M — Drag-move with snapping + transaction pattern + live preview follow
- [ ] M — Trim edges (ripple & gap modes) with live follow
- [ ] M — Razor split at playhead (02 semantics incl. fade clamping)
- [ ] S — Delete + ripple delete
- [ ] M — Detach audio (command + link marker in UI)
- [ ] M — Image assets as clips (still decode cache, default 4 s)
- [ ] M — Inspector panel (clip/transition/project contexts)
- [ ] S — Keyboard map (05 table)
- [ ] M — Drag-from-bin insertion + double-click insert
- [ ] S — Context menus
- [ ] M — Track headers: mute/lock/height, add track

**Acceptance**
- 200-clip timeline: drag/trim/zoom/pan ≥ 60 fps sustained (criterion 2)
- Every gesture = exactly one undo step; ESC mid-drag restores exactly
- Edits during playback: audio/compositor adopt the new snapshot ≤ 100 ms,
  no glitch beyond one audio buffer
- Save/reload preserves exact state (automated roundtrip test with random edits)
- All 02 invariants hold after randomized edit sequences (property tests)

## M4 — Transitions

- [ ] M — Transition model + handle validation + commands + referential integrity
- [ ] M — Compositor blending: crossfade, dips, wipes (+ shared `Ease`)
- [ ] M — Audio equal-power crossfade in the mixer with extended reads
- [ ] S — Prefetcher treats transition partners as active (04)
- [ ] S — Audio-track transitions: CrossFade hosting on A-tracks;
      `MuteSourceAudio` exclusion (06)
- [ ] M — UI: add-on-cut, bracket drag with handle limits, inspector controls

**Acceptance**
- Transitions preview = export: golden frame hashes match (criterion 8 subset)
- Audio crossfade null test: equal-power sum at p=0.5 within ±0.5 dB of unity
- Blending adds ≤ 1 ms/frame (budget in 01); no prefetch-induced drops at cuts
- Missing-handle rejection shows actionable messages (never silent)
- Edge-continuity test: frames just outside a transition window are identical to
  the no-transition render at the same times (no D/2 jump regression)

## M5 — Export

- [ ] L — **Export worker process**: headless run of compositor + ExportResolver
      (same assemblies), IPC for progress/cancel, crash isolation (Rule 4)
- [ ] L — ExportResolver on originals: sequential decode, read-ahead workers,
      blocking exact pulls, rotation transpose per `MediaAsset.RotationDegrees`
- [ ] M — Rawvideo pipe writer (BGRA stdin streaming) with explicit BT.709
      colorimetry flags + stream tags
- [ ] M — Colorimetry pipeline: probe color tags, swscale matrices in
      preview/export decode, proxy tag passthrough; golden color-hash test
- [ ] M — Offline audio render → WAV (MixMode.Offline path)
- [ ] M — ffmpeg command builder + preset table + hardware probe
      (nvenc/qsv/amf/vaapi/videotoolbox) + "(fast)" twins
- [ ] M — Export dialog: preset picker, destination, disk pre-check, queue
- [ ] M — Progress/cancel/completion toast + reveal action
- [ ] M — Determinism golden tests (frame hashes; file hash for software path)
- [ ] S — **4K throughput gate**: measure the reference project early in M5;
      record the filter_complex fast-lane decision (07)

**Acceptance**
- Reference project exports with identical SHA-256 frame hashes across 2 runs and
  2 machines (criterion 8)
- **Crash isolation**: a hostile original file during export kills only the
  worker process — app unaffected, next export proceeds normally
- **Color check**: export side-by-side vs. source footage shows no BT.601/709
  shift (golden color-hash test green)
- 10-min timeline export: UI ≥ 55 fps throughout (criterion 10); cancel < 200 ms
- Output plays in VLC + QuickTime + Chrome/Firefox (faststart verified)
- Disk-full / permission failures: clean refusal, no partial files, no crash
- **Pipe-deadlock regression**: a ≥ 10-min export runs to completion with
  progress flowing throughout (concurrent stdout/stderr drain verified — 07)
- 4K throughput measured and the fast-lane decision recorded in results.md

## Post-v1 backlog (explicitly deferred)

Multi-select & marquee · J/K/L shuttle · smoothstep curves · markers · in/out
range export · titles · filters/color · speed/retime · higher-res waveform zoom ·
track reordering · GPU compositor path (if a budget ever demands it) · transition
splitting · proxy res setting.
