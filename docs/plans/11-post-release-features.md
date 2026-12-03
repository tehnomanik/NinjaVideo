# 11 — Post-v0.1.0 Enhancements (Since Commit `16652b0`)

Summary of all changes implemented in the working tree on top of commit `16652b0` (*Release v0.1.0: post-M5 editing/export features and versioning* / [`10-post-m5-features.md`](file:///e:/dev2/NinjaVideo/docs/plans/10-post-m5-features.md)).

---

## Implemented Features

### 1. Auto-Handle Transitions
- Extended `TransitionHandles` in `src/NinjaVideo.Core/TimelineSnapping.cs` with `ComputeMaxAutoHandleFrames`, `BuildAddTransitionWithAutoHandles`, `BuildSetTransitionWithAutoHandles`, and `BuildTransitionWithAutoHandlesCore`.
- When adjacent clips lack head/tail handles for a requested transition duration, `BuildTransitionWithAutoHandlesCore` wraps minimal ripple trims + `AddTransitionCommand` / `SetTransitionCommand` into an atomic `CompositeCommand`.
- Wired into `MainWindowViewModel` transition insertion and resize flows alongside `SelectedTransitionMaxFramesText`.

### 2. Timeline Toolbar Reorganization
- Reorganized the timeline toolbar in `src/NinjaVideo.App/MainWindow.axaml` into grouped icon buttons with increased icon button height and descriptive tooltips (action name, behavior, and keyboard shortcut):
  - **Left**: Ripple, Snap
  - **Separator**, then **In / Out**: In Point (`I`), Out Point (`O`), Clear I/O (`Alt+X`)
  - **Separator**, then **Clip actions**: Split, Detach Audio, Mute, Duplicate, Delete, Ripple Delete
  - **Separator**, then **Fade In / Fade Out** toggles + draggable **Transition** chip
  - **Far right**: Zoom Out / Fit / Zoom In

### 3. Video & Image Clip Fade In / Fade Out
- Added `ComputeClipVideoAlpha` in `src/NinjaVideo.Compositing/Compositor.cs` to modulate opacity linearly over `clip.FadeIn` and `clip.FadeOut` for both video clips and image overlays across tracks, combining with `clip.Opacity`.
- Added shaded fade wedges, fade curve lines, and draggable clip-header corner fade handles in `src/NinjaVideo.App/Controls/TimelineControl.cs`.
- Added Inspector **FADE IN / FADE OUT** controls (`NumericUpDown` in frames + seconds readout + `Off`, `0.5s`, `1.0s`, `2.0s` presets) in `src/NinjaVideo.App/MainWindow.axaml`, plus toolbar buttons (`ToggleSelectedClipFadeInCommand`, `ToggleSelectedClipFadeOutCommand`) and clip context menu **Fade in ▸** / **Fade out ▸** presets in `MainWindow.axaml.cs`.

### 4. Clip Transform, Fit / Fill-Crop & Interactive Preview Transform Overlay
- Extended `Clip` in `src/NinjaVideo.Core/Model.cs` with `Scale`, `OffsetX`, `OffsetY`, `RotationDegrees`, `Opacity`, and `FillFrame`, and added `SetClipTransformCommand` (`"set_clip_transform"`) in `src/NinjaVideo.Core/Commands.cs` with full Undo/Redo and JSON serialization.
- Added `TransactionBaseDocument` to `CommandStack` (`src/NinjaVideo.Core/CommandStack.cs`) and `ProjectSession` (`src/NinjaVideo.Core/ProjectSession.cs`) to support smooth live drag previews.
- Updated `Compositor.ComputeMediaRect` and `DrawResolvedToCanvas` (`src/NinjaVideo.Compositing/Compositor.cs`) so **Fit** (letterbox), **Fill / Crop** (`FillFrame`), aspect-preserving `Scale`, project-coordinate `OffsetX`/`OffsetY`, `RotationDegrees`, and `Opacity` render identically across preview and export resolutions.
- Added Inspector **TRANSFORM** card (`Fit` / `Fill / Crop` toggles, Scale `10%–400%`, Position X/Y, Rotation slider + `-90°` / `0°` / `+90°` presets, Opacity `0%–100%`, and Reset).
- Added interactive preview control `src/NinjaVideo.App/Controls/PreviewTransformOverlay.cs`:
  - Renders wireframe box, 8 corner/edge scale handles, and rotation handle over the selected video-track clip.
  - Supports clicking and dragging anywhere inside the clip preview area to move, dragging handles to scale/rotate with live HUD readouts, Undo transaction coalescing, and an independent **Snap** toggle (`IsPreviewSnapEnabled`) for alignment guides against frame edges and centerlines.

### 5. Direct (No-Transcode) Media Mode, Audio Extract Control, Disk Cache Tab & Range Audio Export
- Added global **Direct** mode (`DirectMode`) and **Extract Audio** (`AutoExtractAudio`) toggles in `src/NinjaVideo.Media/MediaImportService.cs` and the Media Bin header (`src/NinjaVideo.App/MainWindow.axaml`). In Direct mode, imports skip proxy transcoding and generate only a fast bin poster thumbnail via `MediaJobs.RunQuickBinPosterAsync` (`src/NinjaVideo.Media/MediaJobs.cs`).
- Added per-asset Media Bin context menu actions (**Transcode video proxy**, **Extract audio & waveform**) in `MainWindow.axaml.cs` / `MainWindowViewModel.cs`, plus live decoder/audio cache invalidation (`DecoderGenerationBumped` + `_frameResolver?.ReleaseAsset` / `_audioReaders?.InvalidateAsset` wired in `src/NinjaVideo.App/App.axaml.cs`) so completed proxy/audio jobs switch into preview seamlessly.
- Added `CacheManager.EnumerateCachedAssets` and `DeleteAssetCache` (`src/NinjaVideo.Media/CacheManager.cs`) along with the Media Bin **Cache** tab (`MediaBinCacheList`), **Cached** filter toggle, disk-usage readouts, unused cache cleanup, and drag-to-timeline from cached items.
- Updated `ClipDecoder` (`src/NinjaVideo.Media/ClipDecoder.cs`) and added `VideoFrameRotation` (`src/NinjaVideo.Media/VideoFrameRotation.cs`) to resolve either cached proxies or direct source files, downscale high-res direct sources cleanly to preview bounds (default max `960×540` via `ComputePreviewScaleSize`), and share BGRA orientation rotation (`RotateBgraBuffer`) and full-range color detection with `ExportResolver` (`src/NinjaVideo.Compositing/Export/ExportResolver.cs`).
- Updated `OfflineAudioRenderer.RenderToWavAsync` (`src/NinjaVideo.Compositing/Export/OfflineAudioRenderer.cs`) and `AudioReaderCache` (`src/NinjaVideo.Audio/AudioMixer.cs`, `RegisterOverride` / `GetOrOpenWithOffset`) so In–Out exports from direct/uncached sources extract only the overlapping trimmed audio slice (`MediaJobs.RunRangeAudioExtractAsync`) into a temporary WAV without writing a full cache WAV.
- Updated `PlaybackController` (`src/NinjaVideo.Compositing/PlaybackController.cs`) loop timing and moved `UpdateWindowAndPrefetch` after `Render` to prioritize current-frame misses.

### 6. Clip Speed / Retime (`0.02×` – `100×`)
- Extended `Clip` in `src/NinjaVideo.Core/Model.cs` with `Speed` (`MinSpeed = 0.02`, `MaxSpeed = 100.0`), `EffectiveSpeed`, `SourceSpan`, `GetTailTimelineHandle`, and `GetHeadTimelineHandle`.
- Updated `TimelineInvariants` (`src/NinjaVideo.Core/TimelineInvariants.cs`), `TransitionHandles` (`src/NinjaVideo.Core/TimelineSnapping.cs`), and `Commands` (`AddClipCommand`, `TrimClipCommand`, `SplitClipCommand`, `DetachAudioCommand`, `ValidateTransitionHandles`) for speed-scaled source spans and handles, and added `SetClipSpeedCommand` (`"set_clip_speed"`) with atomic Undo/Redo and optional ripple shift.
- Scaled source frame time lookup `(timelineTime - clip.TrackStart) * clip.EffectiveSpeed` in `Compositor.ResolveClipFrame`, widened forward prefetch lookahead in `PreviewFrameResolver`, and skipped unneeded BGRA conversions for discarded frames in `ExportResolver.ExportStreamDecoder` during fast timelapse exports.
- Added real-time linear resampling in `AudioMixer` (`src/NinjaVideo.Audio/AudioMixer.cs`) for preview playback in `0.25×–4.0×` (muting outside that band), clip-keyed `RegisterClipOverride` / `GetOrOpenForClip` on `AudioReaderCache`, and FFmpeg `atempo` filter-chain generation (`MediaJobs.BuildAtempoFilter`) wired into `OfflineAudioRenderer` for full `0.02×–100×` pitch-preserved audio export.
- Added Inspector **SPEED / RETIME** card (editable `NumericUpDown` from `0.02` to `100`, Reset button, and `0.05×` / `0.1×` / `0.25×` / `0.5×` / `1×` / `2×` / `8×` / `32×` presets) in `MainWindow.axaml` / `MainWindowViewModel.cs` and speed multiplier header badges on retimed clips in `TimelineControl.cs`.

---

## Modified & Added Files (`25 modified`, `3 new` since `16652b0`)

| Layer | Files |
|---|---|
| `Build / Docs` | `Directory.Build.props` (`VersionPrefix` `0.1.0` -> `0.2.0`), `docs/plans/11-post-release-features.md` *(new changelog)* |
| `NinjaVideo.Core` | `Model.cs`, `CommandStack.cs`, `ProjectSession.cs`, `TimelineInvariants.cs`, `TimelineSnapping.cs`, `Commands.cs` |
| `NinjaVideo.Media` | `CacheManager.cs`, `ClipDecoder.cs`, `MediaImportService.cs`, `MediaJobs.cs`, `VideoFrameRotation.cs` *(new)* |
| `NinjaVideo.Audio` | `AudioMixer.cs` |
| `NinjaVideo.Compositing` | `Compositor.cs`, `PlaybackController.cs`, `PreviewFrameResolver.cs`, `Export/ExportResolver.cs`, `Export/OfflineAudioRenderer.cs` |
| `NinjaVideo.App` | `App.axaml.cs`, `Controls/PreviewTransformOverlay.cs` *(new)*, `Controls/TimelineControl.cs`, `MainWindow.axaml`, `MainWindow.axaml.cs`, `ViewModels/MainWindowViewModel.cs` |
| `Tests` | `tests/NinjaVideo.Core.Tests/CommandPropertyTests.cs`, `tests/NinjaVideo.GoldenTests/CompositorContractTests.cs`, `tests/NinjaVideo.Media.Tests/MediaPipelineTests.cs` |

---

## Verification (Release)

- **`NinjaVideo.App` Release build & smoke check**: Isolated build (`dotnet build src\NinjaVideo.App\NinjaVideo.App.csproj -c Release --no-restore -o "$env:TEMP\nv-verify-app"`) succeeded with **0 Warning(s), 0 Error(s)**, and `--smoke-startup` exited with code `0`. *(An in-place `NinjaVideo.sln` build reported `MSB3021` file-lock copy errors on `src\NinjaVideo.App\bin\Release\net10.0\` because `NinjaVideo.App.exe` was running.)*
- **`NinjaVideo.Core.Tests`**: **37/37 passed** (`0 failed`, `0 skipped`; includes `AutoHandleTransition_ImageThenUntrimmedVideo_AndTwoUntrimmedVideos_SucceedAndUndoCleanly` and `SetClipSpeedCommand_ExtremeSlowMoAndTimelapse_SplitDetachUndoAndSerialize`).
- **`NinjaVideo.GoldenTests`**: **21/21 passed** (`0 failed`, `0 skipped`; includes fade modulation, transform/Fit-Fill parity, zero-cache range export, compositor speed mapping, and `OfflineAudioRenderer` `atempo` verification).
- **`NinjaVideo.Media.Tests`**: **17/17 passed** (`0 failed`, `0 skipped`; includes `CacheManager_EnumerateAndDeleteAssetCache_TracksProjectAndUnusedEntries` and `DirectMode_SkipsProxyAndAudioOnImport_AndExplicitTranscodeSwitchesToProxy`).
- **`NinjaVideo.Audio.Tests`**: **7/7 passed** (`0 failed`, `0 skipped`).
