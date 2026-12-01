using NinjaVideo.Core;
using NinjaVideo.Media;
using Sdcb.FFmpeg.Codecs;
using Sdcb.FFmpeg.Formats;
using Sdcb.FFmpeg.Raw;
using Sdcb.FFmpeg.Swscales;
using Sdcb.FFmpeg.Utils;
using SkiaSharp;

namespace NinjaVideo.Compositing;

/// <summary>
/// Crash-isolated (worker-only) frame resolver reading MediaAsset.OriginalPath sequentially.
/// Provides blocking exact pulls (no stale frames unless past EOF), 8-frame read-ahead per stream,
/// explicit source colorimetry -> full-range BGRA swscale, and RotationDegrees transpose.
/// </summary>
public sealed class ExportResolver : IFrameResolver, IDisposable
{
    public const int ReadAheadFrames = 8;

    private readonly GlobalFramePool _pool;
    private readonly Dictionary<Guid, ExportStreamDecoder> _streams = new();
    private readonly Dictionary<string, SKBitmap> _imageCache = new(StringComparer.OrdinalIgnoreCase);

    public ExportResolver(GlobalFramePool? pool = null)
    {
        _pool = pool ?? new GlobalFramePool(budgetBytes: 512L * 1024 * 1024);
    }

    public GlobalFramePool FramePool => _pool;

    public ResolvedFrame ResolveVideoFrame(MediaAsset asset, TimeCode sourceTime, long snapshotVersion, bool allowStale)
        => ResolveVideoFrame(asset, sourceTime, snapshotVersion, allowStale, asset.Id);

    public ResolvedFrame ResolveVideoFrame(MediaAsset asset, TimeCode sourceTime, long snapshotVersion, bool allowStale, Guid streamKey)
    {
        if (asset.Kind == MediaKind.Image)
        {
            var img = GetOrLoadImage(asset);
            return img is not null ? new ResolvedFrame(img) : default;
        }

        if (asset.Kind != MediaKind.Video)
            return default;

        Guid key = streamKey == Guid.Empty ? asset.Id : streamKey;
        if (!_streams.TryGetValue(key, out var stream))
        {
            stream = new ExportStreamDecoder(asset, _pool);
            _streams[key] = stream;
        }

        double srcSec = Math.Max(0.0, sourceTime.Seconds);
        var buf = stream.GetExactFrameBlocking(srcSec, snapshotVersion);
        return buf is not null ? new ResolvedFrame(buf, isStale: false) : default;
    }

    public void RetireCompletedStreams(TimelineDocument doc, TimeCode timelineTime)
    {
        if (_streams.Count == 0) return;

        var keepIds = new HashSet<Guid>();
        var clipMap = new Dictionary<Guid, Clip>(doc.Clips.Length);
        foreach (var c in doc.Clips)
        {
            clipMap[c.Id] = c;
            if (timelineTime >= c.TrackStart - TimeCode.FromSeconds(0.5) && timelineTime <= c.TrackEnd + TimeCode.FromSeconds(0.2))
                keepIds.Add(c.Id);
        }

        foreach (var tr in doc.Transitions)
        {
            if (!clipMap.TryGetValue(tr.LeftClipId, out var left) ||
                !clipMap.TryGetValue(tr.RightClipId, out var right))
                continue;
            var half = tr.Duration / 2;
            var w0 = left.TrackEnd - half - TimeCode.FromSeconds(0.5);
            var w1 = left.TrackEnd + half + TimeCode.FromSeconds(0.2);
            if (timelineTime >= w0 && timelineTime <= w1)
            {
                keepIds.Add(left.Id);
                keepIds.Add(right.Id);
            }
        }

        List<Guid>? toRemove = null;
        foreach (var kv in _streams)
        {
            if (!keepIds.Contains(kv.Key))
            {
                toRemove ??= new List<Guid>();
                toRemove.Add(kv.Key);
            }
        }

        if (toRemove is not null)
        {
            foreach (var id in toRemove)
            {
                if (_streams.Remove(id, out var decoder))
                    decoder.Dispose();
            }
        }
    }

    private SKBitmap? GetOrLoadImage(MediaAsset asset)
    {
        if (string.IsNullOrWhiteSpace(asset.OriginalPath) || !File.Exists(asset.OriginalPath))
            return null;

        if (_imageCache.TryGetValue(asset.OriginalPath, out var cached))
            return cached;

        var decoded = SKBitmap.Decode(asset.OriginalPath);
        if (decoded is null)
            return null;

        // If ffprobe reported swapped dims or explicit RotationDegrees not baked by SKBitmap.Decode
        if (asset.RotationDegrees is 90 or 180 or 270 &&
            (asset.RotationDegrees == 180 || decoded.Width != asset.Width || decoded.Height != asset.Height))
        {
            var rotated = RotateBitmapDisplay(decoded, asset.RotationDegrees);
            decoded.Dispose();
            decoded = rotated;
        }

        _imageCache[asset.OriginalPath] = decoded;
        return decoded;
    }

    private static SKBitmap RotateBitmapDisplay(SKBitmap src, int rotationDegrees)
    {
        bool swap = rotationDegrees is 90 or 270;
        int w = swap ? src.Height : src.Width;
        int h = swap ? src.Width : src.Height;
        var dst = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(w * 0.5f, h * 0.5f);
        canvas.RotateDegrees(rotationDegrees switch
        {
            90 => 90f,
            180 => 180f,
            270 => 270f,
            _ => 0f
        });
        canvas.Translate(-src.Width * 0.5f, -src.Height * 0.5f);
        canvas.DrawBitmap(src, 0, 0);
        return dst;
    }

    public void Dispose()
    {
        foreach (var s in _streams.Values)
            s.Dispose();
        _streams.Clear();

        foreach (var img in _imageCache.Values)
            img.Dispose();
        _imageCache.Clear();
    }

    private sealed unsafe class ExportStreamDecoder : IDisposable
    {
        private readonly MediaAsset _asset;
        private readonly GlobalFramePool _pool;
        private readonly object _queueLock = new();
        private readonly Queue<PinnedFrameBuffer> _bufferQueue = new(ReadAheadFrames + 2);
        private readonly ManualResetEventSlim _itemAvailable = new(false);
        private readonly AutoResetEvent _spaceAvailable = new(true);
        private readonly Thread _worker;

        private volatile bool _running = true;
        private volatile bool _started;
        private double _startSourceSec;
        private long _snapshotVersion;
        private bool _eof;
        private Exception? _fatalError;
        private PinnedFrameBuffer? _lastDelivered;

        public ExportStreamDecoder(MediaAsset asset, GlobalFramePool pool)
        {
            _asset = asset;
            _pool = pool;
            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = $"ExportDec.{asset.Id:N}"[..24]
            };
        }

        public PinnedFrameBuffer? GetExactFrameBlocking(double sourceSec, long snapshotVersion)
        {
            if (!_started)
            {
                lock (_queueLock)
                {
                    if (!_started)
                    {
                        _startSourceSec = sourceSec;
                        _snapshotVersion = snapshotVersion;
                        _started = true;
                        _worker.Start();
                    }
                }
            }

            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                lock (_queueLock)
                {
                    if (_fatalError is not null)
                        throw new InvalidDataException($"Export decode failed for '{Path.GetFileName(_asset.OriginalPath)}': {_fatalError.Message}", _fatalError);

                    // Drop buffered frames strictly earlier than current pull while keeping most recent candidate
                    while (_bufferQueue.Count > 0)
                    {
                        var head = _bufferQueue.Peek();
                        double headEnd = head.PtsSeconds + head.DurationSeconds;

                        // Exact coverage match (with 2ms tolerance for container PTS quantization)
                        if (sourceSec >= head.PtsSeconds - 0.002 && sourceSec < headEnd + 0.002)
                        {
                            _lastDelivered?.Release();
                            _lastDelivered = _bufferQueue.Dequeue();
                            _spaceAvailable.Set();
                            _lastDelivered.TryAddRef();
                            return _lastDelivered;
                        }

                        // Requested timestamp precedes the very first decoded frame at clip entry (or after seek): hold head
                        if (sourceSec < head.PtsSeconds - 0.002)
                        {
                            if (_lastDelivered is not null &&
                                Math.Abs(_lastDelivered.PtsSeconds - sourceSec) <= Math.Abs(head.PtsSeconds - sourceSec))
                            {
                                _lastDelivered.TryAddRef();
                                return _lastDelivered;
                            }
                            head.TryAddRef();
                            return head;
                        }

                        // head is strictly before sourceSec: advance
                        _lastDelivered?.Release();
                        _lastDelivered = _bufferQueue.Dequeue();
                        _spaceAvailable.Set();
                    }

                    if (_eof)
                    {
                        if (_lastDelivered is not null)
                        {
                            _lastDelivered.TryAddRef();
                            return _lastDelivered;
                        }
                        throw new InvalidDataException($"No decodable video frames in '{Path.GetFileName(_asset.OriginalPath)}'.");
                    }

                    _itemAvailable.Reset();
                }

                _itemAvailable.Wait(50);
            }

            throw new TimeoutException($"Timed out waiting for export frame at {sourceSec:F3}s from '{Path.GetFileName(_asset.OriginalPath)}'.");
        }

        private void WorkerLoop()
        {
            FormatContext? fmt = null;
            CodecContext? codec = null;
            VideoFrameConverter? sws = null;
            Packet? pkt = null;
            Frame? decoded = null;
            Frame? bgra = null;
            try
            {
                fmt = FormatContext.OpenInputUrl(_asset.OriginalPath);
                var stream = fmt.FindBestStream(AVMediaType.Video);
                int videoIdx = stream.Index;
                var timeBase = stream.TimeBase;
                double avgFps = stream.AvgFrameRate.Num > 0 && stream.AvgFrameRate.Den > 0
                    ? ffmpeg.av_q2d(stream.AvgFrameRate)
                    : _asset.SourceFps.ToDouble();
                double frameDurSec = avgFps > 0 ? 1.0 / avgFps : (1.0 / 30.0);

                var decCodec = Codec.FindDecoderById(stream.Codecpar!.CodecId);
                codec = new CodecContext(decCodec);
                codec.FillParameters(stream.Codecpar);
                codec.ThreadCount = Math.Min(4, Environment.ProcessorCount);
                codec.Open(decCodec);

                pkt = new Packet();
                decoded = new Frame();
                bgra = new Frame();

                if (_startSourceSec > 0.01)
                {
                    long ts = (long)Math.Floor(_startSourceSec / ffmpeg.av_q2d(timeBase));
                    fmt.SeekFrame(Math.Max(0, ts), videoIdx, AVSEEK_FLAG.Backward);
                    ffmpeg.avcodec_flush_buffers(codec);
                }

                double lastPts = double.NaN;
                double skipConvertBefore = Math.Max(0.0, _startSourceSec - 0.05);
                int swsW = 0, swsH = 0;
                AVPixelFormat swsFmt = AVPixelFormat.None;
                bool csConfigured = false;
                int csCode = ColorimetryHelper.GetSwsColorspace(_asset.ColorMatrix);

                void EnqueueFrame(Frame src, double ptsSec, double durSec, bool forceConvert)
                {
                    if (!forceConvert && ptsSec + durSec < skipConvertBefore)
                        return;

                    // Wait while read-ahead queue is full
                    while (_running)
                    {
                        lock (_queueLock)
                        {
                            if (_bufferQueue.Count < ReadAheadFrames)
                                break;
                        }
                        _spaceAvailable.WaitOne(20);
                    }
                    if (!_running) return;

                    int w = src.Width;
                    int h = src.Height;
                    if (w <= 0 || h <= 0) return;

                    var fmtPix = (AVPixelFormat)src.Format;
                    if (sws is null || swsW != w || swsH != h || swsFmt != fmtPix)
                    {
                        sws?.Dispose();
                        sws = new VideoFrameConverter();
                        swsW = w;
                        swsH = h;
                        swsFmt = fmtPix;
                        csConfigured = false;
                    }

                    int srcRange = IsFullRangePixelFormat(fmtPix) || src.ColorRange == AVColorRange.Jpeg ? 1 : 0;
                    var rawBuf = _pool.Rent(w, h, ptsSec, durSec, _snapshotVersion);
                    bgra.Width = w;
                    bgra.Height = h;
                    bgra.Format = (int)AVPixelFormat.Bgra;
                    bgra.Data[0] = rawBuf.DataPtr;
                    bgra.Linesize[0] = rawBuf.Stride;

                    sws.ConvertFrame(src, bgra, SWS.Bilinear);
                    if (!csConfigured)
                    {
                        csConfigured = ConfigureSwsColorspace(sws, csCode, srcRange);
                        if (csConfigured)
                            sws.ConvertFrame(src, bgra, SWS.Bilinear);
                    }

                    PinnedFrameBuffer finalBuf = rawBuf;
                    if (_asset.RotationDegrees is 90 or 180 or 270)
                    {
                        finalBuf = RotateBgraBuffer(rawBuf, _asset.RotationDegrees);
                        rawBuf.Release();
                    }

                    lock (_queueLock)
                    {
                        _bufferQueue.Enqueue(finalBuf);
                        _itemAvailable.Set();
                    }
                }

                bool Drain(bool forceConvert)
                {
                    while (_running)
                    {
                        var rr = codec.ReceiveFrame(decoded);
                        if (rr == CodecResult.Again || rr == CodecResult.EOF)
                            return false;
                        if (rr != CodecResult.Success)
                            return false;

                        long bestPts = decoded.BestEffortTimestamp;
                        if (bestPts == ffmpeg.AV_NOPTS_VALUE)
                            bestPts = decoded.Pts;

                        double ptsSec = bestPts != ffmpeg.AV_NOPTS_VALUE
                            ? bestPts * ffmpeg.av_q2d(timeBase)
                            : (double.IsNaN(lastPts) ? 0.0 : lastPts + frameDurSec);

                        double durSec = decoded.Duration > 0
                            ? decoded.Duration * ffmpeg.av_q2d(timeBase)
                            : frameDurSec;
                        if (durSec <= 0) durSec = frameDurSec;

                        lastPts = ptsSec;
                        EnqueueFrame(decoded, ptsSec, durSec, forceConvert);
                    }
                    return true;
                }

                while (_running)
                {
                    pkt.Unref();
                    var r = fmt.ReadFrame(pkt);
                    if (r == CodecResult.EOF)
                    {
                        try { codec.SendPacket(null!); } catch { }
                        Drain(forceConvert: true);
                        break;
                    }
                    if (r != CodecResult.Success)
                    {
                        throw new InvalidDataException($"ReadFrame returned unexpected result {r}.");
                    }

                    if (pkt.StreamIndex != videoIdx)
                        continue;

                    codec.SendPacket(pkt);
                    Drain(forceConvert: false);
                }
            }
            catch (Exception ex)
            {
                lock (_queueLock)
                {
                    _fatalError = ex;
                    _itemAvailable.Set();
                }
            }
            finally
            {
                lock (_queueLock)
                {
                    _eof = true;
                    _itemAvailable.Set();
                }
                sws?.Dispose();
                bgra?.Dispose();
                decoded?.Dispose();
                pkt?.Dispose();
                codec?.Dispose();
                fmt?.Dispose();
            }
        }

        private PinnedFrameBuffer RotateBgraBuffer(PinnedFrameBuffer src, int rotationDegrees)
        {
            int sw = src.Width;
            int sh = src.Height;
            bool swap = rotationDegrees is 90 or 270;
            int dw = swap ? sh : sw;
            int dh = swap ? sw : sh;

            var dst = _pool.Rent(dw, dh, src.PtsSeconds, src.DurationSeconds, src.SnapshotVersion);
            uint* sPtr = (uint*)src.DataPtr;
            uint* dPtr = (uint*)dst.DataPtr;
            int sStridePx = src.Stride >> 2;
            int dStridePx = dst.Stride >> 2;

            // Matches Ffmpeg/ISO display_rotation counter-clockwise convention:
            // side_data.rotation = +90 -> rotate 90 CCW; +270 (-90) -> rotate 90 CW; +180 -> rotate 180.
            switch (rotationDegrees)
            {
                case 270: // 90 deg CW: (sx, sy) -> (dx = sh - 1 - sy, dy = sx)
                    for (int sy = 0; sy < sh; sy++)
                    {
                        uint* row = sPtr + sy * sStridePx;
                        int dx = sh - 1 - sy;
                        for (int sx = 0; sx < sw; sx++)
                            dPtr[sx * dStridePx + dx] = row[sx];
                    }
                    break;

                case 90: // 90 deg CCW: (sx, sy) -> (dx = sy, dy = sw - 1 - sx)
                    for (int sy = 0; sy < sh; sy++)
                    {
                        uint* row = sPtr + sy * sStridePx;
                        for (int sx = 0; sx < sw; sx++)
                            dPtr[(sw - 1 - sx) * dStridePx + sy] = row[sx];
                    }
                    break;

                case 180:
                    for (int sy = 0; sy < sh; sy++)
                    {
                        uint* sRow = sPtr + sy * sStridePx;
                        uint* dRow = dPtr + (dh - 1 - sy) * dStridePx;
                        for (int sx = 0; sx < sw; sx++)
                            dRow[dw - 1 - sx] = sRow[sx];
                    }
                    break;
            }

            return dst;
        }

        private static bool IsFullRangePixelFormat(AVPixelFormat fmt) =>
            fmt is AVPixelFormat.Yuvj420p or AVPixelFormat.Yuvj422p or AVPixelFormat.Yuvj444p or AVPixelFormat.Yuvj440p;

        private static bool ConfigureSwsColorspace(VideoFrameConverter sws, int cs, int srcRange)
        {
            try
            {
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

        public void Dispose()
        {
            if (!_running) return;
            _running = false;
            _spaceAvailable.Set();
            _itemAvailable.Set();
            if (_started && _worker.IsAlive)
                _worker.Join(TimeSpan.FromSeconds(2));

            lock (_queueLock)
            {
                while (_bufferQueue.Count > 0)
                    _bufferQueue.Dequeue().Release();
                _lastDelivered?.Release();
                _lastDelivered = null;
            }
            _itemAvailable.Dispose();
            _spaceAvailable.Dispose();
        }
    }
}
