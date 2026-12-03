using Sdcb.FFmpeg.Codecs;
using Sdcb.FFmpeg.Formats;
using Sdcb.FFmpeg.Raw;
using Sdcb.FFmpeg.Swscales;
using Sdcb.FFmpeg.Utils;

namespace NinjaVideo.Media;

/// <summary>
/// Per-clip proxy video decoder running on a dedicated worker thread using Sdcb.FFmpeg.
/// Implements seek + decode-forward (up to 120 frames), 48-frame per-decoder bounded LRU,
/// explicit BT.709/BT.601 YUV->BGRA swscale conversion into pooled native memory, and head->full proxy handoff.
/// </summary>
public sealed unsafe class ClipDecoder : IDisposable
{
    public const int MaxPerDecoderFrames = 64;
    public const int MaxDecodeForwardFrames = 360;

    private readonly Guid _decoderId = Guid.NewGuid();
    private readonly GlobalFramePool _pool;
    private readonly Func<(string? Path, bool IsDirectOriginal)> _sourceResolver;
    private readonly Func<int> _generationProvider;
    private readonly string _colorMatrix;
    private readonly int _directRotationDegrees;
    private readonly int _maxPreviewWidth;
    private readonly int _maxPreviewHeight;

    private readonly object _cacheLock = new();
    private readonly List<CachedEntry> _frames = new(MaxPerDecoderFrames);

    private readonly object _reqLock = new();
    private readonly AutoResetEvent _wake = new(false);
    private DecodeRequest? _userRequest;
    private DecodeRequest? _prefetchRequest;
    private volatile bool _running = true;
    private readonly Thread _worker;

    // Worker-thread-only FFmpeg state
    private FormatContext? _fmt;
    private CodecContext? _codec;
    private VideoFrameConverter? _sws;
    private Packet? _pkt;
    private Frame? _decodedFrame;
    private Frame? _bgraFrame;
    private int _videoStreamIndex = -1;
    private AVRational _timeBase;
    private double _frameDurationSec = 1.0 / 30.0;
    private int _openedGeneration = -1;
    private string? _openedPath;
    private bool _openedIsDirectOriginal;
    private double _lastDecodedPts = double.NaN;
    private int _swsWidth;
    private int _swsHeight;
    private int _swsDstWidth;
    private int _swsDstHeight;
    private AVPixelFormat _swsSrcFmt;
    private bool _colorspaceConfigured;

    private sealed record CachedEntry(PinnedFrameBuffer Buffer, GlobalFramePool.LruNode LruNode);
    private sealed record DecodeRequest(double SourceTimeSeconds, long SnapshotVersion, bool IsPrefetch);

    public ClipDecoder(
        Guid assetId,
        GlobalFramePool pool,
        Func<string?> proxyPathResolver,
        Func<int> generationProvider,
        string colorMatrix = "bt709")
        : this(
            assetId,
            pool,
            () => (proxyPathResolver(), false),
            generationProvider,
            colorMatrix)
    {
    }

    public ClipDecoder(
        Guid assetId,
        GlobalFramePool pool,
        Func<(string? Path, bool IsDirectOriginal)> sourceResolver,
        Func<int> generationProvider,
        string colorMatrix = "bt709",
        int directRotationDegrees = 0,
        int maxPreviewWidth = 960,
        int maxPreviewHeight = 540)
    {
        AssetId = assetId;
        _pool = pool;
        _sourceResolver = sourceResolver;
        _generationProvider = generationProvider;
        _colorMatrix = colorMatrix;
        _directRotationDegrees = directRotationDegrees;
        _maxPreviewWidth = Math.Max(64, maxPreviewWidth);
        _maxPreviewHeight = Math.Max(64, maxPreviewHeight);

        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = $"NinjaVideo.Decoder.{assetId:N}"[..28]
        };
        _worker.Start();
    }

    private long _decodeFailures;
    private long _seekCount;
    private string? _lastDecodeError;
    private double _playheadHintSec;

    public Guid AssetId { get; }
    public string? OpenedProxyPath => _openedPath;
    public int OpenedGeneration => _openedGeneration;
    public long DecodeFailures => Interlocked.Read(ref _decodeFailures);
    public long SeekCount => Interlocked.Read(ref _seekCount);
    public string? LastDecodeError => Volatile.Read(ref _lastDecodeError);

    /// <summary>
    /// Attempts to retrieve a cached frame covering <paramref name="sourceTimeSeconds"/>.
    /// Returned buffer has its refcount incremented; caller MUST call Release().
    /// </summary>
    public PinnedFrameBuffer? TryGetFrame(double sourceTimeSeconds, bool allowStale, out bool isStale)
    {
        isStale = false;
        if (allowStale)
        {
            Volatile.Write(ref _playheadHintSec, Math.Max(0.0, sourceTimeSeconds));
        }

        PinnedFrameBuffer? result = null;
        GlobalFramePool.LruNode? touchNode = null;

        lock (_cacheLock)
        {
            CachedEntry? exact = null;
            CachedEntry? nearExact = null;
            double bestNearDist = double.MaxValue;
            CachedEntry? staleBest = null;

            for (int i = 0; i < _frames.Count; i++)
            {
                var entry = _frames[i];
                double pts = entry.Buffer.PtsSeconds;
                double end = pts + entry.Buffer.DurationSeconds;

                if (sourceTimeSeconds >= pts - 0.0005 && sourceTimeSeconds < end + 0.0005)
                {
                    exact = entry;
                    break;
                }

                // Tolerate +/- 2 ms Matroska millisecond PTS rounding without flagging stale
                if (sourceTimeSeconds >= pts - 0.002 && sourceTimeSeconds < end + 0.002)
                {
                    double mid = pts + entry.Buffer.DurationSeconds * 0.5;
                    double dist = Math.Abs(sourceTimeSeconds - mid);
                    if (dist < bestNearDist)
                    {
                        bestNearDist = dist;
                        nearExact = entry;
                    }
                }

                if (allowStale && pts <= sourceTimeSeconds + 0.002)
                {
                    if (staleBest is null || pts > staleBest.Buffer.PtsSeconds)
                        staleBest = entry;
                }
            }

            exact ??= nearExact;

            // If no earlier frame is cached, fall back to the nearest cached frame within 2s (or any frame near 0)
            if (exact is null && allowStale && staleBest is null && _frames.Count > 0)
            {
                CachedEntry? nearest = null;
                double bestDist = double.MaxValue;
                for (int i = 0; i < _frames.Count; i++)
                {
                    double dist = Math.Abs(_frames[i].Buffer.PtsSeconds - sourceTimeSeconds);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        nearest = _frames[i];
                    }
                }
                if (nearest is not null && (bestDist <= 2.0 || sourceTimeSeconds < 0.1))
                {
                    staleBest = nearest;
                }
            }

            var chosen = exact ?? staleBest;
            if (chosen is not null && chosen.Buffer.TryAddRef())
            {
                touchNode = chosen.LruNode;
                isStale = exact is null;
                result = chosen.Buffer;
            }
        }

        // Touch pool LRU outside _cacheLock to preserve lock ordering
        if (touchNode is not null)
            _pool.TouchCachedFrame(touchNode);

        return result;
    }

    public void Request(double sourceTimeSeconds, long snapshotVersion, bool isPrefetch = false)
    {
        if (!_running) return;
        double clamped = Math.Max(0.0, sourceTimeSeconds);
        if (!isPrefetch)
        {
            Volatile.Write(ref _playheadHintSec, clamped);
        }
        var req = new DecodeRequest(clamped, snapshotVersion, isPrefetch);
        lock (_reqLock)
        {
            if (isPrefetch)
                _prefetchRequest = req;
            else
                _userRequest = req;
        }
        _wake.Set();
    }

    private void WorkerLoop()
    {
        try
        {
            while (_running)
            {
                DecodeRequest? req;
                lock (_reqLock)
                {
                    if (_userRequest is not null)
                    {
                        req = _userRequest;
                        _userRequest = null;
                    }
                    else if (_prefetchRequest is not null)
                    {
                        req = _prefetchRequest;
                        _prefetchRequest = null;
                    }
                    else
                    {
                        req = null;
                    }
                }

                if (req is null)
                {
                    _wake.WaitOne(20);
                    continue;
                }

                try
                {
                    ProcessRequest(req);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _decodeFailures);
                    Volatile.Write(ref _lastDecodeError, ex.Message);
                    CloseFfmpeg();
                }
            }
        }
        finally
        {
            CloseFfmpeg();
        }
    }

    private void ProcessRequest(DecodeRequest req)
    {
        // Check if proxy changed (direct -> proxy or head -> full proxy handoff)
        int currentGen = _generationProvider();
        var (targetPath, isDirectOriginal) = _sourceResolver();
        if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
            return;

        if (!string.Equals(_openedPath, targetPath, StringComparison.OrdinalIgnoreCase) ||
            _openedIsDirectOriginal != isDirectOriginal ||
            _openedGeneration != currentGen ||
            _fmt is null)
        {
            if (!OpenProxyFile(targetPath, isDirectOriginal, currentGen))
                return;
        }

        // Fast check: already cached?
        var existing = TryGetFrame(req.SourceTimeSeconds, allowStale: false, out _);
        if (existing is not null)
        {
            existing.Release();
            return;
        }

        // Avoid seeking backward for minor prefetch overshoots to keep sequential decode intact
        if (req.IsPrefetch && !double.IsNaN(_lastDecodedPts) &&
            req.SourceTimeSeconds <= _lastDecodedPts &&
            (_lastDecodedPts - req.SourceTimeSeconds) <= 0.75)
        {
            return;
        }

        // Decide whether to seek or decode forward from current cursor
        bool canWalkForward = !double.IsNaN(_lastDecodedPts)
            && req.SourceTimeSeconds >= _lastDecodedPts
            && (req.SourceTimeSeconds - _lastDecodedPts) <= 1.5;

        if (!canWalkForward)
        {
            long targetTs = (long)Math.Floor(req.SourceTimeSeconds / ffmpeg.av_q2d(_timeBase));
            targetTs = Math.Max(0, targetTs);
            _fmt!.SeekFrame(targetTs, _videoStreamIndex, AVSEEK_FLAG.Backward);
            ffmpeg.avcodec_flush_buffers(_codec!);
            _lastDecodedPts = double.NaN;
            Interlocked.Increment(ref _seekCount);
        }

        double decodeStopSec = req.IsPrefetch
            ? req.SourceTimeSeconds
            : (canWalkForward ? req.SourceTimeSeconds + 0.20 : req.SourceTimeSeconds + 0.15);
        double convertAfterSec = req.IsPrefetch
            ? (canWalkForward ? double.NegativeInfinity : req.SourceTimeSeconds - 0.85)
            : (canWalkForward ? double.NegativeInfinity : req.SourceTimeSeconds - 0.05);

        int decodedCount = 0;
        while (_running && decodedCount < MaxDecodeForwardFrames)
        {
            // Abort obsolete decode (prefetch OR superseded user scrub) immediately when a newer user request arrives
            bool shouldAbort = false;
            lock (_reqLock)
            {
                if (_userRequest is { } pendingUser)
                {
                    double curPts = _lastDecodedPts;
                    bool coveredAhead = !double.IsNaN(curPts)
                        && pendingUser.SourceTimeSeconds >= curPts - 0.002
                        && pendingUser.SourceTimeSeconds <= decodeStopSec + 0.25;
                    if (coveredAhead)
                    {
                        if (pendingUser.SourceTimeSeconds > decodeStopSec)
                            decodeStopSec = pendingUser.SourceTimeSeconds;
                        convertAfterSec = Math.Min(convertAfterSec, pendingUser.SourceTimeSeconds - 0.05);
                        _userRequest = null;
                    }
                    else if (req.IsPrefetch || Math.Abs(pendingUser.SourceTimeSeconds - req.SourceTimeSeconds) > 0.15)
                    {
                        shouldAbort = true;
                    }
                }
            }
            if (shouldAbort) break;

            _pkt!.Unref();
            var readRes = _fmt!.ReadFrame(_pkt);
            if (readRes == CodecResult.EOF)
            {
                // Flush decoder
                try { _codec!.SendPacket(null!); } catch { }
                DrainDecoderFrames(req, decodeStopSec, convertAfterSec, forceConvert: true, ref decodedCount, out _);
                break;
            }
            if (readRes != CodecResult.Success)
                break;

            if (_pkt.StreamIndex != _videoStreamIndex)
                continue;

            try
            {
                _codec!.SendPacket(_pkt);
            }
            catch
            {
                continue;
            }
            if (DrainDecoderFrames(req, decodeStopSec, convertAfterSec, forceConvert: false, ref decodedCount, out bool reached) && reached)
                break;
        }
    }

    private bool DrainDecoderFrames(DecodeRequest req, double decodeStopSec, double convertAfterSec, bool forceConvert, ref int decodedCount, out bool reachedTarget)
    {
        reachedTarget = false;
        while (_running && decodedCount < MaxDecodeForwardFrames)
        {
            var recRes = _codec!.ReceiveFrame(_decodedFrame!);
            if (recRes == CodecResult.Again || recRes == CodecResult.EOF)
                return false;
            if (recRes != CodecResult.Success)
                return false;

            long bestPts = _decodedFrame!.BestEffortTimestamp;
            if (bestPts == ffmpeg.AV_NOPTS_VALUE)
                bestPts = _decodedFrame.Pts;

            double ptsSec = bestPts != ffmpeg.AV_NOPTS_VALUE
                ? bestPts * ffmpeg.av_q2d(_timeBase)
                : (double.IsNaN(_lastDecodedPts) ? 0.0 : _lastDecodedPts + _frameDurationSec);

            double durSec = _decodedFrame.Duration > 0
                ? _decodedFrame.Duration * ffmpeg.av_q2d(_timeBase)
                : _frameDurationSec;
            if (durSec <= 0) durSec = _frameDurationSec;

            _lastDecodedPts = ptsSec;
            decodedCount++;

            // Skip expensive swscale + GlobalFramePool rent for far pre-target frames after backward keyframe seeks
            if (forceConvert || ptsSec + durSec >= convertAfterSec)
            {
                var buffer = ConvertToBgraBuffer(_decodedFrame, ptsSec, durSec, req.SnapshotVersion);
                if (buffer is not null)
                {
                    InsertIntoCache(buffer);
                }
            }

            if (ptsSec + durSec >= decodeStopSec)
            {
                reachedTarget = true;
                return true;
            }
        }
        return reachedTarget;
    }

    private PinnedFrameBuffer? ConvertToBgraBuffer(Frame src, double ptsSec, double durSec, long snapshotVersion)
    {
        int w = src.Width;
        int h = src.Height;
        if (w <= 0 || h <= 0) return null;

        var (dstW, dstH) = _openedIsDirectOriginal
            ? VideoFrameRotation.ComputePreviewScaleSize(w, h, _maxPreviewWidth, _maxPreviewHeight)
            : (w, h);

        var srcFmt = (AVPixelFormat)src.Format;
        if (_sws is null || _swsWidth != w || _swsHeight != h || _swsDstWidth != dstW || _swsDstHeight != dstH || _swsSrcFmt != srcFmt)
        {
            _sws?.Dispose();
            _sws = new VideoFrameConverter();
            _swsWidth = w;
            _swsHeight = h;
            _swsDstWidth = dstW;
            _swsDstHeight = dstH;
            _swsSrcFmt = srcFmt;
            _colorspaceConfigured = false;
        }

        int srcRange = VideoFrameRotation.IsFullRangePixelFormat(srcFmt) || src.ColorRange == AVColorRange.Jpeg ? 1 : 0;
        var buffer = _pool.Rent(dstW, dstH, ptsSec, durSec, snapshotVersion);
        _bgraFrame!.Width = dstW;
        _bgraFrame.Height = dstH;
        _bgraFrame.Format = (int)AVPixelFormat.Bgra;
        _bgraFrame.Data[0] = buffer.DataPtr;
        _bgraFrame.Linesize[0] = buffer.Stride;

        _sws.ConvertFrame(src, _bgraFrame, SWS.Bilinear);
        if (!_colorspaceConfigured)
        {
            _colorspaceConfigured = ConfigureColorspaceIfReady(_sws, srcRange);
            if (_colorspaceConfigured)
            {
                _sws.ConvertFrame(src, _bgraFrame, SWS.Bilinear);
            }
        }

        if (_openedIsDirectOriginal && _directRotationDegrees is 90 or 180 or 270)
        {
            var rotated = VideoFrameRotation.RotateBgraBuffer(_pool, buffer, _directRotationDegrees);
            buffer.Release();
            buffer = rotated;
        }

        return buffer;
    }

    private bool ConfigureColorspaceIfReady(VideoFrameConverter sws, int srcRange)
    {
        const int SwsCsItu709 = 1;
        const int SwsCsItu601 = 5;
        try
        {
            int cs = _colorMatrix.Equals("smpte170m", StringComparison.OrdinalIgnoreCase) ||
                     _colorMatrix.Equals("bt601", StringComparison.OrdinalIgnoreCase) ||
                     _colorMatrix.Equals("bt470bg", StringComparison.OrdinalIgnoreCase)
                ? SwsCsItu601
                : SwsCsItu709;

            int* invTable = null;
            int* table = null;
            int oldSrcRange = 0, dstRange = 0, brightness = 0, contrast = 0, saturation = 0;
            if (ffmpeg.sws_getColorspaceDetails(sws, &invTable, &oldSrcRange, &table, &dstRange, &brightness, &contrast, &saturation) >= 0)
            {
                int* coeffs = ffmpeg.sws_getCoefficients(cs);
                ffmpeg.sws_setColorspaceDetails(sws, coeffs, srcRange, coeffs, 1, brightness, contrast, saturation);
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    internal void InsertIntoCache(PinnedFrameBuffer buffer)
    {
        List<CachedEntry>? toRelease = null;
        lock (_cacheLock)
        {
            // Replace same-PTS frame if already present
            for (int i = _frames.Count - 1; i >= 0; i--)
            {
                if (Math.Abs(_frames[i].Buffer.PtsSeconds - buffer.PtsSeconds) < 0.0005)
                {
                    toRelease ??= new List<CachedEntry>();
                    toRelease.Add(_frames[i]);
                    _frames.RemoveAt(i);
                }
            }

            while (_frames.Count >= MaxPerDecoderFrames)
            {
                double playhead = Volatile.Read(ref _playheadHintSec);
                int victimIdx = 0;
                double bestDist = -1.0;
                int farBehindIdx = -1;
                double smallestBehindPts = double.MaxValue;

                for (int i = 0; i < _frames.Count; i++)
                {
                    double pts = _frames[i].Buffer.PtsSeconds;
                    if (pts < playhead - 0.1 && pts < smallestBehindPts)
                    {
                        smallestBehindPts = pts;
                        farBehindIdx = i;
                    }
                    double dist = Math.Abs(pts - playhead);
                    if (dist > bestDist)
                    {
                        bestDist = dist;
                        victimIdx = i;
                    }
                }

                int evictIdx = farBehindIdx >= 0 ? farBehindIdx : victimIdx;
                toRelease ??= new List<CachedEntry>();
                toRelease.Add(_frames[evictIdx]);
                _frames.RemoveAt(evictIdx);
            }
        }

        // Release old entries outside _cacheLock before calling into _pool
        if (toRelease is not null)
        {
            foreach (var old in toRelease)
            {
                _pool.RemoveFromLru(old.LruNode);
                old.Buffer.Release();
            }
        }

        var node = _pool.RegisterCachedFrame(_decoderId, buffer, EvictSpecificBuffer);
        lock (_cacheLock)
        {
            _frames.Add(new CachedEntry(buffer, node));
        }
    }

    private void EvictSpecificBuffer(PinnedFrameBuffer target)
    {
        lock (_cacheLock)
        {
            for (int i = 0; i < _frames.Count; i++)
            {
                if (ReferenceEquals(_frames[i].Buffer, target))
                {
                    _frames.RemoveAt(i);
                    break;
                }
            }
        }
    }

    private void ClearFramesCache()
    {
        CachedEntry[] toRelease;
        lock (_cacheLock)
        {
            toRelease = _frames.ToArray();
            _frames.Clear();
        }
        foreach (var entry in toRelease)
        {
            _pool.RemoveFromLru(entry.LruNode);
            entry.Buffer.Release();
        }
    }

    private bool OpenProxyFile(string path, bool isDirectOriginal, int generation)
    {
        ClearFramesCache();
        CloseFfmpeg();
        try
        {
            _fmt = FormatContext.OpenInputUrl(path);
            var stream = _fmt.FindBestStream(AVMediaType.Video);
            _videoStreamIndex = stream.Index;
            _timeBase = stream.TimeBase;

            double avgFps = stream.AvgFrameRate.Num > 0 && stream.AvgFrameRate.Den > 0
                ? ffmpeg.av_q2d(stream.AvgFrameRate)
                : 30.0;
            _frameDurationSec = avgFps > 0 ? 1.0 / avgFps : 1.0 / 30.0;

            var codec = Codec.FindDecoderById(stream.Codecpar!.CodecId);
            _codec = new CodecContext(codec);
            _codec.FillParameters(stream.Codecpar);
            _codec.ThreadCount = 2;
            _codec.Open(codec);

            _pkt = new Packet();
            _decodedFrame = new Frame();
            _bgraFrame = new Frame();

            _openedPath = path;
            _openedIsDirectOriginal = isDirectOriginal;
            _openedGeneration = generation;
            _lastDecodedPts = double.NaN;
            return true;
        }
        catch
        {
            _openedPath = null;
            _openedIsDirectOriginal = false;
            CloseFfmpeg();
            return false;
        }
    }

    private void CloseFfmpeg()
    {
        _sws?.Dispose();
        _sws = null;
        _bgraFrame?.Dispose();
        _bgraFrame = null;
        _decodedFrame?.Dispose();
        _decodedFrame = null;
        _pkt?.Dispose();
        _pkt = null;
        _codec?.Dispose();
        _codec = null;
        _fmt?.Dispose();
        _fmt = null;
        _lastDecodedPts = double.NaN;
    }

    public void Dispose()
    {
        if (!_running) return;
        _running = false;
        _wake.Set();
        _worker.Join(TimeSpan.FromSeconds(2));

        CachedEntry[] toRelease;
        lock (_cacheLock)
        {
            toRelease = _frames.ToArray();
            _frames.Clear();
        }

        foreach (var entry in toRelease)
        {
            _pool.RemoveFromLru(entry.LruNode);
            entry.Buffer.Release();
        }
        _wake.Dispose();
    }
}
