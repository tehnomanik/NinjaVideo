# 05 — Timeline UI

One rule dominates: **the timeline never has per-clip controls.** A 200-clip
timeline is one custom `Control` drawn in a single Skia pass, hit-tested manually.
This is what keeps pan/zoom/drag at 60 fps.

## Window layout

```
┌──────────────────────────────────────────────────────────────────────────┐
│ toolbar: import | split | ripple ⇄ | snap | zoom −/+ fit | export        │
├────────────┬────────────────────────────────────────────┬────────────────┤
│ media bin  │                                            │  inspector     │
│ (240px,    │              preview                       │  (280px,       │
│ virtual    │        (compositor output,                 │  collapsible)  │
│ list,      │         letterboxed, fit)                  │                │
│ search)    │                                            │                │
│            ├────────────────────────────────────────────┤                │
│            │ transport: ⏮ ⏯ ⏭ | 00:00:12:18 | vol | ▂▃ │                │
├────────────┴────────────────────────────────────────────┴────────────────┤
│ time ruler + snapping guides                                              │
│ ┌ track headers ┬ clips ──────────────────────────────────────────────┐  │
│ │ V1  🔇 🔒     │ ▓▓▓▓▓▓▓▓▓▓ │crossfade│ ▓▓▓▓▓▓ │    gap    │ ▓▓▓▓▓ │  │
│ │ A1  🔇        │ ~~~~~~~~waveform~~~~ │ ~~~~~~ │          │ ~~~~ │  │
│ │ A2           │            │ (drag header edge to resize)           │  │
│ └───────────────┴──────────────────────────────────────────────────────┘  │
│ status bar: state • proxy/job progress • quality/drop indicator          │
└──────────────────────────────────────────────────────────────────────────┘
```

- Default tracks: V1, A1, A2. "+" adds a track (max 4 video / 4 audio in v1 — the
  architecture has no limit; the *UI* stays lean).
- Minimum window 1280×800; preview panel and inspector collapsible.
- Theme: Fluent v2, dark default; DPI-aware via Avalonia.

## TimelineControl (custom control)

### Draw order (single pass)

1. Track lane backgrounds (alternating subtle shades), grid ticks at adaptive
   intervals (frames / seconds / 10 s / minute depending on zoom).
2. Clip bodies: fill by media kind (video = blue-gray, image = purple-gray,
  audio = green-gray) with rounded 2 px corners.
3. Clip content: filmstrip thumbnails (blit JPEGs at ~ thumbnail-native scale),
   waveform (draw from peak cache for the *visible* time range only), fade
   triangles, mute indicators, detached-audio link marker.
4. Transition brackets (amber) over cuts.
5. Selection outline + trim handles (6 px edges when hovered).
6. Snapping guides (vertical line + diamond at the snap candidate while dragging).
7. Playhead (line + ruler grab handle), scrub shadow during scrub.

### Virtualization

- Visible time range `[t0, t1]` from scroll offset + zoom; only clips intersecting
  it are drawn (sorted array → binary search for the range).
- Waveform and thumbnails sample their caches **per visible pixel column**; when a
  clip's on-screen **width falls below ~24–40 px**, thumbnails/waveforms are
  sub-pixel — the clip degrades to a flat fill.
- Zoom: `Ctrl+wheel` anchored at the pointer; range 0.02–8 px/frame (≈ 5 s/screen
  … 4 frames/screen at 1080p width). Horizontal pan: `wheel`, `shift+wheel`,
  middle-button drag. `Fit` button/keyframe: zoom to project length.
- Track headers are a separate column control (name, mute, lock, height drag);
  reordering tracks is v2 (drag header with Alt).

### Interaction state machine

```
Idle ──hover──▶ Hover(body | edgeL | edgeR | cut | ruler | empty | transition)
Hover ──press──▶ Dragging(move | trimL | trimR | scrub | transitionDur) ──release──▶ Idle
Dragging ──ESC──▶ CancelTransaction → Idle (model restored to pre-drag snapshot)
```

- Hit-test priority (top to bottom): transition bracket > clip edge (6 px) >
  clip body > track lane empty space > ruler.
- Every drag wraps a command **transaction** (02): model mutates live during the
  drag (so preview/audio follow live — snapshot re-publish ≤ 100 ms), commit on
  release = one undo step, ESC cancels cleanly.
- **Snapping** while dragging: candidates = visible clip edges, playhead, 0,
  grid marks (when zoomed ≥ 1 px/frame), transition centers; threshold 8 px →
  ticks; magnet toggle in toolbar; hold `Alt` to bypass for one gesture (`Alt` is
  exclusively the snap bypass — the ripple-mode override is `Shift`, below).
- **Ripple mode** (`R` toggle, toolbar indicator, `Shift` per-op override):
  affects move/trim/delete on the same track — ripple shifts later clips, gap
  leaves them (02 semantics).
- Drag-from-bin: DragDrop payload = asset id; drop target = track + time;
  audio files dropped on a video track auto-create/find an audio track instead.
  Double-click in bin = insert at playhead on the default track.
- Context menu (right-click, minimal): Split at playhead · Detach audio ·
  Delete · Ripple delete · Transition ▸ (when on a cut) · Properties.
- Multi-select: single selection in v1 (marquee + ctrl-click is the first
  post-v1 UI addition; the command layer already supports batch variants).

### Drawing performance guard

- Target ≤ 8 ms per timeline redraw with 200 clips (budget in 01). Any regression
  → profile before shipping the milestone; never accept "it's a bit slow".

## Keyboard map

| Key | Action |
|---|---|
| `Space` | Play / pause |
| `←` / `→` | Step 1 frame; `Shift+←/→` = 1 s |
| `Home` / `End` | Go to start / end |
| `S` (or `Ctrl+K`) | Split (razor) at playhead (all armed tracks? no: selected clip, or all clips under playhead if none selected) |
| `Del` | Delete selection (ripple per mode) |
| `R` | Toggle ripple mode |
| `M` | Mute selected track |
| `Ctrl+Z` / `Ctrl+Y` | Undo / redo |
| `Ctrl+S` | Save |
| `Ctrl+E` | Export dialog |
| `+` / `−` / `F` | Zoom in / out / fit |
| `I` / `O` | (v2) mark in/out |
| `J` `K` `L` | (v2) shuttle |

## Media bin

- Virtualized list: thumbnail, name, duration, status chip
  (`transcoding 42%` / ready / failed — tooltip shows the ffmpeg stderr tail).
- Search-as-type over filename; sort by name/date/duration.
- Drag to timeline or double-click to insert at playhead.
- Import button + window-level file drop; imports always non-blocking; progress
  as a toast + per-asset chip.

## Inspector (contextual, right)

- **Clip selected**: asset name, in/out (frames + `hh:mm:ss:ff`), duration,
  gain slider (audio), fade in/out (frames, drag handles also exist on-clip),
  mute-source-audio toggle, transition info if adjacent.
- **Transition selected**: type dropdown, duration (frames).
- **Nothing selected → project**: fps, resolution, audio rate (read-only v1),
  total duration, cache usage + "clean unused caches".

## Preview & transport

- Preview shows compositor output, letterboxed into the available space.
- Transport: play/pause, prev/next frame, loop (v2), time display
  (`hh:mm:ss:ff` + total frames), volume slider, stereo peak meter (30 dB range,
  fed from the mixer at no extra cost — 04).
- Quality indicator chip: current preview resolution + dropped-frame count
  (tooltip: degradation ladder state) — surfaces honesty during development.

## Non-negotiables

- No modal dialogs except export-confirm and relink-prompt. Everything else is
  toasts (bottom-right, non-blocking) or inline panels.
- All lists virtualized; all long operations to progress + cancel ≤ 200 ms.
- Empty states are useful: empty timeline shows "drop media here or press
  Ctrl+I"; empty bin shows import affordance.
