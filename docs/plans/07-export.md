# 07 — Export

## Principles

1. **Reuse the compositor and mixer offline** — the exact code that previewed the
   timeline renders the export (rule 7). No second implementation to drift.
2. **Export from originals**, not proxies — quality is the point of the proxy
   workflow's existence.
3. **Deterministic** — same project → frame-hash-identical output, every run.
4. **Crash-isolated worker process** — export (decode of untrusted originals +
   compositing) runs in a headless child process using the same assemblies;
   a corrupt source kills the export, never the app (Rule 4 holds on every path —
   the app process only ever decodes its own well-formed proxies). The main app
   stays fully interactive (criterion 10); one export at a time, queued.
5. **Explicit colorimetry end to end** — no untagged matrix conversions anywhere
   (see Colorimetry below).

## Pipeline

```
ExportJob(preset)      [main process: dialog, queue, progress, cancel — via IPC]
 └─ spawns headless export worker process (same assemblies: compositor + resolver)
     1. Snapshot timeline (v = pinned TimelineSnapshot version)
     2. Audio FIRST: offline render of the whole mix to a WAV (same Mixer code,
        `MixMode.Offline`, 10 s blocks → pcm_s16le 48k stereo; fast — seconds
        for a 10-min timeline). ffmpeg opens the WAV as input 2 at spawn, so it
        must exist before the process starts.
     3. Spawn ffmpeg: rawvideo on stdin (we write), WAV as input 2; stdout
        carries `-progress pipe:1`, stderr carries errors.
     4. Video: for n in 0 .. totalFrames-1:
          t = n / presetFps
          frame = Compositor.Render(snapshot, t, presetResolution, ExportResolver)
          write BGRA (top-down) to ffmpeg stdin (loop on partial writes)
     5. Close stdin → ffmpeg finishes the mux → wait for exit; atomic rename to
        destination; progress/cancel relayed over IPC.
```

- **Pipe discipline (deadlock guard — not optional)**: while the frame loop
  writes 33 MB frames to stdin, the worker MUST concurrently drain ffmpeg's
  stdout and stderr on dedicated tasks (parsing `-progress` on the drain task).
  The math makes it a certainty, not a risk: `-progress pipe:1` emits
  ~150–200 bytes every ~0.5 s, so a 64 KB pipe buffer fills after ~5–7 minutes —
  ffmpeg blocks writing progress, stops reading stdin, and the export
  **deadlocks mid-stream**. Generalized in 01: any subprocess fed on stdin while
  producing stdout/stderr gets concurrent drain tasks, always.

### ExportResolver (originals, sequential, exact)

- Runs inside the **export worker process** — decoding untrusted original files is
  crash-isolated from the app (Rule 4; the app process never opens originals).
- Per clip: a decoder opened on the **original file** (not the proxy), driven
  sequentially: frames are requested in strictly increasing timeline order, so
  the decode is a streaming read with an 8-frame read-ahead on worker threads —
  no cache pressure, no random access (except at clip boundaries: one
  seek + decode-forward per clip entry, bounded by the original's GOP size).
- `TryGetFrame` **blocks** (with generous timeout — there is no real-time
  pressure offline) and never returns stale frames: export frames are exact.
- Same `SourceTime` mapping function as preview (03) — golden-tested so a 540p
  proxy frame at time `t` and the export frame at time `t` come from the same
  original frame index (for CFR sources; for VFR sources the mapping function
  defines the truth and both paths use it).
- Rotated sources: auto-rotation is an ffmpeg **CLI** feature, not an
  AVCodec/AVFormat behavior — the resolver transposes frames per
  `MediaAsset.RotationDegrees` so export frames are display-oriented, exactly
  matching the rotation-baked proxy preview.

### ffmpeg invocation

```
ffmpeg -nostdin -hide_banner -loglevel error -nostats \
  -f rawvideo -pixel_format bgra -video_size WxH -framerate FPS -i pipe:0 \
  -i <tmpMix>.wav \
  -map 0:v -map 1:a \
  -vf "scale=in_range=full:out_range=tv:out_color_matrix=bt709,format=yuv420p" \
  -colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv \
  <video encoder args> \
  -c:a aac -b:a 192k \
  -movflags +faststart \
  -progress pipe:1 \
  -y <cache>/tmp/export-<jobId>.mp4      → rename to destination
```

- Skia outputs BGRA (little-endian `SKColorType.Bgra8888`) — matches
  `-pixel_format bgra` with zero conversion.
- **Colorimetry is explicit**: BGRA stdin is full-range RGB with no matrix, and
  swscale's *default* for untagged RGB→YUV is BT.601 coefficients — the classic
  "colors look shifted after upload" bug at HD. The explicit
  `out_color_matrix=bt709` + stream-level tags pin the output to BT.709 so every
  player converts exactly as the compositor intended.
- Video duration is defined by the frame count (rawvideo input); the offline
  audio render is padded/truncated to exactly `totalFrames / FPS` so the mux is
  never short or long.
- Preset resolution ≠ project resolution: compositor renders at preset resolution
  (same letterbox math). Preset fps ≠ project fps: frames are sampled at
  `n / presetFps` — deterministic supersampling/subsampling, no audio impact.

### Colorimetry (pipeline-wide — the RGB frame is ground truth)

- ffprobe records `color_space` / `color_primaries` / `color_transfer` per video
  stream (03); untagged sources default to BT.709 for ≥ 720p, BT.601 below
  (v1 heuristic, stored on `MediaAsset.ColorMatrix`).
- Every YUV→RGB conversion (preview decode of proxies, export decode of
  originals) passes the source's probed matrix to swscale. **Never an untagged
  conversion** — swscale's BT.601 default is the classic HD color-shift bug, and
  it applies to the preview path just as much as to export.
- The compositor works in RGB; the export encode defines the output matrix as
  BT.709 (explicit flags + stream tags, above). BT.2020/HDR sources are a
  documented v1 non-goal: detected, warned in the UI, converted as 709.
- Round-trip property (golden test): for BT.709 sources, source YUV → RGB →
  composite → RGB → YUV must be faithful — verified by hashing the pre-encode
  BGRA frames of reference projects (Determinism section).

## Presets (fixed table, v1)

| Preset | Resolution/fps | Video (software) | Audio |
|---|---|---|---|
| Web 1080p30 | 1920×1080 @ 30 | libx264, CRF 20, preset medium | aac 192k |
| Web 1080p60 | 1920×1080 @ 60 | libx264, CRF 20, preset medium | aac 192k |
| Light 720p30 | 1280×720 @ 30 | libx264, CRF 23, preset fast | aac 160k |
| Master 4K30 | 3840×2160 @ 30 | libx264, CRF 18, preset medium | aac 256k |

- **Hardware variants**: at startup, probe hardware encoders once
  (query `-encoders`, then a ~1 s test encode that also **validates the quality
  args** — the achieved bitrate must not be pinned to the encoder wrapper's
  default, e.g. NVENC's 2 Mbps):
  `h264_nvenc` (NVIDIA), `h264_qsv` (Intel), `h264_amf` (AMD, Windows),
  `h264_vaapi` (Linux, Intel/AMD), `h264_videotoolbox` (Apple Silicon).
  When found, each preset gains a "(fast)" twin using the hardware encoder with a
  quality-equivalent setting (`-rc vbr -cq 21 -b:v 0 -preset p5` for NVENC — the
  `-b:v 0` avoids the same default 2 Mbps cap as the proxy path, 03 — `~q 55`
  for VideoToolbox). UI marks hardware/software on the button. The probe result
  also drives **proxy transcode arg selection** (03) — one probe, two consumers.
- Presets are code constants, not user-editable files — the product promise is
  "export to a known-good preset".

## 4K throughput (early gate)

- The CPU path composites 33 MB BGRA frames at 4K30 ≈ 1 GB/s through the
  worker→ffmpeg pipe, and x264 4K `medium` alone runs ~3–5 fps on 2019 hardware —
  expect ~3–8 fps end to end. Fine for 1080p (realtime or better); painful for
  a 10-min 4K master.
- **M5 gate**: measure the reference project's 4K export in the first week of M5.
  If below 0.5× realtime:
  - steer users to the hardware-encoder "(fast)" twins (encode is then fast, but
    the CPU pipeline still caps at ~10–20 fps — measure), and/or
  - add the **filter_complex fast lane**: a timeline → ffmpeg filter-graph
    compiler (`trim`/`concat`/`xfade`/`overlay`) that streams 4K entirely inside
    one ffmpeg process (hwaccel decode, no BGRA pipe). Trade-off: a second
    compositor implementation — accepted **only** with golden pixel-diff tests
    against the CPU compositor path on reference projects.
- ≤ 1080p stays on the single CPU compositor path — that's where the determinism
  guarantee (criterion 8) is hard-promise territory.

## Output

- Default path: `~/Videos/NinjaVideo/<projectName>-<preset>-<yyyyMMdd-HHmm>.mp4`
  (respects platform video/ movies dir), editable in the export dialog.
- Overwrite protection: confirm dialog (one of the two allowed modals) only when
  the target exists; always write to tmp + rename.
- Disk pre-check: estimated space = raw pipe traffic is streamed (not stored) but
  audio WAV + final file estimates are checked; refuse with a clear message
  (no partial exports left behind).

## Progress, cancellation, failure

- Progress: frames done / total (from `-progress pipe:1` `frame=`), encode fps,
  ETA, elapsed. Shown in the status bar + a toast on completion with a
  "reveal in file manager" action.
- Cancel: terminate the worker process tree (worker + its ffmpeg), delete tmp —
  within 200 ms; the app state is untouched.
- Failure: retry once; then a toast with the stderr tail; never blocks the UI.
  A worker crash (corrupt source mid-export) surfaces the same way — the app
  itself never crashes.
- The UI remains fully interactive during export (criterion 10) — export decode
  and compositing never run in the app process at all (worker process, per 01/09).

## Determinism & validation (per 09)

- Golden test: reference project → export → hash each composited RGBA frame
  (SHA-256) before the encode step; hashes must match across runs and machines.
- Soak: 10-min timeline exported twice → identical frame hashes; software encoder
  output also compared by file hash (hardware encoders excluded from file-hash
  comparison — only pre-encode frame hashes are checked there).
