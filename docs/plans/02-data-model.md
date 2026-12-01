# 02 — Data model, edits, and persistence

## Time representation

- `TimeCode` wraps a `long` of **Flicks** (1 / 705,600,000 s) — the unit chosen so every
  standard video rate (23.976/24/25/29.97/30/50/59.94/60) **and** audio rate
  (44.1/48 kHz) divides it exactly: one 30 fps frame = 23,520,000 flicks; one
  29.97 fps frame = 23,543,520 flicks; one 48 kHz sample = 14,700 flicks.
  (Rejected: 100 ns `TimeSpan` ticks — a 30 fps frame is 333,333.33 ticks, so
  frame-quantized times are irrational and repeated rounding breaks the exact
  tick equality the adjacency invariants rely on.)
  - `TimeCode.FromSeconds(double)`, `.Seconds`, `FromFrames(n, fps)`, `.TotalFrames(fps)`
  - All persisted times are **quantized to the project frame grid** on edit commit —
    exact in Flicks, so comparisons use tick equality safely.
  - UI math converts to double seconds only for rendering/hit-testing, then
    re-quantizes.
- Project frame rate is fixed at project creation (default 30; offered 24/25/30/50/60).
  Changing it later is a non-goal in v1.
- Project canvas resolution default 1920×1080, fixed at creation (v1).
- Audio: fixed 48 kHz stereo f32 internally, regardless of source.

## Core records (C# shape)

```csharp
enum MediaKind { Video, Audio, Image }
enum AssetState { Probing, Ready, Transcoding, ReadyWithProxy, Failed, Quarantined }

record MediaAsset(
    Guid Id,
    MediaKind Kind,
    string OriginalPath,
    string Fingerprint,        // "<size>-<mtimeUtcTicks>" for relinking
    TimeCode Duration,
    Rational SourceFps,        // video only
    int Width, int Height,     // video only — DISPLAY dims (rotation-corrected)
    int RotationDegrees,       // video only — displaymatrix: 0/90/180/270
    string ColorMatrix,        // video only — probed bt709/bt601/…; drives YUV↔RGB
    AssetState State,
    int ProxyProgressPercent,
    string? ErrorSummary       // last 2 KB stderr tail on failure
);

record Track(
    Guid Id,
    TrackKind Kind,            // Video | Audio
    string Name,               // "V1", "A1", ...
    double Gain,               // 0..1.5
    bool Muted, bool Locked, int HeightPx
);

record Clip(
    Guid Id,
    Guid AssetId,
    Guid TrackId,
    TimeCode SourceIn,         // asset-local start
    TimeCode Length,           // source == timeline length (speed is 1.0 in v1)
    TimeCode TrackStart,       // timeline-local position
    double Gain,               // audio contribution 0..1.5
    TimeCode FadeIn, FadeOut,  // audio+video fade lengths, ≤ Length
    bool MuteSourceAudio       // set true on video clips after "detach audio"
);

record Transition(
    Guid Id,
    Guid TrackId,
    Guid LeftClipId, Guid RightClipId,
    TransitionType Type,       // CrossFade, DipToBlack, DipToWhite, WipeLeft, WipeRight
    TimeCode Duration          // frame-quantized; centered on the cut
);

record TimelineDocument(
    ProjectSettings Settings,  // fps, resolution, audio rate
    ImmutableArray<MediaAsset> Assets,
    ImmutableArray<Track> Tracks,
    ImmutableArray<Clip> Clips,
    ImmutableArray<Transition> Transitions
);
```

`TimelineSnapshot` is the same data plus a `Version`, published per 01.

- `Width/Height` are **display** dimensions — swapped vs the coded dimensions when
  `RotationDegrees` is 90/270 (vertical phone video is *coded* 1920×1080 + 90°
  displaymatrix; storing unrotated dims would break every aspect-ratio and
  letterbox calculation). `ColorMatrix` feeds every swscale conversion in preview
  and export (07 colorimetry).

## Invariants (enforced by command layer + property tests)

1. `clip.SourceIn + clip.Length ≤ asset.Duration` for Video/Audio assets.
   `MediaKind.Image` is **exempt** — stills have no source duration: any length is
   valid, `SourceIn` is fixed at 0, and images count as having **infinite
   transition handles**.
2. Clips on a track are **non-overlapping** and sorted by `TrackStart`; gaps are
   simply absence of a clip.
3. `clip.Length > 0`; `FadeIn + FadeOut ≤ Length`.
4. `clip.TrackStart ≥ 0`.
5. Transition: `Left` and `Right` are adjacent on the same track;
   `duration/2 ≤ left tail handle`, `duration/2 ≤ right head handle`
   (handles = unused media beyond the cut inside the assets, see 06);
   `duration ≤ min(left.Length, right.Length)` (image clips: infinite handles,
   invariant 1).
6. Video assets may be placed on video tracks, or on audio tracks when backing a
   detached-audio clip (`DetachAudio`); audio→audio track only, image→video track only.
7. Speed is always 1.0 in v1 → `SourceIn/Length/TrackStart` move together.

## Commands & undo/redo

```csharp
interface ITimelineCommand {
    string Title;                                  // for undo menu
    TimelineDocument Apply(TimelineDocument doc);  // returns the NEW document
    TimelineDocument Revert(TimelineDocument doc); // (immutable records + `with`)
}
```

- Commands are **pure document→document transforms** (records + `with`-expressions),
  executed on the UI thread; undo = swap back to the previous document the stack
  kept; each commit publishes a fresh `TimelineSnapshot` (MVCC per 01). The journal
  serializes command records, not whole documents.
- `CommandStack` holds ≤ 500 entries, with **transactions**:
  `BeginTransaction(title)` … drag mutations … `CommitTransaction()` → one undo
  step; `CancelTransaction()` restores the pre-transaction document (ESC during drag).
- Initial command set:

| Command | Semantics |
|---|---|
| `AddClip` | Insert clip at track/time (after overlap resolution: push to next free slot) |
| `MoveClip` | New track (if kind matches) + new start, snapped |
| `TrimClip` | Change `SourceIn`/`Length`/`TrackStart` by one edge; `RippleMode` flag decides whether neighbors shift (`Ripple`) or a gap remains (`Gap`) |
| `SplitClip` (razor) | At timeline time `t` inside a clip: left keeps `TrackStart`, `Length = t−start`; right gets `TrackStart = t`, `SourceIn += t−start`, `Length = oldLen − (t−start)`. Fades/transition handling: fades clamp to new lengths; transitions on the cut point are removed |
| `DeleteClip` | Remove; ripple mode optionally closes the gap |
| `DetachAudio` | For a video clip with audible source audio: set `MuteSourceAudio = true` on it and create an audio clip on the first audio track at the same `TrackStart`, same `SourceIn`/`Length`, same gain. The two clips are independent afterwards |
| `SetClipProps` | Gain, fades, mute-source-audio |
| `AddTransition` / `RemoveTransition` / `SetTransition` | See 06 |

## Edit semantics details

- **Snapping** (in 05 UI, but the model exposes the primitive):
  `Snap(t, candidates[], thresholdTicks)` → nearest candidate within threshold.
  Candidates: clip edges (visible ones), playhead, 0, grid marks, transition centers.
- **Ripple vs gap**: a global mode (toggle `R`, per-op Shift override). Applies to
  trim, move, delete on a single track: ripple shifts all later clips on that track
  by the delta; gap leaves them untouched. Cross-track ripple is a non-goal.
- **Images**: `MediaKind.Image` assets behave like video clips whose every frame is
  the same still. Default length 4 s, freely trimmable, `SourceIn` fixed at 0 (no
  pan/zoom in v1). Duration bounds and transition handle caps don't apply —
  images have no source duration and infinite handles (invariant 1).
- **Audio-only assets**: no proxy (no video), only waveform + audio cache.
- **Video without audio**: no audio cache, `DetachAudio` disabled.

## Project persistence

### File format — `project.nvp` (JSON, UTF-8, no BOM)

```jsonc
{
  "schemaVersion": 1,
  "settings": { "fps": 30, "width": 1920, "height": 1080, "sampleRate": 48000 },
  "assets":   [ /* MediaAsset minus runtime fields; paths absolute + fingerprint */ ],
  "tracks":   [ ... ],
  "clips":    [ ... ],
  "transitions": [ ... ]
}
```

- Runtime fields (`State`, `ProxyProgressPercent`) are re-derived on load by
  checking cache files' existence and queueing re-generation as needed.

### Atomic save algorithm

1. Serialize to `project.nvp.tmp` (same directory).
2. Flush + `FileStream.Flush(true)` (fsync).
3. `File.Replace(tmp, target, backupPath)` on Windows; `File.Move` + rename dance
   (`rename()` is atomic) on macOS/Linux — wrapped in one `AtomicFile` helper.
4. Rotate: keep `project.nvp.bak` (previous good) and
   `project.autosave-1..5.nvp` (30 s cadence when dirty, and on major events).

A hard kill at any point between steps leaves either the old or the new complete
file — never a partial one.

### Journal (crash recovery booster)

- Optional append-only command log (`project.journal`): every committed
  transaction appends `{version, command deltas}`.
- On open, if `.nvp` is older than the journal, replay forward; then truncate.
- Worst-case loss without journal: ≤ 30 s (autosave). With journal: ≤ 1 command.

## Disk layout (cache root)

| OS | Root |
|---|---|
| Windows | `%LOCALAPPDATA%\NinjaVideo\` |
| macOS | `~/Library/Application Support/NinjaVideo/` |
| Linux | `$XDG_DATA_HOME/NinjaVideo/` (default `~/.local/share`) |

```
<root>/
  cache/<assetId>/               # GLOBAL, fingerprint-keyed — shared across projects
    audio.wav                    # pcm_s16le 48k stereo (mmap-read by the audio feeder)
    proxy.mkv                    # CFR ≤540p x264, no audio (rotation baked)
    proxy-head.mkv               # first ~15 s — early preview (03 two-phase)
    thumbs/%06d.jpg              # filmstrip, 1 per 2 s, 192 px wide
    wave.bin                     # min/max peak pairs @ 1000/s (see 03)
    tmp/                         # in-flight outputs, cleaned on open
  projects/
    <projectId>.manifest         # assetIds referenced (updated on save) — GC input
  logs/                          # rotating app log + crash journals
```

- `assetId = hash(fingerprint)` → **two projects importing the same file share one
  cache folder** (identical bytes → identical fingerprint → identical id).
- Cache GC/eviction (on open + "Clean unused caches" in settings) deletes a cache
  folder only when it is (a) referenced by no project manifest, (b) not referenced
  by any *open* project, and (c) not accessed within a 30-day grace period; live
  caches evict LRU-by-last-access under the disk cap. Deleting a project does NOT
  delete its caches (by design — the clean tool reclaims them). Locked files —
  held open by ClipDecoders on Windows, which blocks delete/rename (03) — are
  skipped and retried on a later pass.
- The manifests are the reference registry that makes global sharing and safe GC
  coexist (the per-project layout alternative was rejected: it duplicated caches
  for the same file across projects).
- Fingerprint (size + mtime) is a weak-ish cache key; a content hash is the robust
  upgrade — deferred (costs a full file read), noted in 09.

## Asset relinking

- On load, each asset verifies `path exists && size/mtime matches fingerprint`.
- Mismatch → inline banner "N media files need relinking" → file picker →
  new path validated against fingerprint (size/mtime) or duration+streams match →
  command `RelinkAsset` (undoable). Caches keyed by fingerprint stay valid when the
  fingerprint matches; otherwise caches regenerate in the background.
