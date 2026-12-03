using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NinjaVideo.App.Controls;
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

public enum BinViewMode
{
    Tiles,
    List,
    Cache
}

public sealed partial class CachedBinItemViewModel : ObservableObject
{
    public CachedBinItemViewModel(
        CachedAssetEntry entry,
        MediaKind? projectKind,
        string? fingerprint,
        string formattedSize)
    {
        CacheId = entry.CacheId;
        DisplayName = entry.DisplayName;
        OriginalPath = entry.OriginalPath;
        TotalBytes = entry.TotalBytes;
        FormattedSize = formattedSize;
        IsInCurrentProject = entry.IsInCurrentProject;
        ProjectAssetId = entry.ProjectAssetId;
        Fingerprint = fingerprint;
        LastAccessUtc = entry.LastAccessUtc;

        var artifacts = new List<string>(5);
        if (entry.HasProxy) artifacts.Add("Proxy");
        else if (entry.HasHeadProxy) artifacts.Add("Head proxy");
        if (entry.HasAudioCache) artifacts.Add("Audio");
        if (entry.HasWaveform) artifacts.Add("Waveform");
        if (entry.ThumbCount > 0) artifacts.Add($"{entry.ThumbCount} thumb(s)");
        ArtifactsSummary = artifacts.Count > 0 ? string.Join(", ", artifacts) : "Cache files";

        InferredKind = projectKind ?? (entry.HasProxy || entry.HasHeadProxy || entry.ThumbCount > 0
            ? MediaKind.Video
            : (entry.HasAudioCache || entry.HasWaveform ? MediaKind.Audio : MediaKind.Video));

        (BadgeText, BadgeColorHex) = projectKind switch
        {
            MediaKind.Audio => ("AUD", "#2E614E"),
            MediaKind.Image => ("IMG", "#5B4378"),
            MediaKind.Video => ("VID", "#2B4C7E"),
            _ when entry.HasProxy || entry.HasHeadProxy || entry.ThumbCount > 0 => ("VID", "#2B4C7E"),
            _ when entry.HasAudioCache || entry.HasWaveform => ("AUD", "#2E614E"),
            _ => ("CACHE", "#554C3A")
        };

        CanAddToTimeline = entry.ProjectAssetId.HasValue ||
                           (!string.IsNullOrWhiteSpace(entry.OriginalPath) && File.Exists(entry.OriginalPath));

        AddTooltip = entry.ProjectAssetId.HasValue
            ? "Add to timeline at playhead (or drag onto timeline)"
            : CanAddToTimeline
                ? "Import using existing cache & add to timeline (or drag onto timeline)"
                : string.IsNullOrWhiteSpace(entry.OriginalPath)
                    ? "Legacy cache has no recorded source file path — import the video file normally"
                    : $"Original file not found: {entry.OriginalPath}";

        StatusText = entry.IsInCurrentProject ? "In project" : (CanAddToTimeline ? "Cached" : "Missing file");
        StatusColorHex = entry.IsInCurrentProject ? "#2E6F4E" : (CanAddToTimeline ? "#2C586E" : "#6E5A28");
        DetailsLine = $"{FormattedSize} • {ArtifactsSummary}";

        string accessLocal = entry.LastAccessUtc == DateTime.MinValue
            ? "Unknown"
            : entry.LastAccessUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        string pathLine = string.IsNullOrWhiteSpace(entry.OriginalPath) ? "(legacy cache — path not recorded)" : entry.OriginalPath;
        TooltipText = $"{pathLine}\nCache ID: {entry.CacheId}\nSize: {FormattedSize}\nFiles: {ArtifactsSummary}\nLast accessed: {accessLocal}";
    }

    public string CacheId { get; }
    public string DisplayName { get; }
    public string? OriginalPath { get; }
    public long TotalBytes { get; }
    public string FormattedSize { get; }
    public bool IsInCurrentProject { get; }
    public Guid? ProjectAssetId { get; }
    public string? Fingerprint { get; }
    public DateTime LastAccessUtc { get; }
    public MediaKind InferredKind { get; }
    public bool CanAddToTimeline { get; }
    public string AddTooltip { get; }
    public string ArtifactsSummary { get; }
    public string BadgeText { get; }
    public string BadgeColorHex { get; }
    public string StatusText { get; }
    public string StatusColorHex { get; }
    public string DetailsLine { get; }
    public string TooltipText { get; }

    [ObservableProperty]
    private bool _isClearing;
}

public sealed partial class TrackHeaderViewModel : ObservableObject
{
    public TrackHeaderViewModel(
        Track track,
        bool canRemove,
        Action<Track> onMuteToggle,
        Action<Track> onLockToggle,
        Action<Track> onRemove)
    {
        Track = track;
        CanRemove = canRemove;
        _heightPx = track.HeightPx;
        _onMuteToggle = onMuteToggle;
        _onLockToggle = onLockToggle;
        _onRemove = onRemove;
    }

    private readonly Action<Track> _onMuteToggle;
    private readonly Action<Track> _onLockToggle;
    private readonly Action<Track> _onRemove;

    public Track Track { get; }
    public Guid TrackId => Track.Id;
    public string Name => Track.Name;
    public bool CanRemove { get; }

    [ObservableProperty]
    private int _heightPx;

    public bool IsMuted => Track.Muted;
    public bool IsLocked => Track.Locked;
    public string KindBadge => Track.Kind == TrackKind.Video ? "V" : "A";

    [RelayCommand]
    private void ToggleMute() => _onMuteToggle(Track);

    [RelayCommand]
    private void ToggleLock() => _onLockToggle(Track);

    [RelayCommand]
    private void Remove() => _onRemove(Track);
}

public sealed partial class MediaBinItemViewModel : ObservableObject
{
    public MediaBinItemViewModel(PendingImportItem pending, bool isDetailsView = false)
    {
        Asset = new MediaAsset(
            pending.Id, pending.Kind, pending.OriginalPath, string.Empty,
            TimeCode.Zero, Rational.Fps30, 0, 0, 0, "bt709",
            pending.State, 0, pending.ErrorSummary, false);
        Thumbnail = null;
        FileName = Path.GetFileName(pending.OriginalPath);
        DurationText = pending.State == AssetState.Quarantined ? "Error" : "--:--:--:--";
        DetailedDurationText = DurationText;
        DetailsText = pending.Kind.ToString();
        StatusText = pending.State == AssetState.Quarantined ? "Quarantined" : "Probing...";
        StatusColorHex = pending.State == AssetState.Quarantined ? "#8C2D2D" : "#6E5A28";
        KindDisplayName = pending.Kind.ToString();
        (KindBadge, KindBadgeColorHex) = GetKindBadge(pending.Kind);
        ResolutionText = "—";
        FpsText = pending.Kind == MediaKind.Image ? "Still" : "—";
        AudioText = pending.Kind == MediaKind.Image ? "None" : "Pending";
        ColorText = "—";
        FileSizeText = TryGetFileSizeText(pending.OriginalPath);
        TimelineUseCount = 0;
        TimelineUseText = "Not in timeline";
        CompactDetailsLine = $"{DurationText} • {KindDisplayName} • {FileSizeText}";
        CacheBytes = 0;
        IsProxyActive = false;
        HasAudioCache = false;
        CacheSizeText = string.Empty;
        CacheChipText = string.Empty;
        CacheTooltipText = "No disk cache";
        ErrorTooltip = pending.ErrorSummary;
        IsReadyToInsert = false;
        _isDetailsView = isDetailsView;
    }

    public MediaBinItemViewModel(
        MediaAsset asset,
        Rational projectFps,
        Bitmap? thumbnail,
        int timelineUseCount = 0,
        bool isDetailsView = false,
        long cacheBytes = 0,
        bool isProxyActive = false,
        bool hasAudioCache = false)
    {
        Asset = asset;
        Thumbnail = thumbnail;
        FileName = Path.GetFileName(asset.OriginalPath);
        DurationText = asset.Kind == MediaKind.Image
            ? "Image"
            : asset.Duration.ToTimecodeString(projectFps);

        DetailedDurationText = asset.Kind == MediaKind.Image
            ? "4.0 s default still"
            : $"{DurationText} ({Math.Max(0, asset.Duration.TotalFrames(projectFps))} frames)";

        DetailsText = asset.Kind switch
        {
            MediaKind.Audio => "Audio",
            MediaKind.Image => $"{asset.Width}×{asset.Height} • Still",
            _ => asset.Width > 0 ? $"{asset.Width}×{asset.Height}" : "Video"
        };

        StatusText = asset.State switch
        {
            AssetState.Probing => "Probing...",
            AssetState.Ready => asset.Kind == MediaKind.Video ? (isProxyActive ? "Proxy queued" : "Direct") : "Ready",
            AssetState.Transcoding => $"Proxy {asset.ProxyProgressPercent}%",
            AssetState.ReadyWithProxy => "Proxy Ready",
            AssetState.Failed => "Missing",
            AssetState.Quarantined => "Quarantined",
            _ => asset.State.ToString()
        };

        StatusColorHex = asset.State switch
        {
            AssetState.ReadyWithProxy => "#2E6F4E",
            AssetState.Ready => asset.Kind == MediaKind.Video ? (isProxyActive ? "#3C5778" : "#2C586E") : "#2E6F4E",
            AssetState.Transcoding or AssetState.Probing => "#6E5A28",
            AssetState.Quarantined or AssetState.Failed => "#8C2D2D",
            _ => "#3A404D"
        };

        KindDisplayName = asset.Kind.ToString();
        (KindBadge, KindBadgeColorHex) = GetKindBadge(asset.Kind);
        ResolutionText = asset.Width > 0 && asset.Height > 0
            ? (asset.RotationDegrees != 0 ? $"{asset.Width}×{asset.Height} ({asset.RotationDegrees}°)" : $"{asset.Width}×{asset.Height}")
            : (asset.Kind == MediaKind.Audio ? "Audio only" : "—");
        FpsText = asset.Kind == MediaKind.Image
            ? "Still"
            : asset.SourceFps.Num > 0 ? $"{asset.SourceFps.ToDouble():0.##} fps" : "—";
        AudioText = asset.Kind == MediaKind.Image
            ? "None"
            : (asset.HasAudio ? "Included" : "No audio");
        ColorText = BuildColorSummary(asset);
        FileSizeText = TryGetFileSizeText(asset.OriginalPath);
        TimelineUseCount = timelineUseCount;
        TimelineUseText = timelineUseCount switch
        {
            0 => "Not in timeline",
            1 => "Used in 1 clip",
            _ => $"Used in {timelineUseCount} clips"
        };

        CompactDetailsLine = asset.Kind switch
        {
            MediaKind.Audio => $"{DurationText} • {AudioText} • {FileSizeText}",
            MediaKind.Image => $"{ResolutionText} • Still • {FileSizeText}",
            _ => $"{DurationText} • {ResolutionText} • {FpsText} • {FileSizeText}"
        };

        CacheBytes = Math.Max(0L, cacheBytes);
        IsProxyActive = isProxyActive;
        HasAudioCache = hasAudioCache;
        CacheSizeText = CacheBytes > 0 ? FormatByteCount(CacheBytes) : string.Empty;
        CacheChipText = CacheBytes > 0 ? $"Cached {CacheSizeText}" : string.Empty;
        CacheTooltipText = CacheBytes > 0
            ? $"Cached on disk ({CacheSizeText}) — right-click for cache options"
            : "No disk cache (playing directly from source)";

        ErrorTooltip = asset.ErrorSummary;
        IsReadyToInsert = asset.State is AssetState.Ready or AssetState.ReadyWithProxy or AssetState.Transcoding;
        _isDetailsView = isDetailsView;
    }

    public MediaAsset Asset { get; }
    public Guid AssetId => Asset.Id;
    public bool IsProxyActive { get; }
    public bool HasAudioCache { get; }
    public string FileName { get; }
    public string OriginalPath => Asset.OriginalPath;
    public string DurationText { get; }
    public string DetailedDurationText { get; }
    public string DetailsText { get; }
    public string CompactDetailsLine { get; }
    public string KindDisplayName { get; }
    public string KindBadge { get; }
    public string KindBadgeColorHex { get; }
    public string ResolutionText { get; }
    public string FpsText { get; }
    public string AudioText { get; }
    public string ColorText { get; }
    public string ColorAndSizeText => $"{ColorText} • {FileSizeText}";
    public string FileSizeText { get; }
    public int TimelineUseCount { get; }
    public string TimelineUseText { get; }
    public string StatusText { get; }
    public string StatusColorHex { get; }
    public string? ErrorTooltip { get; }
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorTooltip);
    public bool IsReadyToInsert { get; }
    public bool HasThumbnail => Thumbnail is not null;
    public long CacheBytes { get; }
    public bool IsCached => CacheBytes > 0;
    public string CacheSizeText { get; }
    public string CacheChipText { get; }
    public string CacheTooltipText { get; }
    public string CacheId => string.IsNullOrWhiteSpace(Asset.Fingerprint)
        ? string.Empty
        : AssetFingerprint.GetCacheId(Asset.Fingerprint);
    public string RemoveTooltip => TimelineUseCount > 0
        ? $"Used in {TimelineUseCount} timeline clip(s) — right-click to remove all"
        : "Remove from Media Bin (Del)";

    [ObservableProperty]
    private Bitmap? _thumbnail;

    [ObservableProperty]
    private bool _isDetailsView;

    partial void OnThumbnailChanged(Bitmap? value) => OnPropertyChanged(nameof(HasThumbnail));

    private static (string Badge, string ColorHex) GetKindBadge(MediaKind kind) => kind switch
    {
        MediaKind.Audio => ("AUD", "#2E614E"),
        MediaKind.Image => ("IMG", "#5B4378"),
        _ => ("VID", "#2B4C7E")
    };

    private static string BuildColorSummary(MediaAsset asset)
    {
        if (asset.Kind == MediaKind.Audio) return "—";
        string matrix = string.IsNullOrWhiteSpace(asset.ColorMatrix) ? "bt709" : asset.ColorMatrix;
        if (!string.IsNullOrWhiteSpace(asset.ColorPrimaries) &&
            !string.Equals(asset.ColorPrimaries, matrix, StringComparison.OrdinalIgnoreCase))
        {
            return $"{matrix} / {asset.ColorPrimaries}";
        }
        return matrix;
    }

    private static string TryGetFileSizeText(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "—";
            return FormatByteCount(new FileInfo(path).Length);
        }
        catch
        {
            return "—";
        }
    }

    private static string FormatByteCount(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = Math.Max(0L, bytes);
        int u = 0;
        while (v >= 1024.0 && u < units.Length - 1)
        {
            v /= 1024.0;
            u++;
        }
        return u == 0 ? $"{bytes} B" : $"{v:0.#} {units[u]}";
    }
}

public sealed partial class MainWindowViewModel : ObservableObject, ITimelineEditHost
{
    private readonly ProjectSession _session;
    private readonly CrashRecoveryService _crashRecovery;
    private readonly MediaImportService _mediaService;
    private PlaybackController? _playback;
    private Action<Guid, string?, string?>? _releaseAssetHandles;
    private readonly ConcurrentDictionary<string, Bitmap?> _thumbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _thumbLoading = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _cacheBytesById = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _audioCachePresentById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(Guid? TrackId, TimeCode? DropTime)>> _pendingAutoInserts = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<CachedAssetEntry> _lastCachedEntries = Array.Empty<CachedAssetEntry>();
    private int _lastDocumentAssetCount;

    private CrashRecoveryInfo? _pendingRecovery;
    private IReadOnlyList<MissingOrChangedAsset> _missingAssets = Array.Empty<MissingOrChangedAsset>();
    private bool _updatingPlayheadFromEngine;
    private int _uiBlitPending;
    private int _telemetryDispatchPending;
    private PlaybackTelemetry? _pendingTelemetry;

    [ObservableProperty]
    private TimelineDocument _document;

    [ObservableProperty]
    private Guid? _selectedClipId;

    [ObservableProperty]
    private Guid? _selectedTransitionId;

    [ObservableProperty]
    private TimeCode _playhead = TimeCode.Zero;

    [ObservableProperty]
    private double _pixelsPerFrame = 2.0;

    [ObservableProperty]
    private double _scrollOffsetSeconds;

    [ObservableProperty]
    private double _timelineVerticalOffset;

    [ObservableProperty]
    private double _timelineViewportHeight = 220.0;

    [ObservableProperty]
    private bool _isRippleMode;

    [ObservableProperty]
    private bool _isSnapEnabled = true;

    [ObservableProperty]
    private bool _isPreviewSnapEnabled = true;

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
    private BinViewMode _binView = BinViewMode.Tiles;

    [ObservableProperty]
    private bool _filterCachedOnly;

    [ObservableProperty]
    private bool _isDirectMode;

    [ObservableProperty]
    private bool _autoExtractAudio = true;

    public bool IsBinThumbnailView => BinView == BinViewMode.Tiles;

    public bool IsBinDetailsView
    {
        get => BinView == BinViewMode.List;
        set => BinView = value ? BinViewMode.List : BinViewMode.Tiles;
    }

    public bool IsBinCacheView => BinView == BinViewMode.Cache;
    public bool IsBinMediaView => BinView != BinViewMode.Cache;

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
    private bool _hasUnsavedClosePrompt;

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

    [ObservableProperty]
    private bool _isExporting;

    [ObservableProperty]
    private double _exportProgressPercent;

    [ObservableProperty]
    private string _exportStatusText = string.Empty;

    [ObservableProperty]
    private bool _hasCompletedExportReveal;

    [ObservableProperty]
    private bool _hasToastRevealAction;

    [ObservableProperty]
    private TimeCode? _inPoint;

    [ObservableProperty]
    private TimeCode? _outPoint;

    private Clip? _copiedClipTemplate;
    private string? _lastExportedPath;
    private readonly ExportQueueService _exportQueue = new();
    private CancellationTokenSource? _toastCts;

    public ObservableCollection<TrackHeaderViewModel> TrackHeaders { get; } = new();
    public ObservableCollection<MediaBinItemViewModel> MediaBinItems { get; } = new();
    public ObservableCollection<CachedBinItemViewModel> CachedMediaItems { get; } = new();
    public TimelineMediaCache TimelineMediaCache { get; }
    public ITimelineEditHost TimelineEditHost => this;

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
        TimelineMediaCache = new TimelineMediaCache(_mediaService.CachePaths);

        if (pendingRecovery is not null)
        {
            HasPendingRecovery = true;
            RecoverySummary = $"Recovered unsaved state from {pendingRecovery.TimestampUtc.ToLocalTime():HH:mm:ss} ({pendingRecovery.ExceptionSummary})";
        }

        _mediaService.DirectMode = _isDirectMode;
        _mediaService.AutoExtractAudio = _autoExtractAudio;
        _mediaService.SetTimelineRelevanceSelector(ComputeTimelineRelevanceOrder);
        _mediaService.Notification += msg => Dispatcher.UIThread.Post(() => ShowToast(msg));
        _mediaService.PendingImportsChanged += () => Dispatcher.UIThread.Post(() =>
        {
            foreach (var q in _mediaService.PendingImports)
            {
                if (q.State == AssetState.Quarantined)
                    _pendingAutoInserts.Remove(q.OriginalPath);
            }
            RefreshMediaBin();
        });
        _mediaService.DecoderGenerationBumped += (_, _) => _playback?.NotifySnapshotChanged();
        _mediaService.JobFarm.JobCompleted += job => Dispatcher.UIThread.Post(() =>
        {
            var asset = Document.Assets.FirstOrDefault(a => a.Id == job.AssetId);
            if (asset is not null)
            {
                TimelineMediaCache.InvalidateAsset(asset.Fingerprint);
                if (ColorimetryHelper.IsHdrOrBt2020(asset))
                    ShowToast($"HDR/BT.2020 detected in '{Path.GetFileName(asset.OriginalPath)}': converted as BT.709.");
            }
            RefreshMediaBin();
            RefreshCacheUsageAsync();
        });

        _exportQueue.ProgressUpdated += state => Dispatcher.UIThread.Post(() => ApplyExportProgress(state));
        _exportQueue.ExportFinished += state => Dispatcher.UIThread.Post(() => ApplyExportFinished(state));

        if (playback is not null)
            AttachPlayback(playback);

        _session.StateChanged += OnSessionStateChanged;
        _session.PreviewUpdated += OnSessionPreviewUpdated;
        _session.Autosave.Autosaved += _ =>
            Dispatcher.UIThread.Post(() => StatusMessage = $"Autosaved ({DateTime.Now:HH:mm:ss})");

        RebuildTrackHeaders();
        _lastDocumentAssetCount = Document.Assets.Length;
        RefreshMediaBin();
        RefreshCacheUsageAsync();
    }

    public void AttachPlayback(PlaybackController playback, Action<Guid, string?, string?>? releaseAssetHandles = null)
    {
        _playback = playback;
        _releaseAssetHandles = releaseAssetHandles;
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

    private static readonly string AppVersion = ResolveAppVersion();

    private static string ResolveAppVersion()
    {
        var raw = typeof(MainWindowViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(raw))
            return typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

        int plus = raw.IndexOf('+');
        return plus > 0 ? raw[..plus] : raw;
    }

    public string WindowTitle
    {
        get
        {
            string name = _session.ProjectPath is not null
                ? Path.GetFileName(_session.ProjectPath)
                : "Untitled Project";
            string dirty = _session.IsDirty ? "*" : string.Empty;
            return $"{name}{dirty} — NinjaVideo v{AppVersion}";
        }
    }

    public bool HasBinItems => MediaBinItems.Count > 0;
    public bool IsBinEmpty => MediaBinItems.Count == 0 && string.IsNullOrWhiteSpace(BinSearchText);
    public bool ShowMediaBinList => IsBinMediaView && MediaBinItems.Count > 0;
    public bool ShowBinEmptyState => IsBinMediaView && MediaBinItems.Count == 0;
    public string BinEmptyTitle => !string.IsNullOrWhiteSpace(BinSearchText)
        ? "No matching media"
        : (FilterCachedOnly ? "No cached media in bin" : "No media imported");
    public string BinEmptySubtitle => !string.IsNullOrWhiteSpace(BinSearchText)
        ? "Try clearing the search query."
        : (FilterCachedOnly
            ? "No imported media has disk cache files yet. Turn off Cached filter to view all media."
            : "Drop video, audio, or image files here or press Ctrl+I.");
    public bool HasCachedItems => CachedMediaItems.Count > 0;
    public bool ShowCacheList => IsBinCacheView && CachedMediaItems.Count > 0;
    public bool ShowCacheEmptyState => IsBinCacheView && CachedMediaItems.Count == 0;
    public string CachedTabHeaderCount => CachedMediaItems.Count > 0 ? $"Cache ({CachedMediaItems.Count})" : "Cache";
    public bool HasUnusedCachedItems => CachedMediaItems.Any(c => !c.IsInCurrentProject);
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
    partial void OnBinSearchTextChanged(string value)
    {
        RefreshMediaBin();
        RebuildCachedMediaItemsView();
    }

    partial void OnSelectedSortFieldChanged(BinSortField value) => RefreshMediaBin();

    partial void OnBinViewChanged(BinViewMode value)
    {
        OnPropertyChanged(nameof(IsBinThumbnailView));
        OnPropertyChanged(nameof(IsBinDetailsView));
        OnPropertyChanged(nameof(IsBinCacheView));
        OnPropertyChanged(nameof(IsBinMediaView));
        OnPropertyChanged(nameof(ShowMediaBinList));
        OnPropertyChanged(nameof(ShowBinEmptyState));
        OnPropertyChanged(nameof(ShowCacheList));
        OnPropertyChanged(nameof(ShowCacheEmptyState));

        bool isDetails = value == BinViewMode.List;
        foreach (var item in MediaBinItems)
            item.IsDetailsView = isDetails;

        if (value == BinViewMode.Cache)
            RefreshCacheUsageAsync();
    }

    partial void OnFilterCachedOnlyChanged(bool value)
    {
        RefreshMediaBin();
        if (value)
            RefreshCacheUsageAsync();
    }

    partial void OnIsDirectModeChanged(bool value)
    {
        _mediaService.DirectMode = value;
        StatusMessage = value
            ? "Direct Mode enabled — video imports skip proxy transcoding"
            : "Auto Video Proxy enabled — video imports queue background proxies";
    }

    partial void OnAutoExtractAudioChanged(bool value)
    {
        _mediaService.AutoExtractAudio = value;
        StatusMessage = value
            ? "Audio Extract enabled — new imports extract PCM audio & waveforms"
            : "Audio Extract disabled — new imports stay zero-cache (trimmed on export)";
    }

    private bool _updatingInspectorFromDocument;
    private bool _gainDragActive;
    private bool _transformDragActive;
    private Guid? _resizingTrackId;

    partial void OnSelectedClipIdChanged(Guid? value)
    {
        NotifyInspectorChanged();
    }

    partial void OnSelectedTransitionIdChanged(Guid? value)
    {
        NotifyInspectorChanged();
    }

    private void OnSessionStateChanged()
    {
        Document = _session.Document;
        if (SelectedClipId.HasValue && !Document.Clips.Any(c => c.Id == SelectedClipId.Value))
        {
            SelectedClipId = null;
        }
        if (SelectedTransitionId.HasValue && !Document.Transitions.Any(t => t.Id == SelectedTransitionId.Value))
        {
            SelectedTransitionId = null;
        }
        _playback?.NotifySnapshotChanged();
        RebuildTrackHeaders();
        RefreshMediaBin();
        if (HasMissingAssets)
            RefreshRelinkBanner();
        NotifyCalculatedProperties();
        NotifyInspectorChanged();
        OnPropertyChanged(nameof(HasTimelineClips));

        if (Document.Assets.Length != _lastDocumentAssetCount)
        {
            _lastDocumentAssetCount = Document.Assets.Length;
            RefreshCacheUsageAsync();
        }

        if (_pendingAutoInserts.Count > 0)
        {
            foreach (var asset in Document.Assets)
            {
                if (_pendingAutoInserts.Remove(asset.OriginalPath, out var requests))
                {
                    foreach (var (trackId, dropTime) in requests)
                    {
                        if (trackId.HasValue && dropTime.HasValue)
                            InsertAssetAt(asset.Id, trackId.Value, dropTime.Value);
                        else
                            InsertAssetAtPlayhead(asset.Id);
                    }
                }
            }
        }
    }

    private void OnSessionPreviewUpdated()
    {
        Document = _session.Document;
        _playback?.NotifySnapshotChanged();
        NotifyCalculatedProperties();
        NotifyInspectorChanged();
    }

    public Clip? SelectedClip => SelectedClipId.HasValue
        ? Document.Clips.FirstOrDefault(c => c.Id == SelectedClipId.Value)
        : null;

    public Transition? SelectedTransition => SelectedTransitionId.HasValue
        ? Document.Transitions.FirstOrDefault(t => t.Id == SelectedTransitionId.Value)
        : null;

    public bool HasSelectedClip => SelectedClip is not null;
    public bool HasSelectedTransition => SelectedTransition is not null;
    public bool HasSelectedTimelineItem => HasSelectedClip || HasSelectedTransition;
    public bool IsProjectInspectorVisible => !HasSelectedClip && !HasSelectedTransition;

    public string SelectedClipName
    {
        get
        {
            var clip = SelectedClip;
            if (clip is null) return string.Empty;
            var asset = Document.Assets.FirstOrDefault(a => a.Id == clip.AssetId);
            return asset is not null ? Path.GetFileName(asset.OriginalPath) : "Clip";
        }
    }

    public string SelectedClipTrackName
    {
        get
        {
            var clip = SelectedClip;
            if (clip is null) return string.Empty;
            var track = Document.Tracks.FirstOrDefault(t => t.Id == clip.TrackId);
            var asset = Document.Assets.FirstOrDefault(a => a.Id == clip.AssetId);
            string kind = asset?.Kind.ToString() ?? "Media";
            return track is not null ? $"{track.Name} • {kind}" : kind;
        }
    }

    public string SelectedClipSourceInText => SelectedClip is { } c
        ? $"{c.SourceIn.ToTimecodeString(Document.Settings.Fps)} ({c.SourceIn.TotalFrames(Document.Settings.Fps)} f)"
        : string.Empty;

    public string SelectedClipSourceOutText => SelectedClip is { } c
        ? $"{(c.SourceIn + c.Length).ToTimecodeString(Document.Settings.Fps)} ({(c.SourceIn + c.Length).TotalFrames(Document.Settings.Fps)} f)"
        : string.Empty;

    public string SelectedClipTrackStartText => SelectedClip is { } c
        ? c.TrackStart.ToTimecodeString(Document.Settings.Fps)
        : string.Empty;

    public string SelectedClipDurationText => SelectedClip is { } c
        ? $"{c.Length.ToTimecodeString(Document.Settings.Fps)} ({c.Length.TotalFrames(Document.Settings.Fps)} f)"
        : string.Empty;

    public string SelectedClipAdjacentTransitionText
    {
        get
        {
            var clip = SelectedClip;
            if (clip is null) return "None";
            var tr = Document.Transitions.FirstOrDefault(t => t.LeftClipId == clip.Id || t.RightClipId == clip.Id);
            if (tr is null) return "None";
            return $"{tr.Type} ({tr.Duration.TotalFrames(Document.Settings.Fps)} f)";
        }
    }

    public bool HasSelectedVideoClip => SelectedClip is { } c
        && Document.Tracks.FirstOrDefault(t => t.Id == c.TrackId)?.Kind == TrackKind.Video;

    public bool HasNonDefaultSelectedClipTransform => SelectedClip is { } c && (
        c.FillFrame ||
        Math.Abs(c.Scale - 1.0) >= 1e-4 ||
        Math.Abs(c.OffsetX) >= 1e-3 ||
        Math.Abs(c.OffsetY) >= 1e-3 ||
        Math.Abs(c.RotationDegrees) >= 1e-3 ||
        Math.Abs(c.Opacity - 1.0) >= 1e-4);

    public bool IsSelectedClipFitMode => SelectedClip is { } c && !c.FillFrame;
    public bool IsSelectedClipFillMode => SelectedClip is { } c && c.FillFrame;

    public double TransformOffsetXRange => Math.Max(480.0, Document.Settings.Width);
    public double TransformOffsetXRangeNeg => -TransformOffsetXRange;
    public double TransformOffsetYRange => Math.Max(480.0, Document.Settings.Height);
    public double TransformOffsetYRangeNeg => -TransformOffsetYRange;

    public double SelectedClipScalePercent
    {
        get => SelectedClip is { } c ? Math.Round(c.Scale * 100.0, 1) : 100.0;
        set
        {
            if (_updatingInspectorFromDocument || SelectedClip is not { } clip) return;
            if (IsTrackLocked(clip.TrackId)) return;
            double clampedScale = Math.Clamp(value / 100.0, 0.1, 4.0);
            if (Math.Abs(clampedScale - clip.Scale) < 0.0005) return;
            ApplyOrPreviewClipTransform(clip, clampedScale, clip.OffsetX, clip.OffsetY, clip.RotationDegrees, clip.Opacity, clip.FillFrame);
        }
    }

    public string SelectedClipScaleText => $"{SelectedClipScalePercent:0}%";

    public double SelectedClipOffsetX
    {
        get => SelectedClip?.OffsetX ?? 0.0;
        set
        {
            if (_updatingInspectorFromDocument || SelectedClip is not { } clip) return;
            if (IsTrackLocked(clip.TrackId)) return;
            double clamped = Math.Round(Math.Clamp(value, TransformOffsetXRangeNeg, TransformOffsetXRange), 1);
            if (Math.Abs(clamped - clip.OffsetX) < 0.05) return;
            ApplyOrPreviewClipTransform(clip, clip.Scale, clamped, clip.OffsetY, clip.RotationDegrees, clip.Opacity, clip.FillFrame);
        }
    }

    public double SelectedClipOffsetY
    {
        get => SelectedClip?.OffsetY ?? 0.0;
        set
        {
            if (_updatingInspectorFromDocument || SelectedClip is not { } clip) return;
            if (IsTrackLocked(clip.TrackId)) return;
            double clamped = Math.Round(Math.Clamp(value, TransformOffsetYRangeNeg, TransformOffsetYRange), 1);
            if (Math.Abs(clamped - clip.OffsetY) < 0.05) return;
            ApplyOrPreviewClipTransform(clip, clip.Scale, clip.OffsetX, clamped, clip.RotationDegrees, clip.Opacity, clip.FillFrame);
        }
    }

    public double SelectedClipRotationDegrees
    {
        get => SelectedClip?.RotationDegrees ?? 0.0;
        set
        {
            if (_updatingInspectorFromDocument || SelectedClip is not { } clip) return;
            if (IsTrackLocked(clip.TrackId)) return;
            double clamped = Math.Round(Math.Clamp(value, -180.0, 180.0), 1);
            if (Math.Abs(clamped - clip.RotationDegrees) < 0.05) return;
            ApplyOrPreviewClipTransform(clip, clip.Scale, clip.OffsetX, clip.OffsetY, clamped, clip.Opacity, clip.FillFrame);
        }
    }

    public double SelectedClipOpacityPercent
    {
        get => SelectedClip is { } c ? Math.Round(c.Opacity * 100.0, 1) : 100.0;
        set
        {
            if (_updatingInspectorFromDocument || SelectedClip is not { } clip) return;
            if (IsTrackLocked(clip.TrackId)) return;
            double clamped = Math.Clamp(value / 100.0, 0.0, 1.0);
            if (Math.Abs(clamped - clip.Opacity) < 0.001) return;
            ApplyOrPreviewClipTransform(clip, clip.Scale, clip.OffsetX, clip.OffsetY, clip.RotationDegrees, clamped, clip.FillFrame);
        }
    }

    private void ApplyOrPreviewClipTransform(
        Clip clip,
        double scale,
        double offsetX,
        double offsetY,
        double rotationDegrees,
        double opacity,
        bool fillFrame)
    {
        var cmd = new SetClipTransformCommand(clip.Id, scale, offsetX, offsetY, rotationDegrees, opacity, fillFrame);
        if (_transformDragActive && _session.Commands.IsInTransaction)
            _session.PreviewInTransaction(cmd);
        else
            _session.Commands.Execute(cmd);
    }

    [RelayCommand]
    private void SetSelectedClipFillMode(string? fillText)
    {
        if (SelectedClip is not { } clip || IsTrackLocked(clip.TrackId)) return;
        bool fill = string.Equals(fillText, "true", StringComparison.OrdinalIgnoreCase);
        if (clip.FillFrame == fill) return;
        _session.Commands.Execute(new SetClipTransformCommand(clip.Id, clip.Scale, clip.OffsetX, clip.OffsetY, clip.RotationDegrees, clip.Opacity, fill));
        StatusMessage = fill ? "Clip set to Fill / Crop to frame" : "Clip set to Fit (letterbox)";
    }

    [RelayCommand]
    private void SetSelectedClipRotationPreset(string? degText)
    {
        if (SelectedClip is not { } clip || IsTrackLocked(clip.TrackId)) return;
        if (double.TryParse(degText, NumberStyles.Float, CultureInfo.InvariantCulture, out double deg))
        {
            double clamped = Math.Clamp(deg, -180.0, 180.0);
            if (Math.Abs(clamped - clip.RotationDegrees) < 0.05) return;
            _session.Commands.Execute(new SetClipTransformCommand(clip.Id, clip.Scale, clip.OffsetX, clip.OffsetY, clamped, clip.Opacity, clip.FillFrame));
        }
    }

    [RelayCommand]
    private void ResetSelectedClipTransform()
    {
        if (SelectedClip is { } clip)
            ResetClipTransform(clip.Id);
    }

    public void ToggleClipFillFrame(Guid clipId)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null || IsTrackLocked(clip.TrackId)) return;
        bool nextFill = !clip.FillFrame;
        _session.Commands.Execute(new SetClipTransformCommand(clip.Id, clip.Scale, clip.OffsetX, clip.OffsetY, clip.RotationDegrees, clip.Opacity, nextFill));
        StatusMessage = nextFill ? "Clip set to Fill / Crop to frame" : "Clip set to Fit (letterbox)";
    }

    public void ResetClipTransform(Guid clipId)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null || IsTrackLocked(clip.TrackId)) return;
        _session.Commands.Execute(new SetClipTransformCommand(clip.Id, 1.0, 0.0, 0.0, 0.0, 1.0, false));
        StatusMessage = "Reset clip transform";
    }

    public bool HasSelectedRetimeableClip => SelectedClip is { } c
        && Document.Assets.FirstOrDefault(a => a.Id == c.AssetId)?.Kind != MediaKind.Image;

    public bool HasNonDefaultSelectedClipSpeed => SelectedClip is { } c
        && Math.Abs(c.EffectiveSpeed - 1.0) >= 1e-4;

    public decimal? SelectedClipSpeed
    {
        get => SelectedClip is { } c ? Math.Round((decimal)c.EffectiveSpeed, 3) : 1m;
        set
        {
            if (_updatingInspectorFromDocument || SelectedClip is not { } clip || value is null) return;
            SetClipSpeed(clip.Id, (double)value.Value);
        }
    }

    public string SelectedClipSpeedText => SelectedClip is { } c
        ? $"{c.EffectiveSpeed:0.##}×"
        : "1×";

    [RelayCommand]
    private void SetSelectedClipSpeedPreset(string? speedText)
    {
        if (SelectedClip is not { } clip) return;
        if (double.TryParse(speedText, NumberStyles.Float, CultureInfo.InvariantCulture, out double speed))
            SetClipSpeed(clip.Id, speed);
    }

    [RelayCommand]
    private void ResetSelectedClipSpeed()
    {
        if (SelectedClip is { } clip)
            SetClipSpeed(clip.Id, 1.0);
    }

    public void SetClipSpeed(Guid clipId, double speed)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null || IsTrackLocked(clip.TrackId)) return;
        var asset = Document.Assets.FirstOrDefault(a => a.Id == clip.AssetId);
        if (asset is null || asset.Kind == MediaKind.Image) return;

        double clamped = Math.Round(Math.Clamp(speed, Clip.MinSpeed, Clip.MaxSpeed), 4);
        if (Math.Abs(clamped - clip.EffectiveSpeed) < 1e-4) return;

        try
        {
            _session.Commands.Execute(new SetClipSpeedCommand(clip.Id, clamped, Ripple: IsRippleMode));
            var updated = Document.Clips.FirstOrDefault(c => c.Id == clip.Id);
            double actual = updated?.EffectiveSpeed ?? clamped;
            StatusMessage = Math.Abs(actual - 1.0) < 1e-4
                ? "Clip speed reset to 1×"
                : $"Clip speed set to {actual:0.##}× ({updated?.Length.ToTimecodeString(Document.Settings.Fps)})";
        }
        catch (InvalidOperationException ex)
        {
            ShowToast(ex.Message);
            NotifyInspectorChanged();
        }
    }

    public bool SelectedClipHasAudioControls => SelectedClip is { } c
        && Document.Assets.FirstOrDefault(a => a.Id == c.AssetId)?.Kind != MediaKind.Image;

    public bool HasSelectedClipFadeIn => SelectedClip is { } c && c.FadeIn > TimeCode.Zero;
    public bool HasSelectedClipFadeOut => SelectedClip is { } c && c.FadeOut > TimeCode.Zero;
    public string SelectedClipFadeInSecondsText => SelectedClip is { } c ? $"{c.FadeIn.Seconds:0.00} s" : "0.00 s";
    public string SelectedClipFadeOutSecondsText => SelectedClip is { } c ? $"{c.FadeOut.Seconds:0.00} s" : "0.00 s";

    public void SetClipFadeInSeconds(Guid clipId, double seconds)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null || IsTrackLocked(clip.TrackId)) return;
        var fps = Document.Settings.Fps;
        var raw = TimeCode.FromSeconds(Math.Max(0.0, seconds)).QuantizeToFrameGrid(fps);
        var clamped = TimeCode.Clamp(raw, TimeCode.Zero, clip.Length - clip.FadeOut);
        if (clamped == clip.FadeIn) return;
        _session.Commands.Execute(new SetClipPropsCommand(clip.Id, clip.Gain, clamped, clip.FadeOut, clip.MuteSourceAudio));
        StatusMessage = clamped > TimeCode.Zero ? $"Fade in set to {clamped.Seconds:0.00} s" : "Fade in cleared";
    }

    public void SetClipFadeOutSeconds(Guid clipId, double seconds)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null || IsTrackLocked(clip.TrackId)) return;
        var fps = Document.Settings.Fps;
        var raw = TimeCode.FromSeconds(Math.Max(0.0, seconds)).QuantizeToFrameGrid(fps);
        var clamped = TimeCode.Clamp(raw, TimeCode.Zero, clip.Length - clip.FadeIn);
        if (clamped == clip.FadeOut) return;
        _session.Commands.Execute(new SetClipPropsCommand(clip.Id, clip.Gain, clip.FadeIn, clamped, clip.MuteSourceAudio));
        StatusMessage = clamped > TimeCode.Zero ? $"Fade out set to {clamped.Seconds:0.00} s" : "Fade out cleared";
    }

    [RelayCommand]
    private void ApplySelectedClipFadeInPreset(string? secondsText)
    {
        if (SelectedClip is not { } clip) return;
        if (double.TryParse(secondsText, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            SetClipFadeInSeconds(clip.Id, sec);
    }

    [RelayCommand]
    private void ApplySelectedClipFadeOutPreset(string? secondsText)
    {
        if (SelectedClip is not { } clip) return;
        if (double.TryParse(secondsText, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            SetClipFadeOutSeconds(clip.Id, sec);
    }

    [RelayCommand]
    private void ToggleSelectedClipFadeIn()
    {
        if (SelectedClip is not { } clip) return;
        SetClipFadeInSeconds(clip.Id, clip.FadeIn > TimeCode.Zero ? 0.0 : 1.0);
    }

    [RelayCommand]
    private void ToggleSelectedClipFadeOut()
    {
        if (SelectedClip is not { } clip) return;
        SetClipFadeOutSeconds(clip.Id, clip.FadeOut > TimeCode.Zero ? 0.0 : 1.0);
    }

    public double SelectedClipGain
    {
        get => SelectedClip?.Gain ?? 1.0;
        set
        {
            if (_updatingInspectorFromDocument || SelectedClip is not { } clip) return;
            if (IsTrackLocked(clip.TrackId)) return;
            double clamped = Math.Clamp(value, 0.0, 4.0);
            if (Math.Abs(clamped - clip.Gain) < 0.001) return;

            var cmd = new SetClipPropsCommand(clip.Id, clamped, clip.FadeIn, clip.FadeOut, clip.MuteSourceAudio);
            if (_gainDragActive && _session.Commands.IsInTransaction)
                _session.PreviewInTransaction(cmd);
            else
                _session.Commands.Execute(cmd);
        }
    }

    public decimal? SelectedClipFadeInFrames
    {
        get => SelectedClip is { } c ? c.FadeIn.TotalFrames(Document.Settings.Fps) : 0m;
        set
        {
            if (_updatingInspectorFromDocument || SelectedClip is not { } clip || value is null) return;
            if (IsTrackLocked(clip.TrackId)) return;
            long frames = Math.Max(0, (long)Math.Round(value.Value));
            var fadeIn = TimeCode.FromFrames(frames, Document.Settings.Fps);
            if (fadeIn == clip.FadeIn) return;
            _session.Commands.Execute(new SetClipPropsCommand(clip.Id, clip.Gain, fadeIn, clip.FadeOut, clip.MuteSourceAudio));
        }
    }

    public decimal? SelectedClipFadeOutFrames
    {
        get => SelectedClip is { } c ? c.FadeOut.TotalFrames(Document.Settings.Fps) : 0m;
        set
        {
            if (_updatingInspectorFromDocument || SelectedClip is not { } clip || value is null) return;
            if (IsTrackLocked(clip.TrackId)) return;
            long frames = Math.Max(0, (long)Math.Round(value.Value));
            var fadeOut = TimeCode.FromFrames(frames, Document.Settings.Fps);
            if (fadeOut == clip.FadeOut) return;
            _session.Commands.Execute(new SetClipPropsCommand(clip.Id, clip.Gain, clip.FadeIn, fadeOut, clip.MuteSourceAudio));
        }
    }

    public bool SelectedClipMuteSourceAudio
    {
        get => SelectedClip?.MuteSourceAudio ?? false;
        set
        {
            if (_updatingInspectorFromDocument || SelectedClip is not { } clip) return;
            if (IsTrackLocked(clip.TrackId)) return;
            if (value == clip.MuteSourceAudio) return;
            _session.Commands.Execute(new SetClipPropsCommand(clip.Id, clip.Gain, clip.FadeIn, clip.FadeOut, value));
        }
    }

    public bool CanDetachSelectedClipAudio
    {
        get
        {
            if (SelectedClip is not { } clip) return false;
            if (clip.MuteSourceAudio || IsTrackLocked(clip.TrackId)) return false;
            var asset = Document.Assets.FirstOrDefault(a => a.Id == clip.AssetId);
            var track = Document.Tracks.FirstOrDefault(t => t.Id == clip.TrackId);
            return asset is not null && asset.Kind == MediaKind.Video && asset.HasAudio &&
                   track?.Kind == TrackKind.Video &&
                   Document.Tracks.Any(t => t.Kind == TrackKind.Audio);
        }
    }

    private static readonly TransitionType[] VideoTransitionTypes =
    [
        TransitionType.CrossFade,
        TransitionType.DipToBlack,
        TransitionType.DipToWhite,
        TransitionType.WipeLeft,
        TransitionType.WipeRight,
        TransitionType.WipeUp,
        TransitionType.WipeDown
    ];

    private static readonly TransitionType[] AudioTransitionTypes =
    [
        TransitionType.CrossFade
    ];

    public IReadOnlyList<TransitionEasing> AvailableTransitionEasings { get; } =
    [
        TransitionEasing.Linear,
        TransitionEasing.Smoothstep
    ];

    public IReadOnlyList<TransitionType> AvailableTransitionTypes
    {
        get
        {
            if (SelectedTransition is { } tr)
            {
                var track = Document.Tracks.FirstOrDefault(t => t.Id == tr.TrackId);
                if (track?.Kind == TrackKind.Audio)
                    return AudioTransitionTypes;
            }
            return VideoTransitionTypes;
        }
    }

    public TransitionType SelectedTransitionType
    {
        get => SelectedTransition?.Type ?? TransitionType.CrossFade;
        set
        {
            if (_updatingInspectorFromDocument || SelectedTransition is not { } tr) return;
            if (IsTrackLocked(tr.TrackId) || value == tr.Type) return;
            try
            {
                _session.Commands.Execute(new SetTransitionCommand(tr.Id, value, tr.Duration, tr.Easing));
                StatusMessage = $"Transition set to {value}";
            }
            catch (InvalidOperationException ex)
            {
                ShowToast(ex.Message);
                NotifyInspectorChanged();
            }
        }
    }

    public TransitionEasing SelectedTransitionEasing
    {
        get => SelectedTransition?.Easing ?? TransitionEasing.Linear;
        set
        {
            if (_updatingInspectorFromDocument || SelectedTransition is not { } tr) return;
            if (IsTrackLocked(tr.TrackId) || value == tr.Easing) return;
            try
            {
                _session.Commands.Execute(new SetTransitionCommand(tr.Id, tr.Type, tr.Duration, value));
                StatusMessage = $"Transition easing: {value}";
            }
            catch (InvalidOperationException ex)
            {
                ShowToast(ex.Message);
                NotifyInspectorChanged();
            }
        }
    }

    public decimal? SelectedTransitionDurationFrames
    {
        get => SelectedTransition is { } tr ? tr.Duration.TotalFrames(Document.Settings.Fps) : 15m;
        set
        {
            if (_updatingInspectorFromDocument || SelectedTransition is not { } tr || value is null) return;
            if (IsTrackLocked(tr.TrackId)) return;
            long frames = Math.Max(1, (long)Math.Round(value.Value));
            var dur = TimeCode.FromFrames(frames, Document.Settings.Fps);
            if (dur == tr.Duration) return;
            try
            {
                var track = Document.Tracks.FirstOrDefault(t => t.Id == tr.TrackId);
                var left = Document.Clips.FirstOrDefault(c => c.Id == tr.LeftClipId);
                var right = Document.Clips.FirstOrDefault(c => c.Id == tr.RightClipId);
                var cmd = (track is not null && left is not null && right is not null)
                    ? TransitionHandles.BuildSetTransitionWithAutoHandles(Document, track, left, right, tr.Id, tr.Type, dur, tr.Easing)
                    : new SetTransitionCommand(tr.Id, tr.Type, dur, tr.Easing);

                _session.Commands.Execute(cmd);
                StatusMessage = $"Transition duration: {frames} frames";
            }
            catch (InvalidOperationException ex)
            {
                ShowToast(ex.Message);
                NotifyInspectorChanged();
            }
        }
    }

    public string SelectedTransitionCutText
    {
        get
        {
            if (SelectedTransition is not { } tr) return string.Empty;
            var track = Document.Tracks.FirstOrDefault(t => t.Id == tr.TrackId);
            var left = Document.Clips.FirstOrDefault(c => c.Id == tr.LeftClipId);
            string tc = left is not null ? left.TrackEnd.ToTimecodeString(Document.Settings.Fps) : "00:00:00:00";
            return track is not null ? $"{track.Name} • Cut @ {tc}" : $"Cut @ {tc}";
        }
    }

    public string SelectedTransitionMaxFramesText
    {
        get
        {
            if (SelectedTransition is not { } tr) return string.Empty;
            var left = Document.Clips.FirstOrDefault(c => c.Id == tr.LeftClipId);
            var right = Document.Clips.FirstOrDefault(c => c.Id == tr.RightClipId);
            if (left is null || right is null) return string.Empty;
            long handleFrames = TransitionHandles.ComputeMaxFrames(Document, left, right);
            long maxFrames = TransitionHandles.ComputeMaxAutoHandleFrames(Document, left, right);
            return maxFrames > handleFrames
                ? $"Max {maxFrames} frames ({handleFrames}f handles)"
                : $"Max {handleFrames} frames (by handles)";
        }
    }

    private void NotifyInspectorChanged()
    {
        _updatingInspectorFromDocument = true;
        try
        {
            OnPropertyChanged(nameof(SelectedClip));
            OnPropertyChanged(nameof(SelectedTransition));
            OnPropertyChanged(nameof(HasSelectedClip));
            OnPropertyChanged(nameof(HasSelectedTransition));
            OnPropertyChanged(nameof(HasSelectedTimelineItem));
            OnPropertyChanged(nameof(IsProjectInspectorVisible));
            OnPropertyChanged(nameof(SelectedClipName));
            OnPropertyChanged(nameof(SelectedClipTrackName));
            OnPropertyChanged(nameof(SelectedClipSourceInText));
            OnPropertyChanged(nameof(SelectedClipSourceOutText));
            OnPropertyChanged(nameof(SelectedClipTrackStartText));
            OnPropertyChanged(nameof(SelectedClipDurationText));
            OnPropertyChanged(nameof(SelectedClipAdjacentTransitionText));
            OnPropertyChanged(nameof(SelectedClipGain));
            OnPropertyChanged(nameof(SelectedClipFadeInFrames));
            OnPropertyChanged(nameof(SelectedClipFadeOutFrames));
            OnPropertyChanged(nameof(SelectedClipFadeInSecondsText));
            OnPropertyChanged(nameof(SelectedClipFadeOutSecondsText));
            OnPropertyChanged(nameof(HasSelectedClipFadeIn));
            OnPropertyChanged(nameof(HasSelectedClipFadeOut));
            OnPropertyChanged(nameof(SelectedClipHasAudioControls));
            OnPropertyChanged(nameof(HasSelectedRetimeableClip));
            OnPropertyChanged(nameof(HasNonDefaultSelectedClipSpeed));
            OnPropertyChanged(nameof(SelectedClipSpeed));
            OnPropertyChanged(nameof(SelectedClipSpeedText));
            OnPropertyChanged(nameof(HasSelectedVideoClip));
            OnPropertyChanged(nameof(HasNonDefaultSelectedClipTransform));
            OnPropertyChanged(nameof(IsSelectedClipFitMode));
            OnPropertyChanged(nameof(IsSelectedClipFillMode));
            OnPropertyChanged(nameof(TransformOffsetXRange));
            OnPropertyChanged(nameof(TransformOffsetXRangeNeg));
            OnPropertyChanged(nameof(TransformOffsetYRange));
            OnPropertyChanged(nameof(TransformOffsetYRangeNeg));
            OnPropertyChanged(nameof(SelectedClipScalePercent));
            OnPropertyChanged(nameof(SelectedClipScaleText));
            OnPropertyChanged(nameof(SelectedClipOffsetX));
            OnPropertyChanged(nameof(SelectedClipOffsetY));
            OnPropertyChanged(nameof(SelectedClipRotationDegrees));
            OnPropertyChanged(nameof(SelectedClipOpacityPercent));
            OnPropertyChanged(nameof(SelectedClipMuteSourceAudio));
            OnPropertyChanged(nameof(CanDetachSelectedClipAudio));
            OnPropertyChanged(nameof(CanNormalizeSelectedClipAudio));
            OnPropertyChanged(nameof(AvailableTransitionTypes));
            OnPropertyChanged(nameof(SelectedTransitionType));
            OnPropertyChanged(nameof(SelectedTransitionEasing));
            OnPropertyChanged(nameof(SelectedTransitionDurationFrames));
            OnPropertyChanged(nameof(SelectedTransitionCutText));
            OnPropertyChanged(nameof(SelectedTransitionMaxFramesText));
        }
        finally
        {
            _updatingInspectorFromDocument = false;
        }
    }

    public void BeginClipGainDrag()
    {
        if (SelectedClip is not { } clip || IsTrackLocked(clip.TrackId)) return;
        if (_session.Commands.IsInTransaction) return;
        _gainDragActive = true;
        _session.BeginTransaction("Adjust clip gain");
    }

    public void CommitClipGainDrag()
    {
        if (!_gainDragActive) return;
        _gainDragActive = false;
        if (_session.Commands.IsInTransaction)
            _session.CommitTransaction();
    }

    public void BeginClipTransformDrag()
    {
        if (SelectedClip is not { } clip || IsTrackLocked(clip.TrackId)) return;
        if (_session.Commands.IsInTransaction) return;
        _transformDragActive = true;
        _session.BeginTransaction("Adjust clip transform");
    }

    public void CommitClipTransformDrag()
    {
        if (!_transformDragActive) return;
        _transformDragActive = false;
        if (_session.Commands.IsInTransaction)
            _session.CommitTransaction();
    }

    public void PreviewClipTransformFromOverlay(
        Guid clipId,
        double scale,
        double offsetX,
        double offsetY,
        double rotationDegrees)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null || IsTrackLocked(clip.TrackId)) return;
        var cmd = new SetClipTransformCommand(
            clip.Id,
            scale,
            offsetX,
            offsetY,
            rotationDegrees,
            clip.Opacity,
            clip.FillFrame);
        if (_transformDragActive && _session.Commands.IsInTransaction)
            _session.PreviewInTransaction(cmd);
        else
            _session.Commands.Execute(cmd);
    }

    public void BeginTrackResize(Guid trackId)
    {
        if (_session.Commands.IsInTransaction) return;
        _resizingTrackId = trackId;
        _session.BeginTransaction("Resize track");
    }

    public void PreviewTrackHeight(Guid trackId, int heightPx)
    {
        if (_resizingTrackId != trackId || !_session.Commands.IsInTransaction) return;
        var track = Document.Tracks.FirstOrDefault(t => t.Id == trackId);
        if (track is null) return;
        int clamped = Math.Clamp(heightPx, 40, 180);
        _session.PreviewInTransaction(new SetTrackPropsCommand(track.Id, track.Gain, track.Muted, track.Locked, clamped));
        var header = TrackHeaders.FirstOrDefault(h => h.TrackId == trackId);
        if (header is not null)
            header.HeightPx = clamped;
    }

    public void CommitTrackResize()
    {
        if (_resizingTrackId is null) return;
        _resizingTrackId = null;
        if (_session.Commands.IsInTransaction)
            _session.CommitTransaction();
    }

    // ITimelineEditHost implementation
    void ITimelineEditHost.BeginTransaction(string title) => _session.BeginTransaction(title);
    void ITimelineEditHost.PreviewMoveClip(Guid clipId, Guid targetTrackId, TimeCode newTrackStart, bool ripple) =>
        _session.PreviewInTransaction(new MoveClipCommand(clipId, targetTrackId, newTrackStart, ripple));
    void ITimelineEditHost.PreviewTrimClip(Guid clipId, bool trimLeftEdge, TimeCode delta, bool ripple) =>
        _session.PreviewInTransaction(new TrimClipCommand(clipId, trimLeftEdge, delta, ripple));
    void ITimelineEditHost.PreviewSetClipFades(Guid clipId, TimeCode fadeIn, TimeCode fadeOut)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null) return;
        _session.PreviewInTransaction(new SetClipPropsCommand(clipId, clip.Gain, fadeIn, fadeOut, clip.MuteSourceAudio));
    }
    void ITimelineEditHost.PreviewSetTransition(Guid transitionId, TransitionType type, TimeCode duration)
    {
        var baseDoc = _session.TransactionBaseDocument ?? Document;
        var tr = baseDoc.Transitions.FirstOrDefault(t => t.Id == transitionId);
        if (tr is null)
        {
            _session.PreviewInTransaction(new SetTransitionCommand(transitionId, type, duration));
            return;
        }

        var track = baseDoc.Tracks.FirstOrDefault(t => t.Id == tr.TrackId);
        var left = baseDoc.Clips.FirstOrDefault(c => c.Id == tr.LeftClipId);
        var right = baseDoc.Clips.FirstOrDefault(c => c.Id == tr.RightClipId);
        var cmd = (track is not null && left is not null && right is not null)
            ? TransitionHandles.BuildSetTransitionWithAutoHandles(baseDoc, track, left, right, tr.Id, type, duration, tr.Easing)
            : new SetTransitionCommand(tr.Id, type, duration, tr.Easing);
        _session.PreviewInTransaction(cmd);
    }
    bool ITimelineEditHost.TryAddTransitionOnCut(Guid leftClipId, Guid rightClipId, TransitionType type) =>
        TryAddOrSwitchTransitionOnCut(leftClipId, rightClipId, type);
    void ITimelineEditHost.NotifyStatusHint(string message) => StatusMessage = message;
    void ITimelineEditHost.CommitTransaction() => _session.CommitTransaction();
    void ITimelineEditHost.CancelTransaction() => _session.CancelTransaction();

    private bool IsTrackLocked(Guid trackId) =>
        Document.Tracks.FirstOrDefault(t => t.Id == trackId)?.Locked ?? false;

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

    public double MaxTimelineVerticalOffset
    {
        get
        {
            double totalH = 0;
            foreach (var t in Document.Tracks)
                totalH += t.HeightPx;
            return Math.Max(0.0, totalH - Math.Max(0.0, TimelineViewportHeight - TimelineControl.RulerHeight));
        }
    }

    public bool CanScrollTracksVertically => MaxTimelineVerticalOffset > 0.5;

    partial void OnTimelineViewportHeightChanged(double value)
    {
        if (TimelineVerticalOffset > MaxTimelineVerticalOffset)
            TimelineVerticalOffset = MaxTimelineVerticalOffset;
        OnPropertyChanged(nameof(MaxTimelineVerticalOffset));
        OnPropertyChanged(nameof(CanScrollTracksVertically));
    }

    private void RebuildTrackHeaders()
    {
        TrackHeaders.Clear();
        int videoCount = Document.Tracks.Count(t => t.Kind == TrackKind.Video);
        int audioCount = Document.Tracks.Count(t => t.Kind == TrackKind.Audio);

        foreach (var track in Document.Tracks)
        {
            bool canRemove = track.Kind == TrackKind.Video ? videoCount > 1 : audioCount > 1;
            TrackHeaders.Add(new TrackHeaderViewModel(
                track,
                canRemove,
                t => _session.Commands.Execute(new SetTrackPropsCommand(t.Id, t.Gain, !t.Muted, t.Locked, t.HeightPx)),
                t => _session.Commands.Execute(new SetTrackPropsCommand(t.Id, t.Gain, t.Muted, !t.Locked, t.HeightPx)),
                RemoveTrack));
        }

        if (TimelineVerticalOffset > MaxTimelineVerticalOffset)
            TimelineVerticalOffset = MaxTimelineVerticalOffset;
        OnPropertyChanged(nameof(MaxTimelineVerticalOffset));
        OnPropertyChanged(nameof(CanScrollTracksVertically));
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

        var useCounts = new Dictionary<Guid, int>();
        foreach (var c in Document.Clips)
        {
            useCounts[c.AssetId] = useCounts.GetValueOrDefault(c.AssetId) + 1;
        }

        MediaBinItems.Clear();
        foreach (var asset in query)
        {
            string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
            _cacheBytesById.TryGetValue(cacheId, out long cachedBytes);
            if (FilterCachedOnly && cachedBytes <= 0)
                continue;

            _thumbCache.TryGetValue(cacheId, out var bmp);
            if (bmp is null && asset.Kind != MediaKind.Audio)
            {
                TryQueueThumbBitmapLoad(cacheId);
            }
            useCounts.TryGetValue(asset.Id, out int useCount);
            bool proxyActive = _mediaService.IsVideoProxyActive(asset.Id);
            _audioCachePresentById.TryGetValue(cacheId, out bool hasAudioCache);
            MediaBinItems.Add(new MediaBinItemViewModel(asset, fps, bmp, useCount, IsBinDetailsView, cachedBytes, proxyActive, hasAudioCache));
        }

        // Also surface probing/quarantined items without polluting TimelineDocument
        if (!FilterCachedOnly)
        {
            foreach (var pending in _mediaService.PendingImports)
            {
                if (!string.IsNullOrWhiteSpace(BinSearchText) &&
                    !Path.GetFileName(pending.OriginalPath).Contains(BinSearchText.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                MediaBinItems.Add(new MediaBinItemViewModel(pending, IsBinDetailsView));
            }
        }

        OnPropertyChanged(nameof(HasBinItems));
        OnPropertyChanged(nameof(IsBinEmpty));
        OnPropertyChanged(nameof(ShowMediaBinList));
        OnPropertyChanged(nameof(ShowBinEmptyState));
        OnPropertyChanged(nameof(BinEmptyTitle));
        OnPropertyChanged(nameof(BinEmptySubtitle));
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

    public void RefreshCacheUsageAsync()
    {
        var docSnapshot = Document;
        _ = Task.Run(() =>
        {
            var entries = _mediaService.CacheManager.EnumerateCachedAssets(docSnapshot);
            long bytes = 0;
            var liveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool binSizesChanged = false;

            foreach (var entry in entries)
            {
                bytes += entry.TotalBytes;
                liveIds.Add(entry.CacheId);
                if (!_audioCachePresentById.TryGetValue(entry.CacheId, out bool prevAud) || prevAud != entry.HasAudioCache)
                {
                    _audioCachePresentById[entry.CacheId] = entry.HasAudioCache;
                    binSizesChanged = true;
                }
                if (!_cacheBytesById.TryGetValue(entry.CacheId, out long prev) || prev != entry.TotalBytes)
                {
                    _cacheBytesById[entry.CacheId] = entry.TotalBytes;
                    binSizesChanged = true;
                }
            }

            foreach (var existingKey in _cacheBytesById.Keys.ToArray())
            {
                if (!liveIds.Contains(existingKey) && _cacheBytesById.TryRemove(existingKey, out long oldVal) && oldVal > 0)
                    binSizesChanged = true;
            }
            foreach (var audKey in _audioCachePresentById.Keys.ToArray())
            {
                if (!liveIds.Contains(audKey) && _audioCachePresentById.TryRemove(audKey, out bool hadAud) && hadAud)
                    binSizesChanged = true;
            }

            string text = FormatBytes(bytes);
            Dispatcher.UIThread.Post(() =>
            {
                _lastCachedEntries = entries;
                CacheUsageText = text;
                RebuildCachedMediaItemsView();
                if (binSizesChanged)
                    RefreshMediaBin();
            });
        });
    }

    private void RebuildCachedMediaItemsView()
    {
        var entries = _lastCachedEntries;
        string term = BinSearchText?.Trim() ?? string.Empty;
        var docAssetsById = Document.Assets.ToDictionary(a => a.Id);

        CachedMediaItems.Clear();
        foreach (var entry in entries)
        {
            if (!string.IsNullOrEmpty(term) &&
                !entry.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                (entry.OriginalPath is null || !entry.OriginalPath.Contains(term, StringComparison.OrdinalIgnoreCase)) &&
                !entry.CacheId.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            MediaAsset? asset = entry.ProjectAssetId.HasValue && docAssetsById.TryGetValue(entry.ProjectAssetId.Value, out var a)
                ? a
                : null;
            CachedMediaItems.Add(new CachedBinItemViewModel(
                entry,
                asset?.Kind,
                asset?.Fingerprint,
                FormatBytes(entry.TotalBytes)));
        }

        OnPropertyChanged(nameof(HasCachedItems));
        OnPropertyChanged(nameof(ShowCacheList));
        OnPropertyChanged(nameof(ShowCacheEmptyState));
        OnPropertyChanged(nameof(CachedTabHeaderCount));
        OnPropertyChanged(nameof(HasUnusedCachedItems));
    }

    public void ImportFiles(IEnumerable<string> paths)
    {
        var list = paths.Where(File.Exists).ToList();
        if (list.Count == 0) return;

        _mediaService.ImportFiles(list, _session, directModeOverride: IsDirectMode, autoExtractAudioOverride: AutoExtractAudio);
        StatusMessage = IsDirectMode
            ? $"Importing {list.Count} file(s) in Direct mode..."
            : $"Importing {list.Count} file(s)...";
        ShowToast($"Queued {list.Count} media file(s)");
    }

    public void TranscodeMediaBinItem(MediaBinItemViewModel item)
    {
        var asset = Document.Assets.FirstOrDefault(a => a.Id == item.AssetId);
        if (asset is null) return;
        if (asset.Kind != MediaKind.Video) return;

        if (_mediaService.QueueVideoProxyForAsset(asset, _session))
        {
            RefreshMediaBin();
            StatusMessage = $"Queued video proxy transcode for {item.FileName}";
            ShowToast($"Transcoding '{item.FileName}' in background");
        }
        else
        {
            ShowToast($"Proxy already ready or transcoding for '{item.FileName}'");
        }
    }

    public void ExtractAudioMediaBinItem(MediaBinItemViewModel item)
    {
        var asset = Document.Assets.FirstOrDefault(a => a.Id == item.AssetId);
        if (asset is null) return;
        if (!asset.HasAudio || asset.Kind == MediaKind.Image) return;

        if (_mediaService.QueueAudioExtractForAsset(asset, _session))
        {
            StatusMessage = $"Extracting audio & waveform for {item.FileName}...";
            ShowToast($"Extracting audio cache for '{item.FileName}'");
        }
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
            ? Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Audio && !t.Locked)
                ?? Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Audio)
            : Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Video && !t.Locked)
                ?? Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Video);
        if (preferredTrack is null) return;

        InsertAssetAt(assetId, preferredTrack.Id, Playhead);
    }

    public void AddCachedItemToTimeline(CachedBinItemViewModel item, Guid? targetTrackId = null, TimeCode? dropTime = null)
    {
        if (item.ProjectAssetId is { } assetId && Document.Assets.Any(a => a.Id == assetId))
        {
            if (targetTrackId.HasValue && dropTime.HasValue)
                InsertAssetAt(assetId, targetTrackId.Value, dropTime.Value);
            else
                InsertAssetAtPlayhead(assetId);
            return;
        }

        if (string.IsNullOrWhiteSpace(item.OriginalPath))
        {
            ShowToast("Legacy cache has no recorded source path — import the video file normally");
            return;
        }

        ImportPathAndInsertAt(item.OriginalPath, targetTrackId, dropTime);
    }

    public void ImportPathAndInsertAt(string path, Guid? targetTrackId = null, TimeCode? dropTime = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string fullPath = Path.GetFullPath(path);

        var existing = Document.Assets.FirstOrDefault(a =>
            string.Equals(a.OriginalPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (targetTrackId.HasValue && dropTime.HasValue)
                InsertAssetAt(existing.Id, targetTrackId.Value, dropTime.Value);
            else
                InsertAssetAtPlayhead(existing.Id);
            return;
        }

        if (!File.Exists(fullPath))
        {
            ShowToast($"Original file not found: {Path.GetFileName(fullPath)}");
            return;
        }

        if (!_pendingAutoInserts.TryGetValue(fullPath, out var requests))
        {
            requests = new List<(Guid?, TimeCode?)>(1);
            _pendingAutoInserts[fullPath] = requests;
        }
        requests.Add((targetTrackId, dropTime));

        foreach (var q in _mediaService.PendingImports.Where(p =>
                     p.State == AssetState.Quarantined &&
                     string.Equals(p.OriginalPath, fullPath, StringComparison.OrdinalIgnoreCase)))
        {
            _mediaService.DismissPendingImport(q.Id);
        }

        bool alreadyProbing = _mediaService.PendingImports.Any(p =>
            p.State != AssetState.Quarantined &&
            string.Equals(p.OriginalPath, fullPath, StringComparison.OrdinalIgnoreCase));

        if (!alreadyProbing)
        {
            _mediaService.ImportFiles([fullPath], _session);
            StatusMessage = $"Adding cached media {Path.GetFileName(fullPath)}...";
        }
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
        if (track is not null && track.Locked)
        {
            bool wrongKind = (asset.Kind == MediaKind.Audio && track.Kind != TrackKind.Audio) ||
                             (asset.Kind is MediaKind.Video or MediaKind.Image && track.Kind != TrackKind.Video);
            if (!wrongKind)
            {
                ShowToast($"Track '{track.Name}' is locked");
                return;
            }
        }

        if (asset.Kind == MediaKind.Audio && (track is null || track.Kind != TrackKind.Audio))
        {
            // Audio dropped on a video track auto-routes to an unlocked audio track (per 05-timeline-ui)
            track = Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Audio && !t.Locked)
                ?? Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Audio);
        }
        else if (asset.Kind is MediaKind.Video or MediaKind.Image && (track is null || track.Kind != TrackKind.Video))
        {
            track = Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Video && !t.Locked)
                ?? Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Video);
        }

        if (track is null) return;
        if (track.Locked)
        {
            ShowToast($"Track '{track.Name}' is locked");
            return;
        }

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

    public bool RemoveMediaBinItem(MediaBinItemViewModel item, bool removeFromTimelineToo = false)
    {
        if (_session.Commands.IsInTransaction) return false;

        var asset = Document.Assets.FirstOrDefault(a => a.Id == item.AssetId);
        if (asset is null)
        {
            _mediaService.DismissPendingImport(item.AssetId);
            RefreshMediaBin();
            StatusMessage = $"Removed {item.FileName} from Media Bin";
            return true;
        }

        var usingClips = Document.Clips.Where(c => c.AssetId == item.AssetId).ToList();
        if (usingClips.Count > 0)
        {
            if (!removeFromTimelineToo)
            {
                ShowToast($"'{item.FileName}' is used in {usingClips.Count} timeline clip(s) — right-click → Remove from Bin & Timeline");
                return false;
            }

            if (usingClips.Any(c => IsTrackLocked(c.TrackId)))
            {
                ShowToast("Unlock track(s) using this clip before removing");
                return false;
            }

            var cmds = new List<ITimelineCommand>(usingClips.Count + 1);
            foreach (var c in usingClips)
                cmds.Add(new DeleteClipCommand(c.Id, Ripple: false));
            cmds.Add(new RemoveAssetCommand(item.AssetId));

            _session.Commands.Execute(new CompositeCommand($"Remove {item.FileName} from bin & timeline", [.. cmds]));
            RefreshRelinkBanner();
            StatusMessage = $"Removed {item.FileName} and {usingClips.Count} timeline clip(s)";
            return true;
        }

        _session.Commands.Execute(new RemoveAssetCommand(item.AssetId));
        RefreshRelinkBanner();
        StatusMessage = $"Removed {item.FileName} from Media Bin";
        return true;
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
        HasUnsavedClosePrompt = false;
        string name = Path.GetFileName(_session.ProjectPath ?? "project.nvp");
        StatusMessage = $"Saved {name}";
        ShowToast($"Saved {name}");
    }

    public void SaveToPath(string path)
    {
        _session.SaveProject(path);
        HasUnsavedClosePrompt = false;
        string name = Path.GetFileName(path);
        StatusMessage = $"Saved {name}";
        ShowToast($"Saved {name}");
    }

    public bool HasSavedPath => !string.IsNullOrWhiteSpace(_session.ProjectPath);
    public bool IsDirty => _session.IsDirty;

    [RelayCommand]
    private void DismissUnsavedClosePrompt() => HasUnsavedClosePrompt = false;

    public void OpenFromPath(string path)
    {
        var result = _session.OpenProject(path);
        HasUnsavedClosePrompt = false;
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
        int num = 1;
        while (Document.Tracks.Any(t => t.Kind == TrackKind.Video && t.Name.Equals($"V{num}", StringComparison.OrdinalIgnoreCase)))
            num++;
        var track = new Track(Guid.NewGuid(), TrackKind.Video, $"V{num}", 1.0, false, false, 72);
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
        int num = 1;
        while (Document.Tracks.Any(t => t.Kind == TrackKind.Audio && t.Name.Equals($"A{num}", StringComparison.OrdinalIgnoreCase)))
            num++;
        var track = new Track(Guid.NewGuid(), TrackKind.Audio, $"A{num}", 1.0, false, false, 56);
        _session.Commands.Execute(new AddTrackCommand(track));
    }

    private void RemoveTrack(Track track)
    {
        if (Document.Tracks.Count(t => t.Kind == track.Kind) <= 1)
        {
            ShowToast($"At least one {track.Kind.ToString().ToLowerInvariant()} track is required");
            return;
        }
        _session.Commands.Execute(new RemoveTrackCommand(track.Id));
        StatusMessage = $"Removed track {track.Name}";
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
                RefreshCacheUsageAsync();
                ShowToast(report.DeletedFolders > 0
                    ? $"Cleaned {report.DeletedFolders} cache(s), reclaimed {FormatBytes(report.ReclaimedBytes)}"
                    : "No unused caches to clean");
            });
        });
    }

    public void ClearCacheById(string cacheId, Guid? projectAssetId = null, string? originalPath = null)
    {
        if (string.IsNullOrWhiteSpace(cacheId)) return;

        var asset = projectAssetId.HasValue
            ? Document.Assets.FirstOrDefault(a => a.Id == projectAssetId.Value)
            : Document.Assets.FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a.Fingerprint) &&
                string.Equals(AssetFingerprint.GetCacheId(a.Fingerprint), cacheId, StringComparison.OrdinalIgnoreCase));

        if (_playback?.State == PlaybackState.Playing)
        {
            _playback.Pause();
            IsPlaying = false;
        }

        if (asset is not null)
        {
            TimelineMediaCache.InvalidateAsset(asset.Fingerprint);
            _releaseAssetHandles?.Invoke(asset.Id, asset.Fingerprint, asset.OriginalPath);
        }
        else
        {
            _releaseAssetHandles?.Invoke(projectAssetId ?? Guid.Empty, null, originalPath);
        }

        _thumbCache.TryRemove(cacheId, out _);

        foreach (var cachedItem in CachedMediaItems.Where(c => string.Equals(c.CacheId, cacheId, StringComparison.OrdinalIgnoreCase)))
            cachedItem.IsClearing = true;

        _ = Task.Run(() =>
        {
            bool deleted = _mediaService.CacheManager.DeleteAssetCache(cacheId, out long reclaimedBytes);
            Dispatcher.UIThread.Post(() =>
            {
                if (deleted)
                {
                    _cacheBytesById.TryRemove(cacheId, out _);
                    _audioCachePresentById.TryRemove(cacheId, out _);
                    if (asset is not null && asset.State == AssetState.ReadyWithProxy)
                    {
                        _session.UpdateAssetRuntime(asset.Id, a => a with
                        {
                            State = AssetState.Ready,
                            ProxyProgressPercent = 0
                        });
                    }
                }

                _playback?.NotifySnapshotChanged();
                if (_playback?.State == PlaybackState.Paused)
                    _playback.Seek(Playhead);

                RefreshMediaBin();
                RefreshCacheUsageAsync();
                ShowToast(deleted
                    ? $"Cleared cache ({FormatBytes(reclaimedBytes)})"
                    : "Could not clear all cache files (some files are still in use)");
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
    private void SplitAtPlayhead()
    {
        if (_session.Commands.IsInTransaction) return;
        var fps = Document.Settings.Fps;
        var splitTime = Playhead.QuantizeToFrameGrid(fps);

        List<Clip> targets = new();
        if (SelectedClip is { } sel && !IsTrackLocked(sel.TrackId) &&
            splitTime > sel.TrackStart && splitTime < sel.TrackEnd)
        {
            targets.Add(sel);
        }
        else
        {
            foreach (var c in Document.Clips)
            {
                if (!IsTrackLocked(c.TrackId) && splitTime > c.TrackStart && splitTime < c.TrackEnd)
                    targets.Add(c);
            }
        }

        if (targets.Count == 0)
        {
            ShowToast("Place playhead inside an unlocked clip to split");
            return;
        }

        if (targets.Count == 1)
        {
            var rightId = Guid.NewGuid();
            _session.Commands.Execute(new SplitClipCommand(targets[0].Id, splitTime, rightId));
            SelectedClipId = rightId;
            StatusMessage = "Split clip";
            return;
        }

        _session.BeginTransaction("Split at playhead");
        try
        {
            Guid? lastRight = null;
            foreach (var c in targets)
            {
                var rightId = Guid.NewGuid();
                _session.Commands.Execute(new SplitClipCommand(c.Id, splitTime, rightId));
                lastRight = rightId;
            }
            _session.CommitTransaction();
            if (SelectedClipId.HasValue && lastRight.HasValue)
                SelectedClipId = lastRight;
            StatusMessage = $"Split {targets.Count} clips";
        }
        catch
        {
            _session.CancelTransaction();
            throw;
        }
    }

    public bool CanSplitClip(Guid clipId)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null || IsTrackLocked(clip.TrackId)) return false;
        var splitTime = Playhead.QuantizeToFrameGrid(Document.Settings.Fps);
        return splitTime > clip.TrackStart && splitTime < clip.TrackEnd;
    }

    public void SplitClipById(Guid clipId)
    {
        if (!CanSplitClip(clipId) || _session.Commands.IsInTransaction) return;
        var splitTime = Playhead.QuantizeToFrameGrid(Document.Settings.Fps);
        var rightId = Guid.NewGuid();
        _session.Commands.Execute(new SplitClipCommand(clipId, splitTime, rightId));
        SelectedClipId = rightId;
        StatusMessage = "Split clip";
    }

    [RelayCommand]
    private void DeleteSelectedClip() => DeleteSelectedWithShift(shiftHeld: false);

    [RelayCommand]
    private void RippleDeleteSelectedClip()
    {
        if (SelectedClip is { } clip)
            DeleteClipById(clip.Id, ripple: true);
    }

    public void DeleteSelectedWithShift(bool shiftHeld)
    {
        if (SelectedTransition is { } tr)
        {
            RemoveTransitionById(tr.Id);
            return;
        }
        if (SelectedClip is not { } clip) return;
        DeleteClipById(clip.Id, IsRippleMode ^ shiftHeld);
    }

    [RelayCommand]
    private void RemoveSelectedTransition()
    {
        if (SelectedTransition is { } tr)
            RemoveTransitionById(tr.Id);
    }

    public bool TryAddOrSwitchTransitionOnCut(Guid leftClipId, Guid rightClipId, TransitionType type)
    {
        if (_session.Commands.IsInTransaction) return false;
        var left = Document.Clips.FirstOrDefault(c => c.Id == leftClipId);
        var right = Document.Clips.FirstOrDefault(c => c.Id == rightClipId);
        if (left is null || right is null) return false;

        var track = Document.Tracks.FirstOrDefault(t => t.Id == left.TrackId);
        if (track is null || track.Locked)
        {
            ShowToast("Track is locked");
            return false;
        }

        try
        {
            var existing = Document.Transitions.FirstOrDefault(t => t.LeftClipId == leftClipId && t.RightClipId == rightClipId);
            if (existing is not null)
            {
                _session.Commands.Execute(new SetTransitionCommand(existing.Id, type, existing.Duration, existing.Easing));
                SelectedTransitionId = existing.Id;
                SelectedClipId = null;
                StatusMessage = $"Updated transition to {type}";
                return true;
            }

            var fps = Document.Settings.Fps;
            long defaultFrames = Math.Max(2, (long)Math.Round(fps.ToDouble() * 0.5));
            var tr = new Transition(Guid.NewGuid(), track.Id, left.Id, right.Id, type, TimeCode.FromFrames(defaultFrames, fps));
            var cmd = TransitionHandles.BuildAddTransitionWithAutoHandles(Document, track, left, right, tr);
            _session.Commands.Execute(cmd);
            SelectedTransitionId = tr.Id;
            SelectedClipId = null;
            StatusMessage = $"Added {type} transition ({defaultFrames} frames)";
            return true;
        }
        catch (InvalidOperationException ex)
        {
            ShowToast(ex.Message);
            StatusMessage = ex.Message;
            return false;
        }
    }

    public void RemoveTransitionById(Guid transitionId)
    {
        if (_session.Commands.IsInTransaction) return;
        var tr = Document.Transitions.FirstOrDefault(t => t.Id == transitionId);
        if (tr is null) return;
        if (IsTrackLocked(tr.TrackId))
        {
            ShowToast("Track is locked");
            return;
        }

        _session.Commands.Execute(new RemoveTransitionCommand(transitionId));
        if (SelectedTransitionId == transitionId)
            SelectedTransitionId = null;
        StatusMessage = "Removed transition";
    }

    public void SelectTransitionForProperties(Guid transitionId)
    {
        SelectedTransitionId = transitionId;
        SelectedClipId = null;
        IsInspectorVisible = true;
    }

    public TrackKind? GetTrackKind(Guid trackId) =>
        Document.Tracks.FirstOrDefault(t => t.Id == trackId)?.Kind;

    public (Clip Left, Clip Right)? FindAdjacentPairForClip(Guid clipId)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null) return null;
        var right = Document.Clips.FirstOrDefault(c => c.TrackId == clip.TrackId && c.TrackStart == clip.TrackEnd);
        if (right is not null) return (clip, right);
        var left = Document.Clips.FirstOrDefault(c => c.TrackId == clip.TrackId && c.TrackEnd == clip.TrackStart);
        if (left is not null) return (left, clip);
        return null;
    }

    public void DeleteClipById(Guid clipId, bool ripple)
    {
        if (_session.Commands.IsInTransaction) return;
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null) return;
        if (IsTrackLocked(clip.TrackId))
        {
            ShowToast("Track is locked");
            return;
        }

        _session.Commands.Execute(new DeleteClipCommand(clipId, ripple));
        if (SelectedClipId == clipId)
            SelectedClipId = null;
        StatusMessage = ripple ? "Ripple deleted clip" : "Deleted clip";
    }

    [RelayCommand]
    private void DetachAudioForSelected()
    {
        if (SelectedClip is { } clip)
            DetachAudioForClip(clip.Id);
    }

    public bool CanDetachAudio(Guid clipId)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null || clip.MuteSourceAudio || IsTrackLocked(clip.TrackId)) return false;
        var asset = Document.Assets.FirstOrDefault(a => a.Id == clip.AssetId);
        var track = Document.Tracks.FirstOrDefault(t => t.Id == clip.TrackId);
        return asset is not null && asset.Kind == MediaKind.Video && asset.HasAudio &&
               track?.Kind == TrackKind.Video &&
               Document.Tracks.Any(t => t.Kind == TrackKind.Audio);
    }

    public void DetachAudioForClip(Guid clipId)
    {
        if (!CanDetachAudio(clipId) || _session.Commands.IsInTransaction) return;
        var audioTrack = Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Audio && !t.Locked)
            ?? Document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Audio);
        if (audioTrack is null) return;

        var newAudioClipId = Guid.NewGuid();
        _session.Commands.Execute(new DetachAudioCommand(clipId, newAudioClipId, audioTrack.Id));
        StatusMessage = $"Detached audio to {audioTrack.Name}";
    }

    [RelayCommand]
    private void MuteSelectedTrack()
    {
        var track = SelectedClip is { } clip
            ? Document.Tracks.FirstOrDefault(t => t.Id == clip.TrackId)
            : Document.Tracks.FirstOrDefault();
        if (track is null) return;

        _session.Commands.Execute(new SetTrackPropsCommand(track.Id, track.Gain, !track.Muted, track.Locked, track.HeightPx));
        StatusMessage = track.Muted ? $"Unmuted {track.Name}" : $"Muted {track.Name}";
    }

    public void SelectClipForProperties(Guid clipId)
    {
        SelectedClipId = clipId;
        IsInspectorVisible = true;
    }

    public bool HasAdjacentTransitionCut(Guid clipId)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null) return false;
        return Document.Clips.Any(c => c.TrackId == clip.TrackId && c.Id != clip.Id &&
            (c.TrackStart == clip.TrackEnd || c.TrackEnd == clip.TrackStart));
    }

    public void CancelUiTransactionIfActive()
    {
        if (_gainDragActive || _transformDragActive || _resizingTrackId is not null)
        {
            _gainDragActive = false;
            _transformDragActive = false;
            _resizingTrackId = null;
            _session.CancelTransaction();
        }
    }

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

    public string? CurrentProjectPath => _session.ProjectPath;

    public async Task<IReadOnlyList<ExportPreset>> GetAvailableExportPresetsAsync()
    {
        HardwareEncoderProbeResult? hw = null;
        if (_mediaService.HardwareProbe is not null)
        {
            try { hw = await _mediaService.HardwareProbe.ProbeAsync(); }
            catch { hw = null; }
        }
        return ExportPresets.GetAvailablePresets(hw?.Hardware);
    }

    public bool HasCopiedClip => _copiedClipTemplate is not null;
    public bool HasInOutRange => InPoint.HasValue || OutPoint.HasValue;
    public bool CanNormalizeSelectedClipAudio => SelectedClip is { } c && CanNormalizeClipAudio(c.Id);

    public bool CanNormalizeClipAudio(Guid clipId)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null || IsTrackLocked(clip.TrackId)) return false;
        var asset = Document.Assets.FirstOrDefault(a => a.Id == clip.AssetId);
        return asset is not null && asset.HasAudio && asset.Kind != MediaKind.Image;
    }

    [RelayCommand]
    private void NormalizeSelectedClipAudio()
    {
        if (SelectedClip is { } c)
            NormalizeClipAudio(c.Id);
    }

    public void NormalizeClipAudio(Guid clipId)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null || IsTrackLocked(clip.TrackId) || _session.Commands.IsInTransaction) return;
        var asset = Document.Assets.FirstOrDefault(a => a.Id == clip.AssetId);
        if (asset is null || !asset.HasAudio || asset.Kind == MediaKind.Image) return;

        double targetGain = AudioPeakNormalizer.ComputeNormalizedGain(_mediaService.CachePaths, asset, clip);
        if (Math.Abs(targetGain - clip.Gain) < 0.01)
        {
            ShowToast("Clip audio is already normalized");
            return;
        }

        _session.Commands.Execute(new SetClipPropsCommand(clip.Id, targetGain, clip.FadeIn, clip.FadeOut, clip.MuteSourceAudio));
        StatusMessage = $"Normalized audio gain to {targetGain:F2}×";
        ShowToast($"Normalized audio to {targetGain:F2}×");
    }

    [RelayCommand]
    private void CopySelectedClip()
    {
        if (SelectedClip is not { } clip) return;
        _copiedClipTemplate = clip;
        OnPropertyChanged(nameof(HasCopiedClip));
        StatusMessage = "Copied clip";
    }

    [RelayCommand]
    private void PasteClipAtPlayhead() => PasteClipAtTime(Playhead, preferredTrackId: null);

    public void PasteClipAtTime(TimeCode targetTime, Guid? preferredTrackId)
    {
        if (_copiedClipTemplate is not { } src || _session.Commands.IsInTransaction) return;
        var asset = Document.Assets.FirstOrDefault(a => a.Id == src.AssetId);
        if (asset is null)
        {
            ShowToast("Copied clip's asset is no longer in project");
            return;
        }

        var origTrack = Document.Tracks.FirstOrDefault(t => t.Id == src.TrackId);
        Track? targetTrack = preferredTrackId is { } tid
            ? Document.Tracks.FirstOrDefault(t => t.Id == tid && !t.Locked)
            : (origTrack is not null && !origTrack.Locked ? origTrack : null);

        if (targetTrack is not null && origTrack is not null && targetTrack.Kind != origTrack.Kind && asset.Kind != MediaKind.Video)
            targetTrack = null;
        if (targetTrack is not null && asset.Kind == MediaKind.Image && targetTrack.Kind != TrackKind.Video)
            targetTrack = null;
        if (targetTrack is not null && asset.Kind == MediaKind.Audio && targetTrack.Kind != TrackKind.Audio)
            targetTrack = null;

        targetTrack ??= Document.Tracks.FirstOrDefault(t =>
            !t.Locked &&
            (asset.Kind == MediaKind.Video ? (origTrack?.Kind ?? TrackKind.Video) == t.Kind : t.Kind == (asset.Kind == MediaKind.Audio ? TrackKind.Audio : TrackKind.Video)));

        if (targetTrack is null)
        {
            ShowToast("No unlocked compatible track to paste onto");
            return;
        }

        var qTime = targetTime.QuantizeToFrameGrid(Document.Settings.Fps);
        var pasted = src with
        {
            Id = Guid.NewGuid(),
            TrackId = targetTrack.Id,
            TrackStart = qTime
        };

        _session.Commands.Execute(new AddClipCommand(pasted));
        SelectedClipId = pasted.Id;
        SelectedTransitionId = null;
        StatusMessage = $"Pasted clip on {targetTrack.Name}";
    }

    [RelayCommand]
    private void DuplicateSelectedClip()
    {
        if (SelectedClip is { } clip)
            DuplicateClipById(clip.Id);
    }

    public void DuplicateClipById(Guid clipId)
    {
        var clip = Document.Clips.FirstOrDefault(c => c.Id == clipId);
        if (clip is null || IsTrackLocked(clip.TrackId) || _session.Commands.IsInTransaction) return;

        var dup = clip with { Id = Guid.NewGuid(), TrackStart = clip.TrackEnd };
        _session.Commands.Execute(new AddClipCommand(dup));
        SelectedClipId = dup.Id;
        SelectedTransitionId = null;
        StatusMessage = "Duplicated clip";
    }

    public bool CanCloseGapAt(Guid trackId, TimeCode clickTime)
    {
        if (IsTrackLocked(trackId)) return false;
        return TimelineGapHelper.FindEmptyGapAt(Document, trackId, clickTime).HasValue;
    }

    public void CloseGapAt(Guid trackId, TimeCode clickTime)
    {
        if (IsTrackLocked(trackId) || _session.Commands.IsInTransaction) return;
        var gap = TimelineGapHelper.FindEmptyGapAt(Document, trackId, clickTime);
        if (gap is null) return;

        _session.Commands.Execute(new CloseGapCommand(trackId, gap.Value.GapStart, gap.Value.GapEnd));
        StatusMessage = $"Closed {(gap.Value.GapEnd - gap.Value.GapStart).Seconds:F2}s gap";
    }

    [RelayCommand]
    private void SetInPoint()
    {
        var t = Playhead.QuantizeToFrameGrid(Document.Settings.Fps);
        InPoint = t;
        if (OutPoint.HasValue && OutPoint.Value <= t)
            OutPoint = null;
        OnPropertyChanged(nameof(HasInOutRange));
        StatusMessage = $"In point set: {t.ToTimecodeString(Document.Settings.Fps)}";
    }

    [RelayCommand]
    private void SetOutPoint()
    {
        var t = Playhead.QuantizeToFrameGrid(Document.Settings.Fps);
        OutPoint = t;
        if (InPoint.HasValue && InPoint.Value >= t)
            InPoint = null;
        OnPropertyChanged(nameof(HasInOutRange));
        StatusMessage = $"Out point set: {t.ToTimecodeString(Document.Settings.Fps)}";
    }

    [RelayCommand]
    private void ClearInOutPoints()
    {
        InPoint = null;
        OutPoint = null;
        OnPropertyChanged(nameof(HasInOutRange));
        StatusMessage = "Cleared In/Out points";
    }

    public async Task SaveFrameSnapshotAsync(string pngPath)
    {
        var docSnapshot = Document;
        var t = Playhead;
        try
        {
            StatusMessage = "Exporting PNG snapshot...";
            await Task.Run(() => FrameSnapshotExporter.ExportFramePng(docSnapshot, t, pngPath));
            _lastExportedPath = pngPath;
            HasCompletedExportReveal = true;
            StatusMessage = $"Saved frame PNG: {Path.GetFileName(pngPath)}";
            ShowToast($"Saved PNG frame: {Path.GetFileName(pngPath)}", allowReveal: true);
        }
        catch (Exception ex)
        {
            StatusMessage = "Frame snapshot failed";
            ShowToast($"Snapshot failed: {ex.Message}");
        }
    }

    public string BuildDefaultSnapshotFileName()
    {
        string proj = !string.IsNullOrWhiteSpace(CurrentProjectPath)
            ? Path.GetFileNameWithoutExtension(CurrentProjectPath)
            : "frame";
        long frame = Playhead.TotalFrames(Document.Settings.Fps);
        return $"{proj}-f{frame}.png";
    }

    public void StartExport(ExportPreset preset, string destinationPath, TimeCode? rangeStart = null, TimeCode? rangeEnd = null)
    {
        if (Document.Clips.IsDefaultOrEmpty)
        {
            ShowToast("Add at least one clip to export.");
            return;
        }

        var hdrAssets = ColorimetryHelper.FindHdrAssets(Document);
        if (hdrAssets.Count > 0)
            ShowToast($"Exporting {hdrAssets.Count} HDR/BT.2020 source(s) as SDR BT.709.");

        var spec = new ExportJobSpec(
            Guid.NewGuid(),
            Document,
            destinationPath,
            _mediaService.CachePaths.AppPaths.RootDir,
            preset,
            RangeStart: rangeStart,
            RangeEnd: rangeEnd);

        IsExporting = true;
        ExportProgressPercent = 0;
        ExportStatusText = _exportQueue.IsExporting
            ? $"Queued export ({_exportQueue.QueuedCount + 1})..."
            : $"Starting {preset.DisplayName}...";

        _ = _exportQueue.EnqueueAsync(spec);
    }

    private void ApplyExportProgress(ExportProgressState state)
    {
        IsExporting = true;
        ExportProgressPercent = state.ProgressPercent;
        string etaStr = state.EtaSeconds > 0.5 ? $" · ETA {Math.Ceiling(state.EtaSeconds):0}s" : string.Empty;
        string fpsStr = state.EncodeFps > 0.05 ? $" · {state.EncodeFps:F1} fps" : string.Empty;
        string queueStr = _exportQueue.QueuedCount > 0 ? $" (+{_exportQueue.QueuedCount} queued)" : string.Empty;
        ExportStatusText = $"Exporting {state.ProgressPercent}% ({state.Frame}/{state.TotalFrames}{fpsStr}{etaStr} · {state.ElapsedSeconds:F0}s){queueStr}";
    }

    private void ApplyExportFinished(ExportProgressState state)
    {
        IsExporting = _exportQueue.IsExporting;
        if (state.IsCancelled)
        {
            StatusMessage = "Export cancelled";
            ShowToast("Export cancelled");
            return;
        }

        if (state.IsCompleted)
        {
            _lastExportedPath = state.DestinationPath;
            HasCompletedExportReveal = true;
            StatusMessage = $"Exported {Path.GetFileName(state.DestinationPath)} ({state.ElapsedSeconds:F1}s)";
            ShowToast($"Export ready: {Path.GetFileName(state.DestinationPath)} ({state.ElapsedSeconds:F1}s)", allowReveal: true);
            return;
        }

        string tail = string.IsNullOrWhiteSpace(state.StderrTail) ? string.Empty : $" — {state.StderrTail}";
        StatusMessage = "Export failed";
        ShowToast($"Export failed: {state.ErrorMessage}{tail}");
    }

    [RelayCommand]
    private void CancelExport()
    {
        _exportQueue.CancelCurrent();
        StatusMessage = "Cancelling export...";
    }

    [RelayCommand]
    private void RevealLastExport()
    {
        if (string.IsNullOrWhiteSpace(_lastExportedPath)) return;
        try
        {
            string full = Path.GetFullPath(_lastExportedPath);
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open", $"-R \"{full}\"") { UseShellExecute = true });
            }
            else
            {
                string? dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrWhiteSpace(dir))
                    Process.Start(new ProcessStartInfo("xdg-open", dir) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Cannot open folder: {ex.Message}");
        }
    }

    public void DisposeExportQueue() => _exportQueue.Dispose();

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

    public void ShowToast(string message, bool allowReveal = false)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;

        HasToastRevealAction = allowReveal && HasCompletedExportReveal;
        ToastMessage = message;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(allowReveal ? 6500 : 3200, token);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                    {
                        HasToastRevealAction = false;
                        ToastMessage = null;
                    }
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
