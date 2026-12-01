# 10 — Post-M5 Enhancements (Since Commit `5b1098d`)

Summary of all changes implemented in the working tree on top of commit `5b1098d` (*Implement M5 isolated export worker, presets, UI, and verification*).

---

## Implemented Features

### 1. Copy / Paste / Duplicate Clips (`Ctrl+C` / `Ctrl+V` / `Ctrl+D`)
- Added clipboard template state (`CopiedClipTemplate`) and commands `CopySelectedClipCommand`, `PasteClipAtPlayheadCommand` (plus context-aware `PasteClipAt`), and `DuplicateSelectedClipCommand` (`DuplicateClipById`) in `src/NinjaVideo.App/ViewModels/MainWindowViewModel.cs`.
- Pastes/duplicates assign a fresh `Guid` and resolve track compatibility (`MediaKind.Video`, `MediaKind.Audio`, `MediaKind.Image`) onto unlocked tracks via `AddClipCommand` (which quantizes to the project frame grid and finds the next non-overlapping free slot via `CommandHelpers.FindNextFreeSlot`).
- Wired `Ctrl+C`, `Ctrl+V`, `Ctrl+D` keyboard shortcuts, timeline toolbar **Duplicate** button, and clip / empty-track context menu actions in `src/NinjaVideo.App/MainWindow.axaml` and `src/NinjaVideo.App/MainWindow.axaml.cs`.

### 2. Close Empty Gap
- Added `TimelineGapHelper.FindEmptyGapAt(doc, trackId, time)` in `src/NinjaVideo.Core/TimelineSnapping.cs` to detect `[GapStart, GapEnd)` intervals strictly preceding at least one downstream clip on the same track.
- Added `CloseGapCommand` (polymorphic JSON discriminator `"close_gap"`) in `src/NinjaVideo.Core/Commands.cs`, shifting downstream clips on `TrackId` left by `GapEnd - GapStart`, pruning any invalid transitions, validating timeline invariants, and preserving exact `PreviousClips` / `PreviousTransitions` for atomic Undo/Redo.
- Exposed `CanCloseGapAt` / `CloseGapAt` in `MainWindowViewModel` and wired **Close empty gap** into the empty-track right-click context menu in `MainWindow.axaml.cs`.

### 3. In / Out Range Export (`I` / `O` / `Alt+X`)
- Added `InPoint`, `OutPoint`, `SetInPointCommand`, `SetOutPointCommand`, `ClearInOutPointsCommand`, and range validation in `MainWindowViewModel`.
- Rendered In/Out boundary markers and outside-range dimmed overlays on the timeline track area and ruler in `src/NinjaVideo.App/Controls/TimelineControl.cs` (`InPointProperty`, `OutPointProperty`), plus toolbar **I** / **O** / **Clear I/O** buttons and context menu options in `MainWindow.axaml` / `MainWindow.axaml.cs`.
- Extended `ExportJobSpec` in `src/NinjaVideo.Compositing/Export/ExportModels.cs` with optional `RangeStart` and `RangeEnd`.
- Updated `ExportDialog.axaml` / `ExportDialog.axaml.cs` with the In–Out range export toggle and dynamic range duration + disk-space estimate via `ExportFfmpegBuilder.EstimateRequiredBytes(..., durationOverrideSeconds)`.
- Updated `ExportWorkerRunner.ExecuteAsync` (`[rangeStart, rangeEnd)` frame loop and `rangeStart.Seconds` offset), `OfflineAudioRenderer.RenderToWavAsync` (`rangeStartSeconds`), and `ExportQueueService` (`estTotalFrames`) so both offline audio and video render exact sub-ranges deterministically.

### 4. Export Current Frame (PNG Snapshot)
- Added `FrameSnapshotExporter.ExportFramePng` in `src/NinjaVideo.Compositing/Export/FrameSnapshotExporter.cs` using `GlobalFramePool` + `ExportResolver` + `Compositor` at full project resolution, encoded with `SKEncodedImageFormat.Png` and written atomically via temp file + `File.Move(..., overwrite: true)`.
- Added `SaveFrameSnapshotAsync` / `BuildDefaultSnapshotFileName` in `MainWindowViewModel` and wired the **Snap PNG** transport button in `MainWindow.axaml` / `MainWindow.axaml.cs`.

### 5. Smoothstep Easing & Vertical Wipes
- Extended `TransitionType` with `WipeUp` and `WipeDown`, added `TransitionEasing` (`Linear`, `Smoothstep`), and added `TransitionEasing Easing = TransitionEasing.Linear` to `Transition` in `src/NinjaVideo.Core/Model.cs`.
- Updated `SetTransitionCommand` (`Commands.cs`) to persist easing changes with full Undo/Redo support.
- Implemented `TransitionEase.Ease(double p, TransitionEasing easing)` (`Smoothstep`: $c^2(3 - 2c)$) and vertical wipes (`WipeUp`, `WipeDown`) in `src/NinjaVideo.Compositing/TransitionBlender.cs`, and forwarded `activeTr.Easing` from `src/NinjaVideo.Compositing/Compositor.cs`.
- Added `"WU"` / `"WD"` transition badges in `TimelineControl.cs` and Inspector **Easing curve** selection (`AvailableTransitionEasings`, `SelectedTransitionEasing`) in `MainWindowViewModel` / `MainWindow.axaml`.

### 6. Audio Peak Normalize (`-1.0 dBFS`, Clip Gain up to `4.0`)
- Raised clip gain clamping from `1.5` to `4.0` in `AddClipCommand` and `SetClipPropsCommand` (`src/NinjaVideo.Core/Commands.cs`), `MainWindowViewModel`, and `ClipGainSlider` (`MainWindow.axaml`).
- Added `AudioPeakNormalizer.ComputeNormalizedGain` in `src/NinjaVideo.Compositing/AudioPeakNormalizer.cs` to scan cached `wave.bin` peak buckets (`MediaCachePaths.GetWaveformPath` + `WaveformReader.QueryRange`) over `[clip.SourceIn, clip.SourceIn + clip.Length]` and target `DefaultTargetPeakLinear = 0.89125094` (`-1.0 dBFS`), clamped to `[0.1, 4.0]` while leaving near-silent clips unchanged.
- Wired `NormalizeSelectedClipAudioCommand` / `NormalizeClipAudio` to the Inspector **Normalize Audio (-1 dBFS)** button and clip right-click context menu.

---

## Modified & Added Files (`19 modified`, `2 added`)

| Layer | Files |
|---|---|
| `NinjaVideo.Core` | `Model.cs`, `TimelineSnapping.cs`, `Commands.cs` |
| `NinjaVideo.Compositing` | `TransitionBlender.cs`, `Compositor.cs`, `AudioPeakNormalizer.cs` *(new)*, `Export/ExportModels.cs`, `Export/ExportFfmpegBuilder.cs`, `Export/OfflineAudioRenderer.cs`, `Export/ExportWorkerRunner.cs`, `Export/ExportQueueService.cs`, `Export/FrameSnapshotExporter.cs` *(new)* |
| `NinjaVideo.App` | `Controls/TimelineControl.cs`, `ExportDialog.axaml`, `ExportDialog.axaml.cs`, `MainWindow.axaml`, `MainWindow.axaml.cs`, `ViewModels/MainWindowViewModel.cs` |
| `Tests` | `tests/NinjaVideo.Core.Tests/CommandPropertyTests.cs`, `tests/NinjaVideo.GoldenTests/CompositorContractTests.cs`, `tests/NinjaVideo.GoldenTests/ExportContractTests.cs` |

---

## Verification (Release)

- **Solution build**: `dotnet build NinjaVideo.sln -c Release --no-restore` succeeded with **0 Warning(s), 0 Error(s)**.
- **`NinjaVideo.Core.Tests`**: **35/35 passed** (includes `CloseGapCommand_And_GainAndEasing_PreserveTransitionsAndRoundtripOnUndo`).
- **`NinjaVideo.GoldenTests`**: **14/14 passed** (includes updated `TransitionBlender_AllFiveTypes_DeterministicAndUnderOneMillisecondAt540p` with `WipeUp`, `WipeDown`, `Smoothstep`, and `Export_InOutRange_FrameSnapshotPng_AndAudioPeakNormalizer_WorkEndToEnd`).
- **`NinjaVideo.Media.Tests`**: **15/15 passed** (`0 skipped`).
- **`NinjaVideo.Audio.Tests`**: **7/7 passed** (`0 skipped`).
