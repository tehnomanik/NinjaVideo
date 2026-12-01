# 04 — Playback engine

This is the milestone where "buttery" is won or lost. Four cooperating pieces:
**master clock** (audio thread), **audio mixer** (real-time), **decode workers**
(proxy frames), **compositor + present loop** (pixels on screen).

## PlaybackController (state machine, UI thread)

```
            Play()                 Seek(t)
  ┌──────┐ ───────▶ ┌─────────┐ ───────▶ stays, playhead = t
  │Paused│          │ Playing │
  └──────┘ ◀─────── └─────────┘
     ▲                  │ pointer drag on ruler / preview scrub
     └──── Pause() ◀────┴────▶ Scrubbing ── release ──▶ previous state
```

- API: `Play()`, `Pause()`, `Seek(TimeCode t)`, `BeginScrub() / ScrubTo(t) / EndScub()`.
- Effects: start/stop/seek the audio device, switch the prefetcher mode, wake the
  present loop. All cross-thread via a lock-free command mailbox (below).
- Playback rate is 1.0 in v1 (`J`/`K`/`L` half/double-speed is a v2 note; the mixer
  would need a resampler in the audio path).

## Master clock

**Definition**: the device-consumed sample counter, incremented by the pure-C
callback shim at the exact point of consumption (better than a managed-side
counter: no cross-thread race, no GC involvement at all).

```csharp
// volatile read of the C-side atomic counter (pinned / P/Invoke)
public double Now => (_samplesPlayedByDevice - OutputLatencyFrames) / 48000.0;
```

- While **playing**: video's target time = `Now` (minus pipeline latency constant,
  measured at stream start). While **paused/scrubbing**: the clock is simply the
  playhead position.
- `OutputLatencyFrames` is calibrated once at stream start: play a short silence
  ramp, compare wall-clock vs sample counter, take the min observed skew, clamp to
  [0, 100 ms]. Using the sample counter (not the OS audio clock) makes this immune
  to device-clock quirks on Linux/PulseAudio.
- Seek: bump the ring's generation counter; the shim emits one ~10–20 ms silence
  gap while the feeder refills at the new position; the C-side counter resets to
  `targetFrames`. Video chases immediately; the device is never restarted and
  buffers are never reallocated.
- Rules: video is late → **drop the frame** (skip ahead); audio is never dropped
  or stretched. The user sees a skipped video frame while audio stays perfect —
  never a stretched slideshow, never glitched audio (the only audible seam is the
  single short silence gap on seek).

## Audio engine (pure-C callback + managed feeder)

### Device & process boundary (GC immunity)

- miniaudio via hand-written P/Invoke (surface ≈ 10 functions: `ma_context_init`,
  `ma_device_init`, `ma_device_start/stop`, `ma_device_uninit`, config structs).
  Device config: `format = f32`, `sampleRate = 48000`, `channels = 2`,
  period ≈ 480 frames (10 ms), callback mode, no channel map, shared mode.
- **The device callback is tiny pure C** (part of the vendored shim): it drains a
  lock-free SPSC ring buffer (pinned native memory) into the device and increments
  the atomic device-sample counter. It contains **no managed code** — the .NET GC
  cannot suspend it, by construction. (Managed code on a native RT callback thread
  is suspendable during GC stop-the-world phases triggered by *unrelated* threads —
  the classic managed-audio dropout trap; "zero allocations in the callback" does
  **not** protect against it.)
- **The audio feeder thread** (managed, soft real-time) runs the mixer 100–200 ms
  ahead into the ring. Page faults on the mmapped WAVs land on the *feeder*, with
  slack — never inside the callback.
  - On snapshot version change (edits during playback): **standby-ring swap** —
    never rewind or shorten the live ring (the producer owns `writeIndex`;
    moving it backwards breaks the SPSC monotonic-index contract and races the
    consumer — `available = writeIndex − readIndex` underflows and the callback
    reads garbage). The feeder renders the new snapshot into a **standby ring**
    starting at switch point `S ≈ readIndex + 40 ms` — ring B re-covers the same
    timeline positions as the abandoned tail of ring A, so nothing is skipped —
    then publishes a single-word swap instruction (ring B pointer + base
    position S, release-store). The C callback **applies the swap itself** at
    the next period boundary (consumer-owned state, acquire-load, no torn
    reads); the old ring retires to standby.
  - **Reuse handshake (rapid edits)**: the callback publishes an `activeRing`
    word (it owns that word, same ownership discipline as the indices) when it
    applies a swap; the feeder must observe `activeRing == B` **before
    reinitializing ring A as the next standby**. Reusing A any earlier resets
    its indices while the callback may still be reading it — the exact
    non-monotonic-index hazard this protocol exists to prevent (the callback
    applies swaps at period boundaries, up to one period ≈ 10 ms after
    publication). **One swap is in flight at a time**; the handshake wait is
    bounded by one period. Snapshot versions arriving while a swap is pending
    **coalesce to the latest** (a gain-slider drag does not need every
    intermediate value rendered) and publish after the acknowledgment.
  - A 5 ms micro-crossfade (old render
    → new render, both available to the feeder) heads the standby ring to
    splice the seam. **Late swap**: if the callback has already passed S when
    the instruction lands, it enters B at `readIndex_B = P − S` — those
    timeline positions already played from ring A, so no content is lost (the
    crossfade is skipped; a hard splice, negligible). Net latency ≈ 40 ms,
    inside the "edits audible ≤ 100 ms" criterion.
  - On seek/pause: bump a generation counter; the shim emits ~10–20 ms of silence
    while the feeder refills at the new position.
- Natives + shim vendored per OS/arch in `tools/miniaudio/` (public-domain
  single-file C, compiled once per platform).
- Fallback implementation behind `IAudioOutput`: SDL2 (if a platform's miniaudio
  path misbehaves) — the mixer, feeder, and clock logic are device-agnostic.

### Real-time constraints (audited, tested)

- **The device callback is pure C** (vendored shim): drains the SPSC ring,
  increments the device sample counter. No managed code ever runs on that thread —
  the .NET GC cannot suspend it, by construction. Enforced by code review.
- **SPSC invariants (hard rules)**: `writeIndex` (producer-owned) and
  `readIndex` (consumer-owned) are each **strictly monotonic — neither ever
  moves backwards**; the producer never overwrites published data. Shortening
  the buffered pipeline happens only via the consumer-applied standby-ring swap
  (below) or a consumer skip — never by rewinding an index.
- The **feeder thread** (managed, soft real-time) reads the snapshot
  (Interlocked), mixes ahead, and fills the ring. Alloc-disciplined (no
  per-block allocations), no locks; **page faults on the mmapped WAVs land here** —
  with 100–200 ms of slack, they are invisible to playback.
- Control changes (play/pause/seek/gain) arrive via single-producer
  single-consumer mailboxes of preallocated command slots — never a lock.
- The mixing code is shared with export via a mode flag (below) — same math, two
  allocation policies. This is what makes export sound identical to preview.

### Mixer

```csharp
void Mix(TimelineSnapshot snap, double t0, int sampleCount, Span<float> interleavedF32,
         MixMode mode /* Realtime: no alloc | Offline: alloc ok */)
```

- Per 480-sample sub-block (10 ms):
  1. List audible audio contributions: audio clips on unmuted audio tracks +
     video clips whose source audio is not muted (`MuteSourceAudio == false`),
     all overlapping `[t, t+10ms)`, plus transition crossfade windows (06).
  2. For each: source offset = `(t − clip.TrackStart) + clip.SourceIn`; read s16
     from the mmapped WAV at that byte offset; s16→f32; apply gain envelope
     (clip gain × track gain × fade × transition gain, evaluated per sub-block);
     sum into the output.
  3. Master gain (default −1 dB headroom) then hard clamp to ±1.0.
- Peak meter values (for the UI meter) are computed here for free and published
  via Interlocked.

## Decode workers

### ClipDecoder (one per "interesting" clip)

- Owns an open `AVFormatContext`/`AVCodecContext` on the **proxy** (video) via
  Sdcb.FFmpeg, plus a dedicated worker thread with a small message loop.
- Lifecycle: created for clips within a ±10 s window of the playhead (plus
  transition partners and the next clip after a cut); LRU-reaped beyond that.
  Opening a 540p proxy is ~5–20 ms — amortized by the window. Proxy replacement
  (head → full) bumps a decoder-generation counter; open decoders reopen on the
  new file at their current position (03 handoff).

### Request/resolve protocol

```
compositor (present thread):
   frame = decoder.TryGetFrame(sourceTime)     // lock-free read of cache
      hit  → frame whose (pts, pts+dur] covers sourceTime
      miss → stale-allowed: latest cached frame ≤ sourceTime (see below)
             + decoder.Request(sourceTime)     // async, worker thread
```

- Worker algorithm for a request at time `t`:
  1. Cache hit → done.
  2. Else `av_seek_frame` to the keyframe ≤ `t` (1 s GOP → at most 1 s of frames
     to walk), then decode forward until `pts ≥ t`, inserting **every** decoded
     frame into the cache (they are the next frames playback needs anyway).
     Hard cap: 120 decoded frames per request (bail with the last frame < t).
- Frame cache: per-decoder bounded LRU, 48 frames; plus a **global** frame budget
  of 256 MB (frames are 540p RGBA, ~2 MB each → ~128 frames total), enforced by a
  shared budget counter; eviction order: global LRU.
- Frames are converted YUV→RGBA at decode time (swscale, ≤ 1 ms) and stored in
  pooled, pinned native buffers — no managed arrays, no LOH churn. (Alternative —
  cache YUV and convert at composite to halve memory — is a recorded optimization
  note, not v1.)
- `FrameHandle` = RGBA buffer + pts + duration + snapshot version it was decoded for.

### Prefetcher (per playback mode)

- **Playing**: for the current snapshot, keep ≥ 2 s of frames decoded ahead across
  the active clip **and the next clip on each video track** (so cuts never hit a
  cold decoder). Prefetch requests are low priority; user/scrub requests win.
- **Scrubbing**: prefetch off; requests on demand only; the present loop shows the
  most recent cached frame instantly while the target frame decodes (≤ 250 ms at
  540p). The preview visibly "refines" — instant feedback, then the exact frame.
- **Paused**: nothing (cache stays warm for the visible neighborhood).

## Compositor

```csharp
SKBitmap Render(TimelineSnapshot snap, double t, PixelSize size, IFrameResolver resolver)

interface IFrameResolver {
    FrameHandle? TryGetVideoFrame(Guid assetId, double sourceTime);
}
```

- **Deterministic**: a pure function of (snapshot, t, size, resolver output).
  No wall clock, no randomness, same float math in preview and export (07).
- Layer order: video tracks bottom→top; each clip letterboxed into the project
  canvas (scale-preserving, centered, black bars); fades multiply alpha; images
  render from the still-decode cache; transitions blend two clips' frames (06).
- Preview `size` = proxy-scaled canvas (≤ 540p); export `size` = project/preset
  resolution — **the same code path**, different resolver:
  - `PreviewResolver` → decoder cache, stale-allowed (this file).
  - `ExportResolver` → originals, sequential, blocking, exact (07).
- Frame selection rule (preview): the frame whose `(pts, pts+dur]` contains `t`.
  If the freshest available frame is staler than 40 ms → present it once and skip
  ahead (log a drop); audio never waits.

## Present loop

- Compositor thread ticks at `min(displayRefresh, timelineFps)`.
- Renders into the back `SKBitmap`, then the UI thread's present tick copies it
  into an `Avalonia.Media.WriteableBitmap` (pinned memcpy, ~0.2 ms @ 540p) and
  invalidates the preview control. Double role: compositor renders frame N+1 while
  the UI presents frame N.
- Dirty tracking: render only when the clock advanced, the snapshot version
  changed, or the size changed. Paused + unchanged = zero work, zero battery.

## Degradation ladder (weaker machines, automatic)

1. Full-quality proxy (540p) every frame.
2. If compositing + conversion exceeds the frame budget 3 frames in a row →
   present every 2nd frame (e.g. 15 of 30 fps); audio stays full rate.
3. Still over budget after 2 s → composite at half resolution (270p), upscale in
   the UI blit.
4. Recover: climb back up when the budget is met for 2 consecutive seconds.

Never: block, drop audio, freeze the UI, or change the *audio* timeline. A visible
quality indicator (resolution + dropped-frame counter, tooltip with details) keeps
this honest during development.

## A/V sync acceptance (from 08, M2)

- 10-min timeline, cuts every 2–20 s, 2 audio tracks, release build, mid-range
  2019+ PC: 0 audio drops, ≤ 5 video drops, sustained |drift| ≤ 10 ms
  (drift = presented frame's ideal time − audio clock at present).
- Scrub: first response < 50 ms (cached/stale frame), exact frame < 250 ms.
- 30-min soak loop: memory flat (no growth), gen2 GC count bounded, 0 LOH allocs.
