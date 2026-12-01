# NinjaVideo — Measured Performance & Acceptance Results

Measurements recorded on the local Windows x64 development machine (`.NET 10.0.5`, `FFmpeg 9.1` static essentials, NVIDIA NVENC available).

## M0 — Skeleton & Foundation

| Criterion | Target | Measured | Notes |
|---|---|---|---|
| Cold start → editable empty timeline (`NinjaVideo.App.exe --smoke-startup`, Release) | < 1,500 ms | **1,280.9 ms** (range across runs: 1,101.5–1,377.0 ms) | Measured from `Program.Main` entry to `MainWindow.Opened` |
| Save/load roundtrip byte-stability | Byte-identical | **Pass** | Verified in `NinjaVideo.Core.Tests` |
| 500 random commands → 500 undos | Exact original document | **Pass** | Verified across 3 seeds (~55–92 ms/seed) |
| Kill -9 injected during save/autosave/journal | Valid reopen, ≤ 1 cmd loss | **Pass** | 12-iteration subprocess `Process.Kill` harness + undo/redo crash tests |

## M1 — Media In

### 4K Proxy Transcode Benchmark (10 s 4K30 H.264 source, 35.17 MB → 540p CFR MKV)

| Path | Command Profile | Wall Time | Output Size | Throughput |
|---|---|---|---|---|
| Hardware (`h264_nvenc`) | `-hwaccel auto` + `-c:v h264_nvenc -preset p2 -rc vbr -cq 23 -b:v 0` | **1,990.3 ms** | 2.81 MB | ~5.0× realtime |
| Software (`libx264`) | `-c:v libx264 -preset ultrafast -tune fastdecode -crf 23` | **1,600.8 ms** | 3.43 MB | ~6.2× realtime |

- **Observation**: On a 10 s 4K H.264 clip on this fast multi-core desktop CPU, one-shot NVENC/hwaccel initialization (~0.5–0.8 s) makes the short 10 s clip slightly slower on hardware (`0.8×` vs software), while still keeping CPU usage offloaded for the UI and producing smaller proxies (2.81 MB vs 3.43 MB). On longer clips or 4K HEVC/AV1 phone footage, `-hwaccel auto` + NVENC amortizes init overhead.
- **Software fallback verification**: `HardwareProxyFailure_FallsBackToSoftwareArgsWithinRetryBudget` confirms attempt-0 hardware failure retries automatically on attempt-1 with `libx264 -preset ultrafast -tune fastdecode`.

### Pipeline & Correctness Checks

- **Hostile corpus (`FfprobeTests.HostileCorpus_NeverCrashesOrHangs_QuarantinesAllInvalidFiles`)**: zero-byte, text-as-mp4, header-only MP4, and random-garbage MKV all quarantine cleanly with stderr summaries without entering `TimelineDocument` or crashing/hanging.
- **Two-phase proxy + derived caches (`ImportPipeline_GeneratesHeadProxyFullProxyAudioWaveThumbs_AndMapsThumbTimesAccurately`)**: 18 s 720p video with 440 Hz audio generates `proxy-head.mkv` (15 s), `proxy.mkv`, `audio.wav` (48 kHz stereo `pcm_s16le`, mmapped via `AudioWaveReader`), `wave.bin` (`NVWV` 8 kHz / 1000 buckets/s), and `thumbs/%06d.jpg` + `.complete` marker in ~2–3 s total.
- **UI responsiveness during import (criterion 10)**: all `ffprobe`, transcode, audio, waveform, and thumbnail jobs execute in background `JobFarm` subprocesses (`<= 2` transcodes, `<= 2` light jobs), leaving the UI dispatcher unblocked (manual interactive 55+ fps check pending human run).

## M2 — Playback Core

| Criterion / Check | Target | Measured | Notes |
|---|---|---|---|
| Cold start with deferred M2 engine init (`--smoke-startup`, Release) | < 1,500 ms | **1,435.1 ms** | Measured after final M2 deadlock/underrun fixes |
| `AudioMixer.Mix(..., MixMode.Realtime)` heap allocations | 0 B/block | **0 B** across 100 consecutive blocks | Verified by `AudioMixer_RealtimeMode_AllocatesZeroBytesPerBlock` |
| Forced Gen2/LOH GC storm during playback | 0 audio dropouts | **0 dropouts** (150 periods, 120 KB LOH + Gen2 compaction per period) | Verified by `GcStormTest_ForcedGen2AndLohAllocations_ProducesZeroAudioDropouts` |
| Standby-ring swap latency & monotonic indices | ≤ 100 ms, 0 dropouts | **≤ 100 ms**, 0 dropouts | Verified by `StandbyRingSwap_EditsBecomeAudibleWithin100ms_WithoutRewindingIndices` and `Underrun_FollowedBySnapshotEdit_SwapAppliesAndAudioResumesWithoutClockFreeze` |
| 60 Hz rapid-edit burst (5 s, 300 edits) | Reuse handshake holds, coalesced | **0 dropouts**, swaps coalesced | Verified by `RapidEditBurst_60HzSnapshotChangesFor5Seconds_HoldsReuseHandshakeAndCoalesces` |
| Head→full proxy handoff past 15 s | Seamless reopen, no EOF drop | **Pass** (reopens `proxy.mkv` at 16.5 s) | Verified by `ClipDecoder_HeadToFullProxyHandoff_ContinuesSeamlesslyPast15Seconds` |
| Headless playback soak (`NinjaVideo.SoakTests --soak-seconds=5`) | 0 audio drops, ≤ 5 video drops, \|drift\| ≤ 10 ms | **0 audio drops, 0 video drops, 0.00 ms drift, +3 KB MemDelta** | Null-device pure-C callback soak; 10-min/30-min real-device runs require interactive/audio-device environment |

## M3 — Editing

| Criterion / Check | Target | Measured | Notes |
|---|---|---|---|
| Cold start with full M3 UI (`--smoke-startup`, Release) | < 1,500 ms | **1,285.7 ms** | Deferred background `HardwareEncoderProbe` off cold startup (`WarmHardwareProbeInBackground` runs post-`Opened`) |
| 200-clip `TimelineControl` Skia render across zoom/pan/drag (`NinjaVideo.SoakTests --bench-m3`, 1400×260) | ≤ 8.0 ms (≥ 60 fps sustained) | **3.68 ms avg (~272.0 fps), max 10.23 ms** | Pooled geometries + LRU waveform/text/thumb caches; headless `RenderTargetBitmap` (interactive GUI run still manual) |
| Timeline thumbnail LRU bound (`TimelineMediaCache`) | Bounded (`DefaultMaxThumbnailEntries = 384`) | **Pass (`16/16` evicted & disposed)** | Verified in `--bench-m3` with deferred UI-thread bitmap disposal |
| 200-clip snap + live `PreviewInTransaction` move | < 5.0 ms/op | **Pass** | Verified by `TwoHundredClipTimeline_SnapAndLiveTransactionPreview_CompletesUnderBudget` |
| Transaction drag collapse & `ESC` cancel | 1 undo step; exact restore on cancel | **Pass** | Verified by `PreviewInTransaction_AvoidsCumulativeRippleDrift_CommitsAsSingleUndo_AndCancelsCleanly` |
| Live edit during playback adoption | ≤ 100 ms, 0 audio drops | **Pass (0 dropouts)** | Headless null-device check (`PlaybackController_LiveTransactionEdit_AdoptsNewSnapshotWithin100msWithoutDropouts`); real-device run pending human verification |
| Randomized M3 edit sequences + save/reload | Byte-identical roundtrip & invariants valid | **Pass (58/58 tests)** | Verified by `RandomM3Edits_SaveAndReload_PreservesExactDocumentAndInvariants` + 500-cmd × 3-seed property tests |

## M4 — Transitions

| Criterion / Check | Target | Measured | Notes |
|---|---|---|---|
| Cold start with M4 UI (`--smoke-startup`, Release) | < 1,500 ms | **1,240.8 ms** | Measured from `Program.Main` entry to `MainWindow.Opened` |
| 200-clip `TimelineControl` Skia render (`NinjaVideo.SoakTests --bench-m3`, 1400×260) | ≤ 8.0 ms (≥ 60 fps sustained) | **3.51 ms avg (~285.1 fps), max 10.63 ms** | Added transition bracket hit-testing/overlay + cached per-frame `_clipsById` dictionary (`CachedThumbnailCount=16/16`) |
| 540p `TransitionBlender.Blend` CPU SIMD cost (`CrossFade`, `DipToBlack`, `DipToWhite`, `WipeLeft`, `WipeRight`) | ≤ 1.0 ms/frame, deterministic | **Pass (≤ 1.0 ms/frame; 49 ms total test runtime)** | `System.Numerics.Vector<byte>`/`Vector<ushort>` vectorized blending verified in `TransitionBlender_AllFiveTypes_DeterministicAndUnderOneMillisecondAt540p` |
| Compositor edge continuity across `[C - D/2, C + D/2)` boundaries | Bit-identical to non-transition render outside window & at endpoints | **Pass** | Verified in `Compositor_TransitionEdgeContinuity_MatchesNoTransitionRenderAtBoundaries` (prevents `D/2` boundary jump) |
| Audio equal-power crossfade & `MuteSourceAudio` exclusion | Within ±0.5 dB at `p = 0.5`; muted source excluded | **Pass** | Verified in `TransitionAudioCrossfade_EqualPowerAtMidpointWithinHalfDb_AndMuteSourceAudioExcluded` using orthogonal 440 Hz sin/cos sources |
| Handle validation, actionable rejection & cascade cleanup | Actionable handle shortage message; invalid transitions pruned on clip changes | **Pass** | Verified in `TransitionHandles_MissingHandleRejection_ProducesActionableMessages_AndPreservesReferentialIntegrity` + infinite handles for image clips |
| Dual-partner prefetcher window across `[tw0 - 2s, tw1)` | Both `Left` and `Right` cached across cut with zero dropped frames | **Pass** | Verified in `PreviewFrameResolver_TransitionPrefetch_WarmsBothPartnersAcrossCut` |
| Automated solution test suites (Release) | 100% passing | **65/65 tests passed** (`Core.Tests` 34/34, `GoldenTests` 9/9, `Media.Tests` 15/15, `Audio.Tests` 7/7) | Headless/null-device CI verification; interactive UI gestures & real audio-device playback require manual verification |

## M5 — Export

| Criterion / Check | Target | Measured | Notes |
|---|---|---|---|
| Cold start with M5 Export UI (`--smoke-startup`, Release) | < 1,500 ms | **1,467.7 ms** | Export worker/queue stay lazy until user starts an export (`Program.Main --export-worker`) |
| 200-clip `TimelineControl` Skia render (`--bench-m3`, 1400×260) | ≤ 8.0 ms (≥ 60 fps sustained) | **3.44 ms avg (~291.0 fps), max 9.43 ms** (`frame=81`) | No regression (`CachedThumbnailCount=16/16`) |
| Determinism & `-movflags +faststart` (`Export_Determinism_IdenticalFrameHashesAcrossRuns_AndFaststartMoovBeforeMdat`) | Identical pre-encode frame SHA-256 hashes; `moov` before `mdat` | **Pass** | Two independent `Light 720p30` exports produced identical frame hashes and valid `faststart` MP4 atoms |
| Colorimetry (`BT.709`) & rotated portrait export (`ExportResolver_Bt709ColorFidelity_AndRotatedPortraitOrientation_MatchesProxy`) | No BT.601 color shift; display rotation matches CLI proxy | **Pass** | Verified vivid BT.709 RGB preservation and `90°`/`270°` corner parity vs baked CLI proxies |
| Crash isolation, fast cancel & refusal (`ExportQueueService_HostileOriginalCrashIsolation_FastCancel_AndDestinationRefusal`) | Hostile input fails worker only; cancel < 1.5s; disk/permission refused cleanly | **Pass** | Corrupt original leaves app intact and next valid export succeeds; process-tree kill leaves zero partial files |
| 10-min export pipe-deadlock soak (`--soak-export-10min`, `Light 720p30 (fast)`) | Complete 18,000-frame mux with live progress and no pipe hang | **49.23 s (365.6 fps, 290 progress events)** | Concurrent `stdout` (`-progress pipe:1`) & `stderr` async drains while writing BGRA stdin |
| 4K throughput gate (`--bench-export-4k`, 120 frames 4K30 + `CrossFade` transition) | ≥ 0.5× realtime gate check | **Hardware `h264_nvenc`: 5.68 s (21.14 fps, 0.70×)** · **Software `libx264 CRF 18`: 6.52 s (18.40 fps, 0.61×)** | Both exceed `0.5×`; **`filter_complex` fast lane deferred** — v1 keeps single deterministic CPU `Compositor` across all presets |
| Automated solution test suites (Release) | 100% passing | **69/69 tests passed** (`Core.Tests` 34/34, `GoldenTests` 13/13, `Media.Tests` 15/15, `Audio.Tests` 7/7) | VLC/QuickTime/browser manual playback & multi-machine cross-host hash comparison remain manual |

## Post-M5 — Editing & Export Enhancements

| Criterion / Check | Target | Measured | Notes |
|---|---|---|---|
| Copy / Paste / Duplicate (`Ctrl+C` / `Ctrl+V` / `Ctrl+D`) & `CloseGapCommand` | Atomic undo/redo; preserves transitions | **Pass** | Verified by `CloseGapCommand_And_GainAndEasing_PreserveTransitionsAndRoundtripOnUndo` (`NinjaVideo.Core.Tests`) |
| `WipeUp`, `WipeDown`, & `TransitionEasing.Smoothstep` | ≤ 1.0 ms/frame at 540p, deterministic | **Pass (46 ms suite run)** | Verified in `TransitionBlender_AllFiveTypes_DeterministicAndUnderOneMillisecondAt540p` (`NinjaVideo.GoldenTests`) |
| In/Out Range export, PNG frame snapshot & `AudioPeakNormalizer` (`4.0×` cap) | Sub-range A/V sync, valid PNG grab, `-1 dBFS` peak normalize | **Pass (1 s)** | Verified end-to-end in `Export_InOutRange_FrameSnapshotPng_AndAudioPeakNormalizer_WorkEndToEnd` (`NinjaVideo.GoldenTests`) |
| Automated solution test suites (Release) | 100% passing | **71/71 tests passed** (`Core.Tests` 35/35, `GoldenTests` 14/14, `Media.Tests` 15/15, `Audio.Tests` 7/7) | Full `NinjaVideo.sln` Release build succeeded with 0 warnings and 0 errors |
