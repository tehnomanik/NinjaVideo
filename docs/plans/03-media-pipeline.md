# 03 — Import & media pipeline

Everything heavy runs as an **ffmpeg/ffprobe subprocess** (per 01). The UI is
never blocked; assets are editable (position-wise) the moment probing finishes.

## Import flow

```
user drops/selects files
  └─ per file (concurrent ≤ 2): ffprobe ────────▶ MediaAsset(Probing→Ready)
        │
        └─ queue jobs by kind:
             Video:  [audio cache] → [proxy transcode] → [filmstrip thumbs]
                     (waveform runs in parallel from the audio cache job)
             Audio:  [audio cache] → [waveform]        (no proxy)
             Image:  [single thumbnail]
```

- Asset `State`: `Probing → Ready → Transcoding → ReadyWithProxy`.
- The user can place and move clips as soon as `Ready` (probe done). Video preview
  for a clip starts once its proxy exists; before that the clip draws as a flat
  placeholder block (no video frames requested from originals — rule 3).

## ffprobe

```
ffprobe -nostdin -hide_banner -loglevel error \
        -print_format json -show_format -show_streams <file>
```

Consumed per stream: `codec_type`, `codec_name`, `width/height`, `pix_fmt`,
`avg_frame_rate`, `r_frame_rate`, `sample_rate`, `channels`, `duration`,
`color_space`, `color_primaries`, `color_transfer` (colorimetry, see 07), and the
`side_data_list` **displaymatrix rotation** (ffmpeg ≥ 7: `display_orientation`);
format-level: `duration`, `format_name`, `bit_rate`.

**Rotation**: `MediaAsset` stores **display** dimensions (width/height swapped for
90°/270°) plus the rotation angle. Vertical phone video is *coded* 1920×1080 with
a 90° displaymatrix — storing unrotated dimensions would break every aspect-ratio
and letterbox calculation downstream.

**VFR heuristic**: treat as VFR when `avg_frame_rate != r_frame_rate` (±1%),
or `avg_frame_rate` is `0/0`, or format is `mov,mp4` **and** the file comes from a
phone/camera (heuristic only — it doesn't matter much because *every* video gets a
CFR proxy anyway; the flag just informs the proxy fps choice).

## Proxy transcode (every video asset, always)

Goals: small (≤ 540p), CFR, short GOP for fast random access, yuv420p baseline.

```
HARDWARE PATH (preferred — reuses the 07 startup probe; NVENC shown):

ffmpeg -nostdin -hide_banner -loglevel error -nostats \
       -hwaccel auto -i <src> -map 0:v:0 -an \
       -vf "scale=-2:'min(540,ih)',format=yuv420p" \
       -fps_mode cfr -r <FPS> \
       -c:v h264_nvenc -preset p2 -rc vbr -cq 23 -b:v 0 \
       -g <round(FPS)> -keyint_min <round(FPS)/2> \
       -progress pipe:1 \
       -y <cache>/<assetId>/tmp/proxy.mkv   → rename to <cache>/<assetId>/proxy.mkv

SOFTWARE FALLBACK:

ffmpeg -nostdin -hide_banner -loglevel error -nostats \
       -i <src> -map 0:v:0 -an \
       -vf "scale=-2:'min(540,ih)',format=yuv420p" \
       -fps_mode cfr -r <FPS> \
       -c:v libx264 -preset ultrafast -tune fastdecode -crf 23 \
       -g <round(FPS)> -keyint_min <round(FPS)/2> \
       -progress pipe:1 \
       -y <cache>/<assetId>/tmp/proxy.mkv   → rename to <cache>/<assetId>/proxy.mkv
```

- **Proxy encoder policy — hardware first, disposable quality** (ADR-009): the
  proxy is preview-only media; export never reads it, so proxy *encoder*
  determinism is a non-requirement (the time-mapping guarantee below is
  timestamp-based and encoder-independent). Speed rules:
  - **Hardware when probed**: reuse the startup encoder probe (07 — one probe,
    two consumers). `-hwaccel auto` **before `-i`** gives best-effort hardware
    decode; frames return to system memory for the CPU `scale` filter and then
    upload to the hardware encoder — not zero-copy, but it removes the CPU
    4K HEVC/AV1 decode bottleneck: 4K imports transcode ~3–5× faster (smaller
    gains on ≤ 1080p sources) and the CPU stays free for the UI. Per-encoder
    quality args (fastest sensible preset): `h264_nvenc -preset p2 -rc vbr
    -cq 23 -b:v 0` — the `-rc vbr -b:v 0` part is a **driver-robustness
    requirement**, not a preference: `-cq` alone leaves the wrapper's default
    2 Mbps average bitrate active, and some driver versions let that silently
    cap quality regardless of `-cq`; `-b:v 0` zeroes the bitrate so the quality
    target governs — likewise `h264_qsv -global_quality 23 -preset veryfast`,
    `h264_amf -quality speed`,
    `h264_vaapi` (per-platform device + format plumbing),
    `h264_videotoolbox -q 55`. GOP flags are best-effort on hardware encoders
    (`-g` honored; `-keyint_min` approximated).
  - **Software fallback `ultrafast + fastdecode`**: ~2× faster to transcode than
    the previous `veryfast`, and the simpler stream (no CABAC, no deblocking)
    decodes faster in the in-process preview decoder — directly raising the
    effective decode-forward rate for backward scrubbing (04). Costs:
    ~20–40 % larger files and slightly softer quality — irrelevant for
    disposable cache media.
  - **Failure handling**: the startup probe gates availability; if a hardware
    encode still fails mid-job, the farm's single retry **switches to the
    software arg set** (proxy-job retry ≠ same-args retry).
  - The ≤ 2 concurrent transcode cap (farm) stays within consumer NVENC session
    limits.

- `<FPS>`: source `avg_frame_rate` if CFR and sane (24000/1001 … 60); for VFR pick
  the nearest standard rate of {23.976, 24, 25, 29.97, 30, 50, 59.94, 60}.
- 1-second GOP (`-g = FPS`) trades proxy bitrate for seek responsiveness — scrub
  quality is the point of the proxy.
- No audio track in proxies (`-an`): preview audio always comes from the original
  via the audio cache, so it never suffers generation loss and playback works
  before the proxy is finished.
- Requires FFmpeg ≥ 6 (`-fps_mode`; older used `-vsync cfr` — bundled builds are
  pinned, see `tools/ffmpeg/VERSION.txt`).
- Progress: `out_time_us / duration` → asset `ProxyProgressPercent`.
- Result size ≈ 1–2.5 % of the original (540p; `ultrafast` and hardware encoders
  compress somewhat worse than `veryfast` — fine for a disposable cache) —
  surfaced in UI.
- **Rotation is baked into the proxy**: the ffmpeg CLI auto-rotates by default
  (keep it ON) — proxies are display-oriented, so preview decode never transposes.
  Export decodes originals in-process and handles rotation explicitly (07).
- **Color tags are carried onto the proxy** (YUV→YUV doesn't change the matrix):
  set `-colorspace/-color_primaries/-color_trc` from the probed stream values so
  the proxy's color identity matches the original.
- **Two-phase scheduling (import responsiveness)**: phase 1 transcodes the first
  ~15 s of every pending video asset round-robin into `proxy-head.mkv` — a large
  import becomes previewable within seconds; phase 2 fills the full `proxy.mkv`
  in timeline-relevance order (selected clip > playhead-adjacent > timeline
  order). The preview resolver uses the full proxy when present, otherwise the
  head proxy for source times < 15 s (the first 15 s is encoded twice —
  negligible cost). Asset state stays `Transcoding` until the full proxy lands;
  the resolver simply checks which files exist.
  - **Handoff when the full proxy lands**: bump the asset's decoder-generation
    counter; any ClipDecoder still open on `proxy-head.mkv` is signaled to
    reopen on `proxy.mkv` at its current position (04) — otherwise playback
    runs into EOF at 15 s and drops frames.
  - **Windows file locking**: an open AVFormatContext holds a share-read handle
    that blocks **delete/rename** of that file on Windows (FFmpeg opens without
    `FILE_SHARE_DELETE`; POSIX deletes are unaffected), so `proxy-head.mkv` is
    not deleted at handoff — deletion is deferred until the decoder closes the
    handle, or left to cache GC. GC passes must **skip locked files/folders and
    retry on a later pass**: on Windows, a directory containing an open file
    cannot be removed at all.

**Time mapping guarantee**: the proxy is a full-length, time-aligned copy —
proxy frame at source time `t` ⇔ original frame at source time `t`. All timeline
math uses **source time** (per 02); whether preview resolves against proxy or
export resolves against originals is purely a resolver choice (04/07). One shared
`SourceTime → (frame covering it)` mapping function, tested by golden tests.

## Audio cache (WAV)

```
ffmpeg -nostdin -hide_banner -loglevel error \
       -i <src> -map 0:a:0 -vn \
       -c:a pcm_s16le -ar 48000 -ac 2 \
       -y <cache>/<assetId>/tmp/audio.wav  → rename to <cache>/<assetId>/audio.wav
```

- 192 KB/s → a 30-min clip ≈ 330 MB on disk; read by the feeder/mixer via
  **memory-mapped file** — zero resident RAM cost; page faults resolve as
  kernel I/O on the feeder thread, absorbed by its ring slack (04).
- s16 precision is source-appropriate for v1; switching to `pcm_f32le` doubles
  disk and is a one-line change if ever needed.
- Mixer converts s16→f32 while mixing (cheap: 1 multiply per sample).

## Filmstrip thumbnails

Run after the proxy exists (fast seeking on the small file):

```
ffmpeg -nostdin -hide_banner -loglevel error \
       -i <cache>/<assetId>/proxy.mkv \
       -vf "fps=0.5,scale=192:-2" -q:v 4 \
       -y <cache>/<assetId>/thumbs/%06d.jpg
```

- 1 frame / 2 s, 192 px wide, ~10 KB each → a 10-min clip ≈ 3 MB.
- Frame *n* ↔ source time `2n` seconds (CFR proxy, fps filter cadence — verified
  by a unit test against `-frame_pts` output).
- TimelineControl blits these into clip bodies (05). Before the proxy is ready,
  clips draw as flat placeholder blocks.

## Waveform peaks

```
ffmpeg -nostdin -hide_banner -loglevel error \
       -i <src> -map 0:a:0 -vn -ac 1 -ar 8000 \
       -f s16le pipe:1
```

- Read the pipe in chunks; accumulate **min/max per 8 samples** → 1000
  min-max pairs per second of audio.
- Persist `<cache>/<assetId>/wave.bin`:

  ```
  header: magic "NVWV", version u16, sampleRate u32 (8000),
          bucketsPerSec u32 (1000), bucketCount u64
  payload: interleaved i16 min,max × bucketCount   (~4 KB/s of audio)
  ```

- Rendering per pixel: aggregate buckets in the covered time range (max of max,
  min of min) — resolution-independent at any zoom.
- 1000 buckets/s is pixel-accurate down to ~100 px/s; deeper zoom shows the same
  curve (re-extraction at higher resolution is a v2 note, not v1).

## Subprocess farm

- One `JobQueue` with priorities: `UserVisible` (thumbs for visible clips) >
  `Import` (probe/transcode/audio cache) > `Background` (GC, cleanup).
- Concurrency caps: ≤ 2 transcodes (1 on < 6-core machines), ≤ 2 light jobs —
  configurable in settings (reduce on weak machines). Proxy jobs follow the
  two-phase scheduling order above; export jobs are not queued here at all —
  they run in the dedicated worker process (07).
- Each job: temp output in `<cache>/<assetId>/tmp/` → atomic rename on success; kill on
  cancel; retry once on non-zero exit; quarantine asset on second failure with
  stderr tail (2 KB) attached for the UI.
- Hostile-file corpus in tests: truncated files, header-only, absurd dimensions
  (e.g. 20000×20000), zero-byte, wrong-extension, deeply-nested containers —
  none may crash or hang the app (watchdog: kill jobs exceeding 2× median time).

## Media relinking & fingerprints

- `Fingerprint = "<lengthBytes>-<mtimeUtcTicks>"`, stored per asset.
- On project load, verify each asset; mismatch → relink flow (02).
- The cache is keyed by fingerprint, so a relink to a byte-identical file reuses
  all caches; a changed file maps to a new asset id (the old cache becomes
  GC-eligible).
