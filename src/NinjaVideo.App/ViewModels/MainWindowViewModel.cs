using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NinjaVideo.Audio;
using NinjaVideo.Compositing;
using NinjaVideo.Core;
using NinjaVideo.Media;
using SkiaSharp;

namespace NinjaVideo.App.ViewModels;

public enum BinSortField
{
    Name,
    Duration,
    Kind
}

public sealed partial class TrackHeaderViewModel : ObservableObject
{
    public TrackHeaderViewModel(Track track, Action<Track> onMuteToggle, Action<Track> onLockToggle)
    {
        Track = track;
        _onMuteToggle = onMuteToggle;
        _onLockToggle = onLockToggle;
    }

    private readonly Action<Track> _onMuteToggle;
    private readonly Action<Track> _onLockToggle;

    public Track Track { get; }
    public string Name => Track.Name;
    public int HeightPx => Track.HeightPx;
    public bool IsMuted => Track.Muted;
    public bool IsLocked => Track.Locked;
    public string KindBadge => Track.Kind == TrackKind.Video ? "V" : "A";

    [RelayCommand]
    private void ToggleMute() => _onMuteToggle(Track);

    [RelayCommand]
    private void ToggleLock() => _onLockToggle(Track);
}

public sealed partial class MediaBinItemViewModel : ObservableObject
{
    public MediaBinItemViewModel(PendingImportItem pending)
    {
        Asset = new MediaAsset(
            pending.Id, pending.Kind, pending.OriginalPath, string.Empty,
            TimeCode.Zero, Rational.Fps30, 0, 0, 0, "bt709",
            pending.State, 0, pending.ErrorSummary, false);
        Thumbnail = null;
        FileName = Path.GetFileName(pending.OriginalPath);
        DurationText = pending.State == AssetState.Quarantined ? "Error" : "--:--:--:--";
        DetailsText = pending.Kind.ToString();
        StatusText = pending.State == AssetState.Quarantined ? "Quarantined" : "Probing...";
        StatusColorHex = pending.State == AssetState.Quarantined ? "#8C2D2D" : "#6E5A28";
        ErrorTooltip = pending.ErrorSummary;
        IsReadyToInsert = false;
    }

    public MediaBinItemViewModel(MediaAsset asset, Rational projectFps, Bitmap? thumbnail)
    {
        Asset = asset;
        Thumbnail = thumbnail;
        FileName = Path.GetFileName(asset.OriginalPath);
        DurationText = asset.Kind == MediaKind.Image
            ? "Image"
            : asset.Duration.ToTimecodeString(projectFps);

        DetailsText = asset.Kind switch
        {
            MediaKind.Audio => "Audio",
            MediaKind.Image => $"{asset.Width}×{asset.Height} • Still",
            _ => asset.Width > 0 ? $"{asset.Width}×{asset.Height}" : "Video"
        };

        StatusText = asset.State switch
        {
            AssetState.Probing => "Probing...",
            AssetState.Ready => asset.Kind == MediaKind.Video ? "Proxy queued" : "Ready",
            AssetState.Transcoding => $"Transcoding {asset.ProxyProgressPercent}%",
            AssetState.ReadyWithProxy => "Ready",
            AssetState.Failed => "Missing",
            AssetState.Quarantined => "Quarantined",
            _ => asset.State.ToString()
        };

        StatusColorHex = asset.State switch
        {
            AssetState.ReadyWithProxy => "#2E6F4E",
            AssetState.Ready => asset.Kind == MediaKind.Video ? "#3C5778" : "#2E6F4E",
            AssetState.Transcoding or AssetState.Probing => "#6E5A28",
            AssetState.Quarantined or AssetState.Failed => "#8C2D2D",
            _ => "#3A404D"
        };

        ErrorTooltip = asset.ErrorSummary;
        IsReadyToInsert = asset.State is AssetState.Ready or AssetState.ReadyWithProxy or AssetState.Transcoding;
    }

    public MediaAsset Asset { get; }
    public Guid AssetId => Asset.Id;
    public string FileName { get; }
    public string DurationText { get; }
    public string DetailsText { get; }
    public string StatusText { get; }
    public string StatusColorHex { get; }
    public string? ErrorTooltip { get; }
    public bool IsReadyToInsert { get; }

    [ObservableProperty]
    private Bitmap? _thumbnail;
}

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly ProjectSession _session;
    private readonly CrashRecoveryService _crashRecovery;
    private readonly MediaImportService _mediaService;
    private PlaybackController? _playback;
    private readonly ConcurrentDictionary<string, Bitmap?> _thumbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _thumbLoading = new(StringComparer.OrdinalIgnoreCase);

    private CrashRecoveryInfo? _pendingRecovery;
    private IReadOnlyList<MissingOrChangedAsset> _missingAssets = Array.Empty<MissingOrChangedAsset>();
    private bool _updatingPlayheadFromEngine;
    private int _uiBlitPending;
    private int _telemetryDispatchPending;
    private PlaybackTelemetry? _pendingTelemetry;

    [ObservableProperty]
    private TimelineDocument _document;

    [ObservableProperty]
    private TimeCode _playhead = TimeCode.Zero;

    [ObservableProperty]
    private double _pixelsPerFrame = 2.0;

    [ObservableProperty]
    private double _scrollOffsetSeconds;

    [ObservableProperty]
    private bool _isRippleMode;

    [ObservableProperty]
    private bool _isSnapEnabled = true;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private double _masterVolume = 1.0;

    [ObservableProperty]
    private bool _isInspectorVisible = true;

    [ObservableProperty]
    private string _binSearchText = string.Empty;

    [ObservableProperty]
    private BinSortField _selectedSortField = BinSortField.Name;

    [ObservableProperty]
    private string _statusMessage = "Ready";

    [ObservableProperty]
    private string? _toastMessage;

    [ObservableProperty]
    private double _coldStartMs;

    [ObservableProperty]
    private bool _hasPendingRecovery;

    [ObservableProperty]
    private string _recoverySummary = string.Empty;

    [ObservableProperty]
    private bool _hasMissingAssets;

    [ObservableProperty]
    private string _relinkBannerText = string.Empty;

    [ObservableProperty]
    private string _cacheUsageText = "0 B";

    [ObservableProperty]
    private WriteableBitmap? _previewBitmap;

    [ObservableProperty]
    private string _qualityChipText = "540p • 0 drops";

    [ObservableProperty]
    private string _qualityTooltip = "Full 540p • 0 audio drops • 0.0 ms drift";

    [ObservableProperty]
    private double _peakLeftHeight = 2.0;

    [ObservableProperty]
    private double _peakRightHeight = 2.0;

    private CancellationTokenSource? _toastCts;

    public ObservableCollection<TrackHeaderViewModel> TrackHeaders { get; } = new();
    public ObservableCollection<MediaBinItemViewModel> MediaBinItems { get; } = new();

    public IReadOnlyList<BinSortField> SortFields { get; } = [BinSortField.Name, BinSortField.Duration, BinSortField.Kind];

    public MainWindowViewModel(
        ProjectSession session,
        CrashRecoveryService crashRecovery,
        MediaImportService mediaService,
        PlaybackController? playback = null,
        CrashRecoveryInfo? pendingRecovery = null)
    {
        _session = session;
        _crashRecovery = crashRecovery;
        _mediaService = mediaService;
        _pendingRecovery = pendingRecovery;
        _document = session.Document;

        if (pendingRecovery is not null)
        {
            HasPendingRecovery = true;
            RecoverySummary = $"Recovered unsaved state from {pendingRecovery.TimestampUtc.ToLocalTime():HH:mm:ss} ({pendingRecovery.ExceptionSummary})";
        }

        _mediaService.SetTimelineRelevanceSelector(ComputeTimelineRelevanceOrder);
        _mediaService.Notification += msg => Dispatcher.UIThread.Post(() => ShowToast(msg));
        _mediaService.PendingImportsChanged += () => Dispatcher.UIThread.Post(RefreshMediaBin);
        _mediaService.DecoderGenerationBumped += (_, _) => _playback?.NotifySnapshotChanged();
        _mediaService.JobFarm.JobCompleted += _ => Dispatcher.UIThread.Post(() =>
        {
            RefreshMediaBin();
            RefreshCacheUsageAsync();
        });

        if (playback is not null)
            AttachPlayback(playback);

        _session.StateChanged += OnSessionStateChanged;
        _session.Autosave.Autosaved += _ =>
            Dispatcher.UIThread.Post(() => StatusMessage = $"Autosaved ({DateTime.Now:HH:mm:ss})");

        RebuildTrackHeaders();
        RefreshMediaBin();
        RefreshCacheUsageAsync();
    }

    public void AttachPlayback(PlaybackController playback)
    {
        _playback = playback;
        _playback.SetMasterVolume((float)MasterVolume);
        _playback.Seek(Playhead);
        _playback.FrameReady += _ =>
        {
            if (Interlocked.Exchange(ref _uiBlitPending, 1) == 0)
            {
                Dispatcher.UIThread.Post(BlitLatestPreviewFrame, DispatcherPriority.Render);
            }
        };
        _playback.TelemetryUpdated += t =>
        {
            Volatile.Write(ref _pendingTelemetry, t);
            if (Interlocked.Exchange(ref _telemetryDispatchPending, 1) == 0)
            {
                Dispatcher.UIThread.Post(FlushTelemetry, DispatcherPriority.Background);
            }
        };
        _playback.NotifySnapshotChanged();
    }

    public string WindowTitle
    {
        get
        {
            string name = _session.ProjectPath is not null
                ? Path.GetFileName(_session.ProjectPath)
                : "Untitled Project";
            string dirty = _session.IsDirty ? "*" : string.Empty;
            return $"{name}{dirty} — NinjaVideo";
        }
    }

    public bool HasBinItems => MediaBinItems.Count > 0;
    public bool IsBinEmpty => MediaBinItems.Count == 0 && string.IsNullOrWhiteSpace(BinSearchText);
    public bool HasTimelineClips => Document.Clips.Length > 0;
    public string PlayheadTimecode => Playhead.ToTimecodeString(Document.Settings.Fps);
    public string PlayheadFramesText => $"Frame {Playhead.TotalFrames(Document.Settings.Fps)}";
    public string ProjectFpsText => $"{Document.Settings.Fps.ToDouble():0.##} fps";
    public string ProjectResolutionText => $"{Document.Settings.Width} × {Document.Settings.Height}";
    public string ProjectAudioText => $"{Document.Settings.SampleRate:N0} Hz stereo";
    public string ProjectDurationText => Document.TotalDuration.ToTimecodeString(Document.Settings.Fps);
    public string UndoLabel => _session.Commands.CanUndo ? $"Undo ({_session.Commands.UndoTitle})" : "Undo";
    public string RedoLabel => _session.Commands.CanRedo ? $"Redo ({_session.Commands.RedoTitle})" : "Redo";
    public bool CanUndo => _session.Commands.CanUndo;
    public bool CanRedo => _session.Commands.CanRedo;
    public string ColdStartText => ColdStartMs > 0 ? $"Start: {ColdStartMs:0} ms" : string.Empty;
    public MissingOrChangedAsset? FirstMissingAsset => _missingAssets.FirstOrDefault();

    partial void OnPlayheadChanged(TimeCode value)
    {
        OnPropertyChanged(nameof(PlayheadTimecode));
        OnPropertyChanged(nameof(PlayheadFramesText));
        if (!_updatingPlayheadFromEngine && _playback?.State == PlaybackState.Paused)
        {
            _playback.Seek(value);
        }
    }

    partial void OnMasterVolumeChanged(double value)
    {
        _playback?.SetMasterVolume((float)value);
    }

    partial void OnColdStartMsChanged(double value) => OnPropertyChanged(nameof(ColdStartText));
    partial void OnBinSearchTextChanged(string value) => RefreshMediaBin();
    partial void OnSelectedSortFieldChanged(BinSortField value) => RefreshMediaBin();

    private void OnSessionStateChanged()
    {
        Document = _session.Document;
        _playback?.NotifySnapshotChanged();
        RebuildTrackHeaders();
        RefreshMediaBin();
        NotifyCalculatedProperties();
        OnPropertyChanged(nameof(HasTimelineClips));
    }

    private void NotifyCalculatedProperties()
    {
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(PlayheadTimecode));
        OnPropertyChanged(nameof(PlayheadFramesText));
        OnPropertyChanged(nameof(ProjectFpsText));
        OnPropertyChanged(nameof(ProjectResolutionText));
        OnPropertyChanged(nameof(ProjectAudioText));
        OnPropertyChanged(nameof(ProjectDurationText));
        OnPropertyChanged(nameof(UndoLabel));
        OnPropertyChanged(nameof(RedoLabel));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(HasBinItems));
        OnPropertyChanged(nameof(IsBinEmpty));
    }

    private void RebuildTrackHeaders()
    {
        TrackHeaders.Clear();
        foreach (var track in Document.Tracks)
        {
            TrackHeaders.Add(new TrackHeaderViewModel(
                track,
                t => _session.Commands.Execute(new SetTrackPropsCommand(t.Id, t.Gain, !t.Muted, t.Locked, t.HeightPx)),
                t => _session.Commands.Execute(new SetTrackPropsCommand(t.Id, t.Gain, t.Muted, !t.Locked, t.HeightPx))));
        }
    }

    private void RefreshMediaBin()
    {
        var fps = Document.Settings.Fps;
        IEnumerable<MediaAsset> query = Document.Assets;

        if (!string.IsNullOrWhiteSpace(BinSearchText))
        {
            string term = BinSearchText.Trim();
            query = query.Where(a => Path.GetFileName(a.OriginalPath)
                .Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        query = SelectedSortField switch
        {
            BinSortField.Duration => query.OrderByDescending(a => a.Duration).ThenBy(a => Path.GetFileName(a.OriginalPath), StringComparer.OrdinalIgnoreCase),
            BinSortField.Kind => query.OrderBy(a => a.Kind).ThenBy(a => Path.GetFileName(a.OriginalPath), StringComparer.OrdinalIgnoreCase),
            _ => query.OrderBy(a => Path.GetFileName(a.OriginalPath), StringComparer.OrdinalIgnoreCase)
        };

        MediaBinItems.Clear();
        foreach (var asset in query)
        {
            string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
            _thumbCache.TryGetValue(cacheId, out var bmp);
            if (bmp is null && asset.Kind != MediaKind.Audio)
            {
                TryQueueThumbBitmapLoad(cacheId);
            }
            MediaBinItems.Add(new MediaBinItemViewModel(asset, fps, bmp));
        }

        // Also surface probing/quarantined items without polluting TimelineDocument
        foreach (var pending in _mediaService.PendingImports)
        {
            if (!string.IsNullOrWhiteSpace(BinSearchText) &&
                !Path.GetFileName(pending.OriginalPath).Contains(BinSearchText.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            MediaBinItems.Add(new MediaBinItemViewModel(pending));
        }

        OnPropertyChanged(nameof(HasBinItems));
        OnPropertyChanged(nameof(IsBinEmpty));
    }

    private void TryQueueThumbBitmapLoad(string cacheId)
    {
        string thumbPath = _mediaService.CachePaths.GetThumbPath(cacheId, 1);
        if (!File.Exists(thumbPath)) return;
        if (!_thumbLoading.TryAdd(cacheId, 1)) return;

        _ = Task.Run(() =>
        {
            try
            {
                using var fs = File.OpenRead(thumbPath);
                var bmp = Bitmap.DecodeToWidth(fs, 192);
                _thumbCache[cacheId] = bmp;
                Dispatcher.UIThread.Post(RefreshMediaBin);
            }
            catch
            {
            }
            finally
            {
                _thumbLoading.TryRemove(cacheId, out _);
            }
        });
    }

    private int ComputeTimelineRelevanceOrder(Guid assetId)
    {
        var clips = Document.Clips;
        int minOrder = 3000;
        for (int i = 0; i < clips.Length; i++)
        {
            if (clips[i].AssetId != assetId) continue;
            if (Playhead >= clips[i].TrackStart && Playhead <= clips[i].TrackEnd)
                return 0;
            minOrder = Math.Min(minOrder, 100 + i);
        }
        return minOrder;
    }

    private void RefreshRelinkBanner()
    {
        _missingAssets = CacheManager.VerifyProjectAssets(Document);
        HasMissingAssets = _missingAssets.Count > 0;
        RelinkBannerText = _missingAssets.Count == 1
            ? $"1 media file needs relinking ({Path.GetFileName(_missingAssets[0].Asset.OriginalPath)}: {_missingAssets[0].Reason})"
            : $"{_missingAssets.Count} media files need relinking";
        OnPropertyChanged(nameof(FirstMissingAsset));
    }

    private void RefreshCacheUsageAsync()
    {
        _ = Task.Run(() =>
        {
            long bytes = _mediaService.CacheManager.ComputeTotalCacheBytes();
            string text = FormatBytes(bytes);
            Dispatcher.UIThread.Post(() => CacheUsageText = text);
        });
    }

    public void ImportFiles(IEnumerable<string> paths)
    {
        var list = paths.Where(File.Exists).ToList();
        if (list.Count == 0) return;

        _mediaService.ImportFiles(list, _session);
        StatusMessage = $"Importing {list.Count} file(s)...";
        ShowToast($"Queued {list.Count} media file(s)");
    }

    public void InsertAssetAtPlayhead(Guid assetId)
    {
        var asset = Document.Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is null) return;
        if (asset.State is AssetState.Probing or AssetState.Quarantined)
        {
            ShowToast(asset.State == AssetState.Probing ? "Still probing media..." : "Cannot insert quarantined asset");
            return;
        }

        var preferredTrack = asset.Kind == MediaKind.Audio
            ? Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Audio)
            : Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Video);
        if (preferredTrack is null) return;

        InsertAssetAt(assetId, preferredTrack.Id, Playhead);
    }

    public void InsertAssetAt(Guid assetId, Guid targetTrackId, TimeCode timelineTime)
    {
        var asset = Document.Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is null) return;
        if (asset.State is AssetState.Probing or AssetState.Quarantined)
        {
            ShowToast(asset.State == AssetState.Probing ? "Still probing media..." : "Cannot insert quarantined asset");
            return;
        }

        var track = Document.Tracks.FirstOrDefault(t => t.Id == targetTrackId);
        if (asset.Kind == MediaKind.Audio && (track is null || track.Kind != TrackKind.Audio))
        {
            // Audio dropped on a video track auto-routes to an audio track (per 05-timeline-ui)
            track = Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Audio);
        }
        else if (asset.Kind is MediaKind.Video or MediaKind.Image && (track is null || track.Kind != TrackKind.Video))
        {
            track = Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Video);
        }

        if (track is null) return;

        var fps = Document.Settings.Fps;
        var length = asset.Kind == MediaKind.Image
            ? TimeCode.FromSeconds(4.0).QuantizeToFrameGrid(fps)
            : asset.Duration.QuantizeFloor(fps);

        if (length <= TimeCode.Zero)
            length = TimeCode.FromFrames(1, fps);

        var clip = new Clip(
            Id: Guid.NewGuid(),
            AssetId: asset.Id,
            TrackId: track.Id,
            SourceIn: TimeCode.Zero,
            Length: length,
            TrackStart: timelineTime.QuantizeToFrameGrid(fps),
            Gain: 1.0,
            FadeIn: TimeCode.Zero,
            FadeOut: TimeCode.Zero,
            MuteSourceAudio: false);

        _session.Commands.Execute(new AddClipCommand(clip));
        StatusMessage = $"Added {Path.GetFileName(asset.OriginalPath)} to {track.Name}";
    }

    public async Task<bool> RelinkAssetAsync(Guid assetId, string candidatePath)
    {
        var asset = Document.Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is null) return false;

        var validation = await CacheManager.ValidateRelinkTargetAsync(asset, candidatePath, _mediaService.Ffprobe);
        if (!validation.IsValid)
        {
            ShowToast($"Relink failed: {validation.ErrorReason}");
            return false;
        }

        _session.Commands.Execute(new RelinkAssetCommand(asset.Id, Path.GetFullPath(candidatePath), validation.Fingerprint));
        _mediaService.RefreshAndQueueMissingCaches(_session);
        RefreshRelinkBanner();
        RefreshCacheUsageAsync();
        ShowToast(validation.ExactFingerprintMatch
            ? "Relinked (reusing existing cache)"
            : "Relinked (rebuilding cache in background)");
        return true;
    }

    public void SaveCurrent()
    {
        _session.SaveProject();
        string name = Path.GetFileName(_session.ProjectPath ?? "project.nvp");
        StatusMessage = $"Saved {name}";
        ShowToast($"Saved {name}");
    }

    public void SaveToPath(string path)
    {
        _session.SaveProject(path);
        StatusMessage = $"Saved {Path.GetFileName(path)}";
        ShowToast($"Saved {Path.GetFileName(path)}");
    }

    public bool HasSavedPath => !string.IsNullOrWhiteSpace(_session.ProjectPath);

    public void OpenFromPath(string path)
    {
        var result = _session.OpenProject(path);
        Playhead = TimeCode.Zero;

        _mediaService.RefreshAndQueueMissingCaches(_session);
        RefreshRelinkBanner();
        _ = Task.Run(() =>
        {
            var openFps = Document.Assets.Select(a => a.Fingerprint).ToList();
            _mediaService.CacheManager.CollectGarbage(openFps);
            RefreshCacheUsageAsync();
        });

        if (!string.IsNullOrWhiteSpace(result.Warning))
        {
            StatusMessage = $"Opened {Path.GetFileName(result.LoadedFrom)} (journal reset)";
            ShowToast(result.Warning);
        }
        else if (result.ReplayedCommands > 0)
        {
            StatusMessage = $"Opened {Path.GetFileName(path)} (+{result.ReplayedCommands} journaled ops)";
            ShowToast($"Recovered {result.ReplayedCommands} edit(s) from crash journal");
        }
        else
        {
            StatusMessage = $"Opened {Path.GetFileName(result.LoadedFrom)}";
        }
    }

    [RelayCommand]
    private void NewProject()
    {
        _session.NewProject();
        Playhead = TimeCode.Zero;
        ScrollOffsetSeconds = 0;
        HasMissingAssets = false;
        _missingAssets = Array.Empty<MissingOrChangedAsset>();
        StatusMessage = "New project created";
    }

    [RelayCommand]
    private void Undo()
    {
        if (!_session.Commands.CanUndo) return;
        _session.Commands.Undo();
        StatusMessage = "Undone";
    }

    [RelayCommand]
    private void Redo()
    {
        if (!_session.Commands.CanRedo) return;
        _session.Commands.Redo();
        StatusMessage = "Redone";
    }

    [RelayCommand]
    private void AddVideoTrack()
    {
        int count = Document.Tracks.Count(t => t.Kind == TrackKind.Video);
        if (count >= 4)
        {
            ShowToast("v1 UI supports up to 4 video tracks");
            return;
        }
        var track = new Track(Guid.NewGuid(), TrackKind.Video, $"V{count + 1}", 1.0, false, false, 72);
        _session.Commands.Execute(new AddTrackCommand(track));
    }

    [RelayCommand]
    private void AddAudioTrack()
    {
        int count = Document.Tracks.Count(t => t.Kind == TrackKind.Audio);
        if (count >= 4)
        {
            ShowToast("v1 UI supports up to 4 audio tracks");
            return;
        }
        var track = new Track(Guid.NewGuid(), TrackKind.Audio, $"A{count + 1}", 1.0, false, false, 56);
        _session.Commands.Execute(new AddTrackCommand(track));
    }

    [RelayCommand]
    private void CleanUnusedCaches()
    {
        _ = Task.Run(() =>
        {
            var openFps = Document.Assets.Select(a => a.Fingerprint).ToList();
            var report = _mediaService.CacheManager.CollectGarbage(openFps, ignoreGracePeriod: true);
            long remaining = _mediaService.CacheManager.ComputeTotalCacheBytes();
            Dispatcher.UIThread.Post(() =>
            {
                CacheUsageText = FormatBytes(remaining);
                ShowToast(report.DeletedFolders > 0
                    ? $"Cleaned {report.DeletedFolders} cache(s), reclaimed {FormatBytes(report.ReclaimedBytes)}"
                    : "No unused caches to clean");
            });
        });
    }

    [RelayCommand]
    private void ToggleRipple() => IsRippleMode = !IsRippleMode;

    [RelayCommand]
    private void ToggleSnap() => IsSnapEnabled = !IsSnapEnabled;

    [RelayCommand]
    private void ToggleInspector() => IsInspectorVisible = !IsInspectorVisible;

    [RelayCommand]
    private void TogglePlayPause()
    {
        if (_playback is null) return;
        _playback.TogglePlayPause();
        IsPlaying = _playback.State == PlaybackState.Playing;
    }

    [RelayCommand]
    private void StepFrame(int deltaFrames)
    {
        var step = TimeCode.FromFrames(deltaFrames, Document.Settings.Fps);
        var next = TimeCode.Max(TimeCode.Zero, Playhead + step);
        Playhead = next;
        _playback?.Seek(next);
    }

    [RelayCommand]
    private void SeekStart()
    {
        Playhead = TimeCode.Zero;
        _playback?.Seek(TimeCode.Zero);
    }

    [RelayCommand]
    private void SeekEnd()
    {
        var end = Document.TotalDuration;
        Playhead = end;
        _playback?.Seek(end);
    }

    public void BeginScrub() => _playback?.BeginScrub();
    public void ScrubTo(TimeCode t) => _playback?.ScrubTo(t);
    public void EndScrub() => _playback?.EndScrub();

    public event Action? PreviewFrameInvalidated;

    private unsafe void BlitLatestPreviewFrame()
    {
        Interlocked.Exchange(ref _uiBlitPending, 0);
        if (_playback is null) return;
        _playback.WithFrontBitmap(src =>
        {
            if (src.Width <= 0 || src.Height <= 0) return;
            if (PreviewBitmap is null || PreviewBitmap.PixelSize.Width != src.Width || PreviewBitmap.PixelSize.Height != src.Height)
            {
                PreviewBitmap = new WriteableBitmap(
                    new PixelSize(src.Width, src.Height),
                    new Vector(96, 96),
                    PixelFormat.Bgra8888,
                    AlphaFormat.Premul);
            }

            using var locked = PreviewBitmap.Lock();
            IntPtr srcPtr = src.GetPixels();
            IntPtr dstPtr = locked.Address;
            int copyBytes = Math.Min(src.RowBytes, locked.RowBytes);
            for (int y = 0; y < src.Height; y++)
            {
                Buffer.MemoryCopy(
                    (void*)(srcPtr + y * src.RowBytes),
                    (void*)(dstPtr + y * locked.RowBytes),
                    locked.RowBytes,
                    copyBytes);
            }
        });
        PreviewFrameInvalidated?.Invoke();
    }

    private void FlushTelemetry()
    {
        Interlocked.Exchange(ref _telemetryDispatchPending, 0);
        var t = Interlocked.Exchange(ref _pendingTelemetry, null);
        if (t is not null)
            ApplyTelemetry(t);
    }

    private void ApplyTelemetry(PlaybackTelemetry t)
    {
        IsPlaying = t.State == PlaybackState.Playing;
        if (t.State == PlaybackState.Playing)
        {
            _updatingPlayheadFromEngine = true;
            try { Playhead = t.Playhead; }
            finally { _updatingPlayheadFromEngine = false; }
        }

        QualityChipText = $"{t.PreviewHeight}p • {t.DroppedVideoFrames} drops";
        QualityTooltip = $"{t.LadderDescription} • Render {t.LastRenderMs:F1} ms • Drift {t.AvDriftMs:+0.0;-0.0;0.0} ms • Audio drops {t.AudioDropouts}";

        // Map stereo peak (30 dB range: -30 dB .. 0 dB) to bar height 2..20 px
        PeakLeftHeight = MapPeakToPixels(t.PeakLeft);
        PeakRightHeight = MapPeakToPixels(t.PeakRight);
    }

    private static double MapPeakToPixels(float linear)
    {
        if (linear <= 0.0001f) return 2.0;
        double db = 20.0 * Math.Log10(linear);
        double norm = Math.Clamp((db + 30.0) / 30.0, 0.0, 1.0);
        return 2.0 + norm * 18.0;
    }

    [RelayCommand]
    private void ZoomIn() => PixelsPerFrame = Math.Clamp(PixelsPerFrame * 1.25, 0.02, 8.0);

    [RelayCommand]
    private void ZoomOut() => PixelsPerFrame = Math.Clamp(PixelsPerFrame / 1.25, 0.02, 8.0);

    public double TimelineViewportWidth { get; set; } = 900.0;

    [RelayCommand]
    private void ZoomFit()
    {
        var dur = Document.TotalDuration;
        if (dur <= TimeCode.Zero || TimelineViewportWidth <= 40.0)
        {
            PixelsPerFrame = 2.0;
            ScrollOffsetSeconds = 0.0;
            return;
        }

        long totalFrames = Math.Max(1, dur.TotalFrames(Document.Settings.Fps));
        double targetPxPerFrame = (TimelineViewportWidth - 32.0) / totalFrames;
        PixelsPerFrame = Math.Clamp(targetPxPerFrame, 0.02, 8.0);
        ScrollOffsetSeconds = 0.0;
    }

    [RelayCommand]
    private void ExportPlaceholder() => ShowToast("Export pipeline activates in M5");

    [RelayCommand]
    private void RestoreCrashRecovery()
    {
        if (_pendingRecovery is null) return;
        var doc = _crashRecovery.LoadRecoveryDocument(_pendingRecovery);
        if (doc is not null)
        {
            _session.RestoreFromRecovery(doc, _pendingRecovery.OriginalProjectPath);
            _mediaService.RefreshAndQueueMissingCaches(_session);
            RefreshRelinkBanner();
            ShowToast("Restored project from crash recovery snapshot");
        }
        _crashRecovery.ClearPendingRecovery();
        _pendingRecovery = null;
        HasPendingRecovery = false;
    }

    [RelayCommand]
    private void DismissCrashRecovery()
    {
        _crashRecovery.ClearPendingRecovery();
        _pendingRecovery = null;
        HasPendingRecovery = false;
    }

    public void ShowToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;

        ToastMessage = message;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3200, token);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                        ToastMessage = null;
                });
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}
