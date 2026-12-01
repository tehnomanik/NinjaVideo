using System.Runtime.InteropServices;

namespace NinjaVideo.Media;

/// <summary>
/// Unmanaged, 64-byte-aligned BGRA frame buffer invisible to the .NET GC (0 LOH churn).
/// Reference-counted so frames in-flight during compositing are never recycled prematurely.
/// </summary>
public sealed unsafe class PinnedFrameBuffer
{
    private readonly GlobalFramePool _owner;
    private int _refCount;
    private int _disposed;

    internal PinnedFrameBuffer(GlobalFramePool owner, int width, int height, nint ptr, int stride)
    {
        _owner = owner;
        Width = width;
        Height = height;
        Stride = stride;
        ByteSize = (long)stride * height;
        DataPtr = ptr;
        _refCount = 1;
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public long ByteSize { get; }
    public nint DataPtr { get; private set; }

    public double PtsSeconds { get; internal set; }
    public double DurationSeconds { get; internal set; }
    public long SnapshotVersion { get; internal set; }

    public bool TryAddRef()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _refCount);
            if (cur <= 0 || Volatile.Read(ref _disposed) != 0)
                return false;
            if (Interlocked.CompareExchange(ref _refCount, cur + 1, cur) == cur)
                return true;
        }
    }

    public void Release()
    {
        int remaining = Interlocked.Decrement(ref _refCount);
        if (remaining == 0)
        {
            _owner.RecycleOrFree(this);
        }
    }

    internal void ResetForReuse(double ptsSeconds, double durationSeconds, long snapshotVersion)
    {
        PtsSeconds = ptsSeconds;
        DurationSeconds = durationSeconds;
        SnapshotVersion = snapshotVersion;
        Volatile.Write(ref _refCount, 1);
    }

    internal void FreeNative()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && DataPtr != 0)
        {
            NativeMemory.AlignedFree((void*)DataPtr);
            DataPtr = 0;
        }
    }
}

/// <summary>
/// Enforces the 256 MB global frame budget with cross-decoder LRU eviction and native buffer recycling.
/// All external eviction callbacks and buffer releases execute outside the pool lock to avoid lock-ordering cycles.
/// </summary>
public sealed unsafe class GlobalFramePool : IDisposable
{
    public const long DefaultBudgetBytes = 256L * 1024 * 1024; // 256 MB

    private readonly long _budgetBytes;
    private readonly object _lock = new();
    private readonly LinkedList<LruNode> _globalLru = new();
    private readonly Dictionary<(int W, int H), Stack<PinnedFrameBuffer>> _freeLists = new();
    private long _liveBytes;
    private bool _disposed;

    public sealed class LruNode
    {
        public required Guid DecoderId { get; init; }
        public required PinnedFrameBuffer Buffer { get; init; }
        public required Action<PinnedFrameBuffer> EvictFromDecoder { get; init; }
        internal LinkedListNode<LruNode>? ListNode;
    }

    public GlobalFramePool(long budgetBytes = DefaultBudgetBytes)
    {
        _budgetBytes = Math.Max(16L * 1024 * 1024, budgetBytes);
    }

    public long BudgetBytes => _budgetBytes;

    public long LiveBytes
    {
        get { lock (_lock) return _liveBytes; }
    }

    public PinnedFrameBuffer Rent(int width, int height, double ptsSeconds, double durationSeconds, long snapshotVersion)
    {
        int stride = width * 4;
        long needed = (long)stride * height;
        long targetMax = Math.Max(0, _budgetBytes - needed);

        EvictOutsideLock(targetMax);

        lock (_lock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(GlobalFramePool));

            if (_freeLists.TryGetValue((width, height), out var stack) && stack.Count > 0)
            {
                var reused = stack.Pop();
                reused.ResetForReuse(ptsSeconds, durationSeconds, snapshotVersion);
                return reused;
            }

            _liveBytes += needed;
        }

        nint ptr = (nint)NativeMemory.AlignedAlloc((nuint)needed, 64);
        return new PinnedFrameBuffer(this, width, height, ptr, stride)
        {
            PtsSeconds = ptsSeconds,
            DurationSeconds = durationSeconds,
            SnapshotVersion = snapshotVersion
        };
    }

    public LruNode RegisterCachedFrame(Guid decoderId, PinnedFrameBuffer buffer, Action<PinnedFrameBuffer> evictFromDecoder)
    {
        var item = new LruNode
        {
            DecoderId = decoderId,
            Buffer = buffer,
            EvictFromDecoder = evictFromDecoder
        };

        lock (_lock)
        {
            if (_disposed) return item;
            var node = new LinkedListNode<LruNode>(item);
            item.ListNode = node;
            _globalLru.AddFirst(node);
        }

        EvictOutsideLock(_budgetBytes);
        return item;
    }

    public void TouchCachedFrame(LruNode? item)
    {
        if (item is null) return;
        lock (_lock)
        {
            if (item.ListNode is not null && item.ListNode.List == _globalLru)
            {
                _globalLru.Remove(item.ListNode);
                _globalLru.AddFirst(item.ListNode);
            }
        }
    }

    public void RemoveFromLru(LruNode? item)
    {
        if (item is null) return;
        lock (_lock)
        {
            if (item.ListNode is not null && item.ListNode.List == _globalLru)
            {
                _globalLru.Remove(item.ListNode);
                item.ListNode = null;
            }
        }
    }

    internal void RecycleOrFree(PinnedFrameBuffer buffer)
    {
        bool freeNow = false;
        lock (_lock)
        {
            if (_disposed || _liveBytes > _budgetBytes)
            {
                _liveBytes = Math.Max(0, _liveBytes - buffer.ByteSize);
                freeNow = true;
            }
            else
            {
                if (!_freeLists.TryGetValue((buffer.Width, buffer.Height), out var stack))
                {
                    stack = new Stack<PinnedFrameBuffer>();
                    _freeLists[(buffer.Width, buffer.Height)] = stack;
                }

                if (stack.Count >= 64)
                {
                    _liveBytes = Math.Max(0, _liveBytes - buffer.ByteSize);
                    freeNow = true;
                }
                else
                {
                    stack.Push(buffer);
                }
            }
        }

        if (freeNow)
        {
            buffer.FreeNative();
        }
    }

    private void EvictOutsideLock(long targetMaxBytes)
    {
        while (true)
        {
            List<LruNode>? victims = null;
            List<PinnedFrameBuffer>? toFree = null;

            lock (_lock)
            {
                if (_disposed || _liveBytes <= targetMaxBytes)
                    return;

                // First trim any idle buffers sitting in free-lists
                foreach (var stack in _freeLists.Values)
                {
                    while (_liveBytes > targetMaxBytes && stack.Count > 0)
                    {
                        var idle = stack.Pop();
                        _liveBytes = Math.Max(0, _liveBytes - idle.ByteSize);
                        toFree ??= new List<PinnedFrameBuffer>();
                        toFree.Add(idle);
                    }
                    if (_liveBytes <= targetMaxBytes) break;
                }

                // Collect LRU victims to evict outside lock
                long projectedBytes = _liveBytes;
                while (projectedBytes > targetMaxBytes && _globalLru.Last is not null)
                {
                    var node = _globalLru.Last;
                    _globalLru.RemoveLast();
                    node.Value.ListNode = null;
                    victims ??= new List<LruNode>();
                    victims.Add(node.Value);
                    projectedBytes -= node.Value.Buffer.ByteSize;
                }
            }

            if (toFree is not null)
            {
                foreach (var b in toFree)
                    b.FreeNative();
            }

            if (victims is null || victims.Count == 0)
                return;

            // Invoke decoder callbacks and release buffers strictly OUTSIDE _lock
            foreach (var v in victims)
            {
                try { v.EvictFromDecoder(v.Buffer); } catch { }
                v.Buffer.Release();
            }
        }
    }

    public void Dispose()
    {
        List<LruNode> lruNodes;
        List<PinnedFrameBuffer> freeBuffers = new();

        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;

            lruNodes = new List<LruNode>(_globalLru.Count);
            while (_globalLru.Last is not null)
            {
                var node = _globalLru.Last;
                _globalLru.RemoveLast();
                node.Value.ListNode = null;
                lruNodes.Add(node.Value);
            }

            foreach (var stack in _freeLists.Values)
            {
                while (stack.Count > 0)
                {
                    var b = stack.Pop();
                    _liveBytes = Math.Max(0, _liveBytes - b.ByteSize);
                    freeBuffers.Add(b);
                }
            }
            _freeLists.Clear();
        }

        foreach (var v in lruNodes)
        {
            try { v.EvictFromDecoder(v.Buffer); } catch { }
            v.Buffer.Release();
        }

        foreach (var b in freeBuffers)
            b.FreeNative();
    }
}
