# 06 — Transitions

Small by design: five types, one placement metaphor, one shared blending path
used by preview **and** export.

## Model

- `Transition { TrackId, LeftClipId, RightClipId, Type, Duration }` — lives on a
  **cut** between two adjacent clips on the same track (invariants in 02).
- **Centered window semantics**: for a cut at timeline time `C`, the transition
  occupies `[C − D/2, C + D/2)`. Clip *timeline positions never change* — the
  transition is a **rendering-only overlap**: during the window, the compositor
  reads BOTH clips using the plain per-clip mapping
  `source = clip.SourceIn + (t − clip.TrackStart)`:

  - the **left** clip therefore runs *past* its nominal out-point into its tail
    handle (at the window midpoint it sits exactly at its cut);
  - the **right** clip starts *early*, reading its head handle (offset negative
    relative to its `TrackStart` in the first half of the window; at the midpoint
    it sits exactly at its in-point).

  This is the standard centered dissolve: **continuous at both window edges** —
  no source-time jumps, no skipped content — and at p = 0.5 the blend mixes
  exactly the two frames that met at the cut.

- This requires **media handles** beyond the trim points:
  - left tail handle = `asset.Duration − (left.SourceIn + left.Length)` ≥ D/2
  - right head handle = `right.SourceIn` ≥ D/2
  - plus `D ≤ min(left.Length, right.Length)` (sanity).
- If handles are missing, `AddTransition` is rejected with an actionable message:
  "Needs 6 more frames of media before the cut" — never a silent failure.
- Default duration: half a second (`FPS/2` frames), frame-quantized, editable
  by dragging the bracket or typing frames in the inspector.
- Razor through a transition region removes the transition (v1: no transition
  splitting).
- **Audio tracks may host transitions** (e.g., crossfading two music clips on A1):
  same centered semantics; v1 allows **CrossFade only** on audio tracks (dips/wipes
  are video-only). On video tracks, a transition crossfades whatever audio the two
  clips still carry — clips with `MuteSourceAudio == true` contribute nothing. A
  detached A-clip pair is independent of its source V-clip's transition: add a
  transition on the audio track separately if the audio cut should match.

## Types (v1)

| Type | Video (p = progress 0→1 across the window) | Audio |
|---|---|---|
| Crossfade | `lerp(A, B, p)` (premultiplied alpha lerp) | equal-power crossfade |
| Dip to black | A fades to black over [0, 0.5), B fades in over [0.5, 1] | equal-power crossfade continues (dip affects video only) |
| Dip to white | same with white | same |
| Wipe left | B clipped to `x < width·p`, over A | equal-power |
| Wipe right | mirrored | equal-power |

- Curves are linear in v1 (a smoothstep variant is a one-line v2 upgrade; the
  curve function is a single shared `Ease(p)` so preview and export cannot diverge).

## Audio crossfade (mixer integration)

- During the window, the mixer (04) treats the pair as two simultaneous
  contributions with gains from **equal-power** curves:
  `gainL = cos(π/2 · p)`, `gainR = sin(π/2 · p)` — sum stays ~unity for
  correlated signals, no level dip, no click.
- The reads use the same plain source-time mapping as video (the left clip runs
  into its tail handle, the right starts early in its head handle), so audio and
  video transitions are perfectly aligned and handle-checked together.

## Rendering (compositor integration)

- In the per-track pass (04), when `t` falls inside a transition window:
  1. Resolve both clips' frames through the same `IFrameResolver`
     (preview → stale-allowed proxy frames; export → exact original frames).
  2. Blend per the type table into a scratch bitmap (reused, pooled).
- Budget: blending adds ≤ 1 ms/frame at 540p; prefetcher keeps both clips'
  decoders warm through the window (both clips count as "active" — see the
  decoder lifecycle window in 04).
- **Edge fade interaction (compounding)**: `FadeOut` on `left` and `FadeIn` on
  `right` continue to evaluate independently from nominal `TrackStart` /
  `TrackEnd` inside an active transition `[C − D/2, C + D/2)`:
  - If `left` has `FadeOut > 0`, its opacity/audio fade reaches `0` at cut `C`
    and remains `0` across `[C, C + D/2)` while `left`'s tail handle advances
    (so the second half blends black/silence with `right`).
  - If `right` has `FadeIn > 0`, its opacity fades from `C` onward (`rel ≥ 0`)
    while its audio fade clamps to `0` prior to `C` (`rel < 0`).
  - Clear overlapping edge fades (`FadeOut`/`FadeIn = 0`) when a pure
    tail-to-head dissolve across the entire window is desired.

## Determinism

- `Blend(type, frameA, frameB, p)` is a pure function; the same code runs in
  export (07). Golden tests hash transition frames for a reference project every
  release (09).

## UI

- **Add**: double-click a cut (default crossfade, D/2), or drag the "T" chip from
  the toolbar onto a cut, or context menu → Transition ▸ type.
- **Adjust**: drag either bracket edge; snaps to frames; tooltip shows frames;
  limited by the handle rule (drag stops at the limit with an explanatory tooltip).
- **Change/remove**: select bracket → inspector dropdown / `Del`.
- **Visual**: amber bracket spanning the window over the cut; both clips' content
  dims slightly under the bracket to make the overlap obvious.

## Commands (undoable, 02)

| Command | Effect |
|---|---|
| `AddTransition` | validate handles → insert (reject with reason message) |
| `SetTransition` | type / duration (re-validated) |
| `RemoveTransition` | delete |

Deleting or splitting either neighbor removes dependent transitions (referential
integrity enforced by the command layer + property tests).
