using System.Collections.Concurrent;
using NinjaVideo.Core;

namespace NinjaVideo.Media;

public sealed record PendingImportItem(
    Guid Id,
    string OriginalPath,
    MediaKind Kind,
    AssetState State,
    string? ErrorSummary);

/// <summary>
/// Orchestrates non-blocking media import: ffprobe -> AddAssetCommand -> audio cache -> two-phase proxy -> thumbnails & waveform.
/// Assets enter TimelineDocument only after ffprobe succeeds, keeping undo/journal state complete.
/// </summary>
public sealed class MediaImportService : IDisposable
{
    private readonly FfmpegBinaries? _binaries;
    private readonly FfprobeService? _ffprobe;
    private readonly HardwareEncoderProbe? _hwProbe;
    private readonly JobFarm _jobFarm;
    private readonly MediaCachePaths _cachePaths;
    private readonly CacheManager _cacheManager;
    private readonly Action<Action> _dispatchToUi;

    private readonly ConcurrentDictionary<Guid, PendingImportItem> _pendingImports = new();
    private readonly ConcurrentDictionary<Guid, (bool SkipVideoProxy, bool ExtractAudio)> _importModeByPendingId = new();
    private readonly ConcurrentDictionary<Guid, byte> _activeVideoProxyAssets = new();
    private readonly ConcurrentDictionary<Guid, int> _decoderGenerations = new();
    private readonly ConcurrentQueue<JobRecord> _jobHistory = new();

    private Func<Guid, int>? _timelineRelevanceSelector;

    public bool DirectMode { get; set; }
    public bool AutoExtractAudio { get; set; } = true;

    public MediaImportService(
        AppDataPaths? appPaths = null,
        Action<Action>? dispatchToUi = null,
        FfmpegBinaries? binaries = null,
        JobFarm? jobFarm = null)
    {
        var resolvedPaths = appPaths ?? new AppDataPaths();
        resolvedPaths.EnsureDirectoriesExist();

        if (binaries is null)
            FfmpegLocator.TryResolve(out binaries);

        _binaries = binaries;
        _ffprobe = binaries is not null ? new FfprobeService(binaries.FfprobePath) : null;
        _hwProbe = binaries is not null ? new HardwareEncoderProbe(binaries.FfmpegPath) : null;
        _jobFarm = jobFarm ?? new JobFarm();
        _cachePaths = new MediaCachePaths(resolvedPaths);
        _cacheManager = new CacheManager(_cachePaths);

        if (dispatchToUi is not null)
        {
            _dispatchToUi = dispatchToUi;
        }
        else
        {
            var uiSync = new object();
            _dispatchToUi = action => { lock (uiSync) action(); };
        }

        _jobFarm.JobCompleted += rec =>
        {
            _jobHistory.Enqueue(rec);
            while (_jobHistory.Count > 256)
                _jobHistory.TryDequeue(out _);
        };
    }

    public void WarmHardwareProbeInBackground()
    {
        if (_hwProbe is not null)
        {
            _ = Task.Run(() => _hwProbe.ProbeAsync());
        }
    }

    public bool IsFfmpegAvailable => _binaries is not null;
    public FfprobeService? Ffprobe => _ffprobe;
    public HardwareEncoderProbe? HardwareProbe => _hwProbe;
    public JobFarm JobFarm => _jobFarm;
    public MediaCachePaths CachePaths => _cachePaths;
    public CacheManager CacheManager => _cacheManager;
    public IReadOnlyCollection<JobRecord> RecentJobRecords => _jobHistory.ToArray();
    public IReadOnlyList<PendingImportItem> PendingImports => _pendingImports.Values.ToArray();

    public event Action<string>? Notification;
    public event Action<Guid, int>? DecoderGenerationBumped;
    public event Action? PendingImportsChanged;

    public void SetTimelineRelevanceSelector(Func<Guid, int> selector)
    {
        _timelineRelevanceSelector = selector;
    }

    public bool IsVideoProxyActive(Guid assetId) => _activeVideoProxyAssets.ContainsKey(assetId);

    public void DismissPendingImport(Guid id)
    {
        _importModeByPendingId.TryRemove(id, out _);
        if (_pendingImports.TryRemove(id, out _))
            PendingImportsChanged?.Invoke();
    }

    public int GetDecoderGeneration(Guid assetId) =>
        _decoderGenerations.GetValueOrDefault(assetId, 0);

    /// <summary>
    /// Resolves the best available proxy path for preview playback (full proxy if ready, else head proxy).
    /// </summary>
    public string? ResolvePreviewProxyPath(MediaAsset asset, TimeCode sourceTime)
    {
        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        string full = _cachePaths.GetProxyPath(cacheId);
        if (File.Exists(full)) return full;

        if (sourceTime.Seconds < 15.0)
        {
            string head = _cachePaths.GetHeadProxyPath(cacheId);
            if (File.Exists(head)) return head;
        }
        return null;
    }

    public void ImportFiles(
        IEnumerable<string> filePaths,
        ProjectSession session,
        bool? directModeOverride = null,
        bool? autoExtractAudioOverride = null)
    {
        if (_ffprobe is null || _binaries is null)
        {
            Notification?.Invoke("FFmpeg/ffprobe binaries not found. Place them in tools/ffmpeg/ or on PATH.");
            return;
        }

        bool skipVideoProxy = directModeOverride ?? DirectMode;
        bool extractAudio = autoExtractAudioOverride ?? AutoExtractAudio;

        var existingPaths = new HashSet<string>(
            session.Document.Assets.Select(a => a.OriginalPath),
            StringComparer.OrdinalIgnoreCase);

        foreach (var p in _pendingImports.Values)
            existingPaths.Add(p.OriginalPath);

        foreach (string rawPath in filePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string fullPath = Path.GetFullPath(rawPath);
            if (!existingPaths.Add(fullPath)) continue;

            var pending = new PendingImportItem(
                Id: Guid.NewGuid(),
                OriginalPath: fullPath,
                Kind: GuessKindFromExtension(fullPath),
                State: AssetState.Probing,
                ErrorSummary: null);

            _pendingImports[pending.Id] = pending;
            _importModeByPendingId[pending.Id] = (skipVideoProxy, extractAudio);
            PendingImportsChanged?.Invoke();
            EnqueueProbeAndPipeline(pending, session);
        }
    }

    public void RefreshAndQueueMissingCaches(ProjectSession session)
    {
        _cacheManager.CleanupAllTempDirectories();

        foreach (var asset in session.Document.Assets)
        {
            if (!File.Exists(asset.OriginalPath))
            {
                string cacheIdMissing = AssetFingerprint.GetCacheId(asset.Fingerprint);
                bool hasProxy = asset.Kind == MediaKind.Video && File.Exists(_cachePaths.GetProxyPath(cacheIdMissing));
                _dispatchToUi(() => session.UpdateAssetRuntime(asset.Id, a => a with
                {
                    State = hasProxy ? AssetState.ReadyWithProxy : AssetState.Failed,
                    ProxyProgressPercent = hasProxy ? 100 : 0,
                    ErrorSummary = "Original file missing (relink required)"
                }));
                continue;
            }

            string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
            _cacheManager.TouchCacheAccess(cacheId, asset.OriginalPath);

            if (asset.Kind == MediaKind.Video && File.Exists(_cachePaths.GetProxyPath(cacheId)))
            {
                _dispatchToUi(() => session.UpdateAssetRuntime(asset.Id, a => a with
                {
                    State = AssetState.ReadyWithProxy,
                    ProxyProgressPercent = 100,
                    ErrorSummary = null
                }));
            }
            else
            {
                _dispatchToUi(() => session.UpdateAssetRuntime(asset.Id, a => a with
                {
                    State = AssetState.Ready,
                    ProxyProgressPercent = 0,
                    ErrorSummary = null
                }));
            }

            QueueDerivedJobs(asset, asset.SourceFps, session);
        }
    }

    private void EnqueueProbeAndPipeline(PendingImportItem pending, ProjectSession session)
    {
        if (_ffprobe is null) return;

        _jobFarm.Enqueue(new MediaJob
        {
            AssetId = pending.Id,
            Kind = "ffprobe",
            Lane = JobLane.Light,
            Priority = JobPriority.Import,
            RunAsync = async ctx =>
            {
                try
                {
                    var probe = await _ffprobe.ProbeAsync(
                        pending.OriginalPath,
                        pending.Id,
                        ctx.CancellationToken).ConfigureAwait(false);

                    string cacheId = AssetFingerprint.GetCacheId(probe.Asset.Fingerprint);
                    _cacheManager.TouchCacheAccess(cacheId, probe.Asset.OriginalPath);

                    bool alreadyHasFullProxy = probe.Asset.Kind == MediaKind.Video &&
                                               File.Exists(_cachePaths.GetProxyPath(cacheId));

                    var readyAsset = probe.Asset with
                    {
                        State = alreadyHasFullProxy ? AssetState.ReadyWithProxy : AssetState.Ready,
                        ProxyProgressPercent = alreadyHasFullProxy ? 100 : 0
                    };

                    _pendingImports.TryRemove(pending.Id, out _);
                    _importModeByPendingId.TryRemove(pending.Id, out var importOpts);
                    _dispatchToUi(() =>
                    {
                        if (!session.Document.Assets.Any(a => a.Id == readyAsset.Id))
                            session.Commands.Execute(new AddAssetCommand(readyAsset));
                    });
                    PendingImportsChanged?.Invoke();

                    QueueDerivedJobs(readyAsset, probe.RecommendedProxyFps, session, importOpts.SkipVideoProxy, importOpts.ExtractAudio);
                    return new JobOutcome(true);
                }
                catch (OperationCanceledException)
                {
                    _pendingImports.TryRemove(pending.Id, out _);
                    _importModeByPendingId.TryRemove(pending.Id, out _);
                    PendingImportsChanged?.Invoke();
                    return new JobOutcome(false, ErrorTail: "Cancelled");
                }
                catch (Exception ex)
                {
                    if (ctx.Attempt >= 1)
                    {
                        _pendingImports[pending.Id] = pending with
                        {
                            State = AssetState.Quarantined,
                            ErrorSummary = ex.Message
                        };
                        PendingImportsChanged?.Invoke();
                        Notification?.Invoke($"Quarantined '{Path.GetFileName(pending.OriginalPath)}': {ex.Message}");
                    }
                    return new JobOutcome(false, ErrorTail: ex.Message);
                }
            }
        });
    }

    public bool QueueVideoProxyForAsset(MediaAsset asset, ProjectSession session)
    {
        if (_binaries is null || _hwProbe is null) return false;
        if (asset.Kind != MediaKind.Video || string.IsNullOrWhiteSpace(asset.Fingerprint) || !File.Exists(asset.OriginalPath))
            return false;

        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        if (File.Exists(_cachePaths.GetProxyPath(cacheId)))
            return false;

        _cacheManager.TouchCacheAccess(cacheId, asset.OriginalPath);
        return EnqueueVideoProxyJobs(asset, asset.SourceFps, session, priorDelayIsLong: asset.Duration.Seconds > 15.0, forceUserVisible: true);
    }

    public bool QueueAudioExtractForAsset(MediaAsset asset, ProjectSession session)
    {
        if (_binaries is null || !asset.HasAudio || asset.Kind == MediaKind.Image) return false;
        if (string.IsNullOrWhiteSpace(asset.Fingerprint) || !File.Exists(asset.OriginalPath)) return false;

        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        _cacheManager.TouchCacheAccess(cacheId, asset.OriginalPath);
        EnqueueAudioAndWaveformJobs(asset, session);
        return true;
    }

    private void EnqueueAudioAndWaveformJobs(MediaAsset asset, ProjectSession session)
    {
        if (_binaries is null || !asset.HasAudio || asset.Kind == MediaKind.Image) return;

        _jobFarm.Enqueue(new MediaJob
        {
            AssetId = asset.Id,
            Kind = "audio-cache",
            Lane = JobLane.Light,
            Priority = JobPriority.Import,
            RunAsync = ctx => MediaJobs.RunAudioCacheAsync(_binaries.FfmpegPath, asset, _cachePaths, ctx),
            OnCompleted = rec =>
            {
                if (!rec.Succeeded)
                {
                    if (asset.Kind == MediaKind.Audio)
                    {
                        _dispatchToUi(() => session.UpdateAssetRuntime(asset.Id, a => a with
                        {
                            State = AssetState.Quarantined,
                            ErrorSummary = rec.ErrorTail
                        }));
                    }
                    Notification?.Invoke($"Audio cache failed for '{Path.GetFileName(asset.OriginalPath)}': {rec.ErrorTail}");
                }
            }
        });

        _jobFarm.Enqueue(new MediaJob
        {
            AssetId = asset.Id,
            Kind = "waveform",
            Lane = JobLane.Light,
            Priority = JobPriority.Import,
            RunAsync = ctx => MediaJobs.RunWaveformAsync(_binaries.FfmpegPath, asset, _cachePaths, ctx),
            OnCompleted = rec =>
            {
                if (!rec.Succeeded)
                {
                    Notification?.Invoke($"Waveform extraction failed for '{Path.GetFileName(asset.OriginalPath)}': {rec.ErrorTail}");
                }
            }
        });
    }

    private bool EnqueueVideoProxyJobs(
        MediaAsset asset,
        Rational proxyFps,
        ProjectSession session,
        bool priorDelayIsLong,
        bool forceUserVisible)
    {
        if (_binaries is null || _hwProbe is null) return false;
        if (!_activeVideoProxyAssets.TryAdd(asset.Id, 0))
            return false;

        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);

        if (priorDelayIsLong && !File.Exists(_cachePaths.GetHeadProxyPath(cacheId)))
        {
            _jobFarm.Enqueue(new MediaJob
            {
                AssetId = asset.Id,
                Kind = "proxy-head",
                Lane = JobLane.Transcode,
                Priority = JobPriority.UserVisible,
                RunAsync = ctx => MediaJobs.RunProxyTranscodeAsync(
                    _binaries.FfmpegPath, asset, proxyFps, _cachePaths, _hwProbe, headOnly: true, ctx)
            });
        }

        _jobFarm.Enqueue(new MediaJob
        {
            AssetId = asset.Id,
            Kind = "proxy-full",
            Lane = JobLane.Transcode,
            Priority = (!priorDelayIsLong || forceUserVisible) ? JobPriority.UserVisible : JobPriority.Import,
            DynamicOrder = () => _timelineRelevanceSelector?.Invoke(asset.Id) ?? 100,
            RunAsync = async ctx =>
            {
                _dispatchToUi(() => session.UpdateAssetRuntime(asset.Id, a => a with
                {
                    State = AssetState.Transcoding
                }));
                return await MediaJobs.RunProxyTranscodeAsync(
                    _binaries.FfmpegPath, asset, proxyFps, _cachePaths, _hwProbe, headOnly: false, ctx).ConfigureAwait(false);
            },
            OnProgress = pct =>
            {
                _dispatchToUi(() => session.UpdateAssetRuntime(asset.Id, a => a with
                {
                    State = AssetState.Transcoding,
                    ProxyProgressPercent = pct
                }));
            },
            OnCompleted = rec =>
            {
                _activeVideoProxyAssets.TryRemove(asset.Id, out _);
                if (rec.Succeeded)
                {
                    _cacheManager.TouchCacheAccess(cacheId, asset.OriginalPath);
                    int gen = _decoderGenerations.AddOrUpdate(asset.Id, 1, (_, prev) => prev + 1);
                    DecoderGenerationBumped?.Invoke(asset.Id, gen);

                    _dispatchToUi(() => session.UpdateAssetRuntime(asset.Id, a => a with
                    {
                        State = AssetState.ReadyWithProxy,
                        ProxyProgressPercent = 100,
                        ErrorSummary = null
                    }));

                    _jobFarm.Enqueue(new MediaJob
                    {
                        AssetId = asset.Id,
                        Kind = "thumbs",
                        Lane = JobLane.Light,
                        Priority = JobPriority.UserVisible,
                        RunAsync = ctx => MediaJobs.RunThumbnailsAsync(_binaries.FfmpegPath, asset, _cachePaths, ctx)
                    });
                }
                else
                {
                    _dispatchToUi(() => session.UpdateAssetRuntime(asset.Id, a => a with
                    {
                        State = AssetState.Ready,
                        ProxyProgressPercent = 0,
                        ErrorSummary = rec.ErrorTail
                    }));
                    Notification?.Invoke($"Proxy transcode failed for '{Path.GetFileName(asset.OriginalPath)}'.");
                }
            }
        });

        return true;
    }

    private void QueueDerivedJobs(
        MediaAsset asset,
        Rational proxyFps,
        ProjectSession session,
        bool? skipVideoProxyOverride = null,
        bool? extractAudioOverride = null)
    {
        if (_binaries is null || _hwProbe is null) return;
        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        bool skipVideoProxy = skipVideoProxyOverride ?? DirectMode;
        bool extractAudio = extractAudioOverride ?? AutoExtractAudio;

        if (extractAudio)
            EnqueueAudioAndWaveformJobs(asset, session);

        if (asset.Kind == MediaKind.Image)
        {
            _jobFarm.Enqueue(new MediaJob
            {
                AssetId = asset.Id,
                Kind = "image-thumb",
                Lane = JobLane.Light,
                Priority = JobPriority.UserVisible,
                RunAsync = ctx => MediaJobs.RunThumbnailsAsync(_binaries.FfmpegPath, asset, _cachePaths, ctx)
            });
            return;
        }

        if (asset.Kind != MediaKind.Video) return;

        bool hasFullProxy = File.Exists(_cachePaths.GetProxyPath(cacheId));
        if (!hasFullProxy)
        {
            if (skipVideoProxy)
            {
                _jobFarm.Enqueue(new MediaJob
                {
                    AssetId = asset.Id,
                    Kind = "poster-thumb",
                    Lane = JobLane.Light,
                    Priority = JobPriority.UserVisible,
                    RunAsync = ctx => MediaJobs.RunQuickBinPosterAsync(_binaries.FfmpegPath, asset, _cachePaths, ctx)
                });
            }
            else
            {
                EnqueueVideoProxyJobs(asset, proxyFps, session, priorDelayIsLong: asset.Duration.Seconds > 15.0, forceUserVisible: false);
            }
        }
        else if (!File.Exists(Path.Combine(_cachePaths.GetThumbsDir(cacheId), ".complete")))
        {
            _jobFarm.Enqueue(new MediaJob
            {
                AssetId = asset.Id,
                Kind = "thumbs",
                Lane = JobLane.Light,
                Priority = JobPriority.Import,
                RunAsync = ctx => MediaJobs.RunThumbnailsAsync(_binaries.FfmpegPath, asset, _cachePaths, ctx)
            });
        }
    }

    private static MediaKind GuessKindFromExtension(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".tif" or ".tiff" => MediaKind.Image,
            ".wav" or ".mp3" or ".m4a" or ".aac" or ".flac" or ".ogg" or ".opus" => MediaKind.Audio,
            _ => MediaKind.Video
        };
    }

    public void Dispose()
    {
        _jobFarm.Dispose();
    }
}
