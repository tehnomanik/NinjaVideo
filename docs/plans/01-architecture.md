# 01 — Architecture

## Process & thread layout

```
NinjaVideo.App (single process)
│
├─ UI thread (Avalonia dispatcher)
│    • all views, TimelineControl drawing, input events
│    • the ONLY thread allowed to mutate TimelineDocument (via commands)
│    • never performs file I/O, decode, encode — ever
│
├─ Present/compositor thread
│    • renders preview frames into a back SKBitmap at display/timeline rate
│    • hands frames to the UI thread (memcpy into WriteableBitmap, ~0.2 ms @ 540p)
│
├─ Native audio callback (pure C shim — real-time, via miniaudio)
│    • drains a lock-free SPSC ring buffer into the device
│    • MASTER CLOCK: increments the device-consumed sample counter
│    • contains NO managed code — invisible to the .NET GC, by construction
│
├─ Audio feeder thread (managed mixer, soft real-time)
│    • mixes 100–200 ms ahead into the ring (pinned native memory)
│    • mmapped WAV reads happen HERE — page faults hit slack, never the callback
│
├─ Decode worker threads (one per active ClipDecoder, bounded, LRU-reaped)
│    • in-process FFmpeg decode of proxies, seek + decode-forward
│    • fill per-clip frame caches
│
└─ Job scheduler (subprocess farm)
     • priority queue of ffmpeg/ffprobe jobs
     • ≤ 2 concurrent transcodes (1 on < 6-core machines) + ≤ 2 light jobs
     • progress parsing, cancellation (kill), retry-once, quarantine
     • export jobs run in a dedicated worker process (see 07)

ffmpeg / ffprobe child processes (short- and long-lived)
     • probe, proxy transcode, thumbnails, waveform extraction, audio cache;
       export encoding is spawned by the export worker process (07)
```

## State flow (MVCC snapshots)

- `TimelineDocument` is the mutable model. It is mutated **only on the UI thread**,
  and only through `ITimelineCommand` objects (undo/redo, see 02).
- After every committed command, the UI thread builds an immutable
  `TimelineSnapshot` (cheap: shares immutable clip records) and publishes it:

  ```csharp
  TimelineSnapshot? _published;                    // read by engine threads
  void Publish(TimelineSnapshot s) { Interlocked.Exchange(ref _published, s); }
  ```

- Readers — audio mixer, compositor, decode prefetcher — grab the latest snapshot
  with `Interlocked` reads and work on a consistent view with **zero locks**.
- Each snapshot carries a monotonically increasing `Version`. Frame presentation
  records which version produced it (useful for debugging and export determinism).

## One preview frame, step by step

1. Present thread tick fires (aligned to display refresh, capped at timeline fps).
2. Read the master clock: `t = audioClock.Now` if playing, else playhead position.
3. Read the current `TimelineSnapshot`.
4. Resolve clips active at `t` (video bottom→top, images, audio list).
5. For each video clip, ask its `ClipDecoder` for the frame covering source time —
   cache hit → immediate; miss → async decode, and *stale-but-recent* frame may be
   returned so presentation never stalls (rules in 04).
6. Composite all layers into the back `SKBitmap` (Skia raster, ≤ 2 ms @ 540p).
7. UI present tick copies the back bitmap into `WriteableBitmap` (memcpy) and
   invalidates the preview control.
8. If neither clock, snapshot version, nor size changed since last frame → skip.

## Subprocess protocol (all ffmpeg/ffprobe invocations)

- Common flags: `-nostdin -hide_banner -loglevel error -nostats`
- Progress: `-progress pipe:1` → parse `frame=`, `out_time_us=`, `speed=`,
  `total_size=` key=value lines.
- **Always drain a child's stdout and stderr concurrently with any stdin
  writes** — a child fed on stdin whose output pipe fills stops reading stdin
  and deadlocks the writer (the export guard in 07 quantifies this; the rule
  applies to every stdin-driven ffmpeg job).
- Cancellation: kill process, delete temp files (written to
  `<cache>/<assetId>/tmp/`, renamed
  into place on success so partial files are never mistaken for complete ones).
- Failure: retry once; on second failure mark the asset/job quarantined with the
  last 2 KB of stderr for the UI tooltip. Never crash the app, never block the UI.
- Versions: bundled binaries are pinned; the in-process FFmpeg (Sdcb.FFmpeg) and
  the CLI tools should be the same FFmpeg major version. Recorded in
  `tools/ffmpeg/VERSION.txt`.

## Failure philosophy

- Global exception handlers: log + write a crash journal + autosave, then offer
  restart. Crashes are bugs to fix, but the user's work survives them.
- Engine bugs may drop a video frame or pause prefetch — they may never block the
  UI thread or glitch the audio output.
- Every long operation is cancellable within 200 ms.

## Solution layout

```
NinjaVideo.sln
src/
  NinjaVideo.App/           Avalonia entry point, views, TimelineControl, theming
  NinjaVideo.Core/          TimeCode, TimelineDocument, commands, snapshots,
                            project persistence (atomic save, autosave, journal)
  NinjaVideo.Media/         ffprobe/ffmpeg wrappers, proxy transcode, job farm,
                            thumbnails, waveform peaks, audio cache, ClipDecoder
  NinjaVideo.Audio/         miniaudio P/Invoke + C callback shim, feeder/mixer
                            (shared RT/offline), MasterClock
  NinjaVideo.Compositing/   IFrameResolver, Skia compositor, present loop
tests/
  NinjaVideo.Core.Tests/    model/command/undo property tests
  NinjaVideo.GoldenTests/   compositor golden-frame hashes, export determinism
  NinjaVideo.SoakTests/     playback soak with drift/memory telemetry (manual/CI nightly)
tools/
  ffmpeg/win64/ linux64/ osx64/ osxarm64/   bundled static binaries + VERSION.txt
  miniaudio/win64/ ...                        prebuilt miniaudio natives + callback shim
docs/plans/
```

## Performance budgets (preview @ 960×540, 30 fps)

| Operation | Budget | Notes |
|---|---|---|
| Compose one frame (Skia raster) | ≤ 2 ms | all layers, single pass |
| YUV→RGBA conversion per frame | ≤ 1 ms | swscale at 540p |
| Present memcpy to WriteableBitmap | ≤ 0.3 ms | 2.07 MB @ 540p RGBA |
| Audio mix per 10 ms block | ≤ 1 ms | 480 samples × 2ch, ≤ 4 clips |
| ffprobe (small file) | ≤ 300 ms | subprocess, off UI thread |
| UI hit-test + hover repaint | ≤ 1 ms | single-pass draw, no layout |
| GC during playback | gen0 only, 0 LOH churn | frame buffers pinned/native |
| Frame cache memory (global) | ≤ 256 MB | LRU eviction, see 04 |
| Timeline draw with 200 clips | ≤ 8 ms | virtualized to visible range |

If a budget is exceeded the degradation ladder in 04 engages — never blocking,
never dropping audio.
