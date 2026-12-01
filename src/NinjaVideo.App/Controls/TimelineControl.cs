using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using NinjaVideo.Core;
using NinjaVideo.Media;

namespace NinjaVideo.App.Controls;

public interface ITimelineEditHost
{
    void BeginTransaction(string title);
    void PreviewMoveClip(Guid clipId, Guid targetTrackId, TimeCode newTrackStart, bool ripple);
    void PreviewTrimClip(Guid clipId, bool trimLeftEdge, TimeCode delta, bool ripple);
    void PreviewSetClipFades(Guid clipId, TimeCode fadeIn, TimeCode fadeOut);
    void CommitTransaction();
    void CancelTransaction();
}

/// <summary>
/// Single-pass virtualized custom-drawn timeline canvas (no per-clip child controls).
/// Supports virtualization, filmstrip thumbnails, waveforms, fades, snapping, drag-move,
/// edge-trim (ripple/gap), fade handle drag, scrub, zoom/pan, and ESC transaction cancel.
/// </summary>
public sealed class TimelineControl : Control
{
    public const double RulerHeight = 28.0;
    public const double SubPixelThresholdPx = 32.0;
    public const double SnapThresholdPx = 8.0;

    public static readonly StyledProperty<TimelineDocument> DocumentProperty =
        AvaloniaProperty.Register<TimelineControl, TimelineDocument>(
            nameof(Document),
            TimelineDocument.CreateDefault());

    public static readonly StyledProperty<TimeCode> PlayheadProperty =
        AvaloniaProperty.Register<TimelineControl, TimeCode>(
            nameof(Playhead),
            TimeCode.Zero,
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<double> PixelsPerFrameProperty =
        AvaloniaProperty.Register<TimelineControl, double>(
            nameof(PixelsPerFrame),
            2.0,
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<double> ScrollOffsetSecondsProperty =
        AvaloniaProperty.Register<TimelineControl, double>(
            nameof(ScrollOffsetSeconds),
            0.0,
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<Guid?> SelectedClipIdProperty =
        AvaloniaProperty.Register<TimelineControl, Guid?>(
            nameof(SelectedClipId),
            null,
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<bool> IsSnapEnabledProperty =
        AvaloniaProperty.Register<TimelineControl, bool>(
            nameof(IsSnapEnabled),
            true);

    public static readonly StyledProperty<bool> IsRippleModeProperty =
        AvaloniaProperty.Register<TimelineControl, bool>(
            nameof(IsRippleMode),
            false);

    public static readonly StyledProperty<TimelineMediaCache?> MediaCacheProperty =
        AvaloniaProperty.Register<TimelineControl, TimelineMediaCache?>(
            nameof(MediaCache),
            null);

    public static readonly StyledProperty<double> VerticalScrollOffsetProperty =
        AvaloniaProperty.Register<TimelineControl, double>(
            nameof(VerticalScrollOffset),
            0.0,
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    // Static reused brushes & pens (zero Render allocations)
    private static readonly IBrush BgBrush = new SolidColorBrush(Color.Parse("#14161B"));
    private static readonly IBrush RulerBgBrush = new SolidColorBrush(Color.Parse("#1B1E25"));
    private static readonly IBrush LaneEvenBrush = new SolidColorBrush(Color.Parse("#181B21"));
    private static readonly IBrush LaneOddBrush = new SolidColorBrush(Color.Parse("#15181E"));
    private static readonly IBrush LaneLockedTintBrush = new SolidColorBrush(Color.Parse("#1AFFFFFF"));
    private static readonly IBrush LaneMutedTintBrush = new SolidColorBrush(Color.Parse("#22000000"));
    private static readonly IBrush VideoClipBrush = new SolidColorBrush(Color.Parse("#2E4F78"));
    private static readonly IBrush VideoMutedClipBrush = new SolidColorBrush(Color.Parse("#273B54"));
    private static readonly IBrush AudioClipBrush = new SolidColorBrush(Color.Parse("#256150"));
    private static readonly IBrush ImageClipBrush = new SolidColorBrush(Color.Parse("#5B4485"));
    private static readonly IBrush ClipHeaderBgBrush = new SolidColorBrush(Color.Parse("#55000000"));
    private static readonly IBrush FadeShadeBrush = new SolidColorBrush(Color.Parse("#880B0D12"));
    private static readonly IBrush WaveformBrush = new SolidColorBrush(Color.Parse("#8CE4C2"));
    private static readonly IBrush WaveformPenBrush = new SolidColorBrush(Color.Parse("#6BD1AC"));
    private static readonly IBrush TransitionBrush = new SolidColorBrush(Color.Parse("#B3F5B041"));
    private static readonly IBrush EmptyHintBrush = new SolidColorBrush(Color.Parse("#6E7787"));
    private static readonly IBrush TickTextBrush = new SolidColorBrush(Color.Parse("#9AA4B5"));
    private static readonly IBrush ClipLabelBrush = new SolidColorBrush(Color.Parse("#F0F4FA"));
    private static readonly IBrush BadgeBgBrush = new SolidColorBrush(Color.Parse("#AA181C24"));
    private static readonly IBrush BadgeTextBrush = new SolidColorBrush(Color.Parse("#F5B041"));
    private static readonly IBrush SnapGuideBrush = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IBrush SelectionHandleBrush = new SolidColorBrush(Color.Parse("#FFD166"));
    private static readonly IBrush PlayheadBrush = new SolidColorBrush(Color.Parse("#F55D3E"));
    private static readonly IBrush ScrubShadowBrush = new SolidColorBrush(Color.Parse("#38FFFFFF"));

    private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.Parse("#232732")), 1);
    private static readonly IPen MajorTickPen = new Pen(new SolidColorBrush(Color.Parse("#586173")), 1);
    private static readonly IPen MinorTickPen = new Pen(new SolidColorBrush(Color.Parse("#343A47")), 1);
    private static readonly IPen RulerBorderPen = new Pen(new SolidColorBrush(Color.Parse("#2C313C")), 1);
    private static readonly IPen ClipBorderPen = new Pen(new SolidColorBrush(Color.Parse("#4C6280")), 1);
    private static readonly IPen SelectedClipPen = new Pen(new SolidColorBrush(Color.Parse("#63B3FF")), 2);
    private static readonly IPen TrimHoverPen = new Pen(SelectionHandleBrush, 3);
    private static readonly IPen SnapGuidePen = new Pen(SnapGuideBrush, 1.5);
    private static readonly IPen WaveformStrokePen = new Pen(WaveformPenBrush, 1.2);
    private static readonly IPen PlayheadPen = new Pen(PlayheadBrush, 1.5);
    private static readonly IPen ScrubShadowPen = new Pen(ScrubShadowBrush, 1);

    private static readonly Typeface MonoTypeface = new("Consolas, Menlo, monospace");
    private static readonly Typeface UiTypeface = Typeface.Default;

    private static readonly Geometry PlayheadHandleGeometry = new PolylineGeometry(
        [
            new Point(-6, 2),
            new Point(6, 2),
            new Point(6, 12),
            new Point(0, 19),
            new Point(-6, 12)
        ],
        isFilled: true);

    private static readonly Geometry SnapDiamondGeometry = new PolylineGeometry(
        [
            new Point(0, RulerHeight - 6),
            new Point(5, RulerHeight),
            new Point(0, RulerHeight + 6),
            new Point(-5, RulerHeight)
        ],
        isFilled: true);

    private static readonly Geometry FadeInUnitTriangle = new PolylineGeometry(
        [new Point(0, 0), new Point(1, 0), new Point(0, 1)],
        isFilled: true);

    private static readonly Geometry FadeOutUnitTriangle = new PolylineGeometry(
        [new Point(0, 0), new Point(-1, 0), new Point(0, 1)],
        isFilled: true);

    private const int MaxTextCacheEntries = 256;
    private const int MaxWaveformGeometryEntries = 128;

    private readonly record struct WaveformGeoKey(
        Guid ClipId,
        long SourceInFlicks,
        long LengthFlicks,
        int GainMilli,
        int ClipX,
        int ClipW,
        int ClipH,
        int PpsMilli);

    private enum HitKind
    {
        None,
        Ruler,
        ClipBody,
        ClipEdgeL,
        ClipEdgeR,
        ClipFadeL,
        ClipFadeR,
        EmptyTrack
    }

    private enum DragMode
    {
        None,
        Scrub,
        Pan,
        MoveClip,
        TrimLeft,
        TrimRight,
        FadeIn,
        FadeOut
    }

    private readonly Dictionary<Guid, Clip[]> _clipsByTrack = new();
    private readonly Dictionary<Guid, MediaAsset> _assetsById = new();
    private readonly Dictionary<Guid, Track> _tracksById = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, FormattedText Text)>> _textCache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, FormattedText Text)> _textLru = new();
    private readonly Dictionary<WaveformGeoKey, LinkedListNode<(WaveformGeoKey Key, StreamGeometry Geo)>> _waveformGeoCache = new();
    private readonly LinkedList<(WaveformGeoKey Key, StreamGeometry Geo)> _waveformGeoLru = new();

    private DragMode _dragMode;
    private HitKind _hoverKind;
    private Guid? _hoverClipId;
    private double? _hoverPointerX;
    private TimeCode? _snapGuideTime;

    // Active drag state
    private double _dragStartX;
    private double _dragStartY;
    private double _panStartScrollSec;
    private Clip? _dragInitialClip;
    private MediaAsset? _dragAsset;
    private Track? _dragInitialTrack;
    private TimeCode[] _dragSnapCandidates = Array.Empty<TimeCode>();
    private bool _dragTransactionOpen;

    static TimelineControl()
    {
        AffectsRender<TimelineControl>(
            DocumentProperty,
            PlayheadProperty,
            PixelsPerFrameProperty,
            ScrollOffsetSecondsProperty,
            SelectedClipIdProperty,
            IsSnapEnabledProperty,
            IsRippleModeProperty,
            VerticalScrollOffsetProperty);
    }

    public TimelineControl()
    {
        ClipToBounds = true;
        Focusable = true;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        RebuildDocumentIndex(Document);
    }

    public ITimelineEditHost? EditHost { get; set; }

    public event Action<Guid, Guid, TimeCode>? AssetDropped;
    public event Action? ScrubStarted;
    public event Action<TimeCode>? Scrubbed;
    public event Action? ScrubEnded;
    public event Action<Guid?, Guid, TimeCode, PointerPressedEventArgs>? ContextMenuRequested;

    public TimelineDocument Document
    {
        get => GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    public TimeCode Playhead
    {
        get => GetValue(PlayheadProperty);
        set => SetValue(PlayheadProperty, value);
    }

    public double PixelsPerFrame
    {
        get => GetValue(PixelsPerFrameProperty);
        set => SetValue(PixelsPerFrameProperty, Math.Clamp(value, 0.02, 8.0));
    }

    public double ScrollOffsetSeconds
    {
        get => GetValue(ScrollOffsetSecondsProperty);
        set => SetValue(ScrollOffsetSecondsProperty, Math.Max(0.0, value));
    }

    public Guid? SelectedClipId
    {
        get => GetValue(SelectedClipIdProperty);
        set => SetValue(SelectedClipIdProperty, value);
    }

    public bool IsSnapEnabled
    {
        get => GetValue(IsSnapEnabledProperty);
        set => SetValue(IsSnapEnabledProperty, value);
    }

    public bool IsRippleMode
    {
        get => GetValue(IsRippleModeProperty);
        set => SetValue(IsRippleModeProperty, value);
    }

    public TimelineMediaCache? MediaCache
    {
        get => GetValue(MediaCacheProperty);
        set => SetValue(MediaCacheProperty, value);
    }

    public double VerticalScrollOffset
    {
        get => GetValue(VerticalScrollOffsetProperty);
        set => SetValue(VerticalScrollOffsetProperty, Math.Max(0.0, value));
    }

    public bool HasActiveDrag => _dragMode != DragMode.None;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DocumentProperty)
        {
            RebuildDocumentIndex(Document);
        }
        else if (change.Property == MediaCacheProperty)
        {
            if (change.OldValue is TimelineMediaCache oldCache)
                oldCache.AssetVisualReady -= OnMediaVisualReady;
            if (change.NewValue is TimelineMediaCache newCache)
                newCache.AssetVisualReady += OnMediaVisualReady;
        }
    }

    private void OnMediaVisualReady()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _waveformGeoCache.Clear();
            _waveformGeoLru.Clear();
            InvalidateVisual();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void RebuildDocumentIndex(TimelineDocument doc)
    {
        _clipsByTrack.Clear();
        _assetsById.Clear();
        _tracksById.Clear();

        foreach (var a in doc.Assets)
            _assetsById[a.Id] = a;

        var temp = new Dictionary<Guid, List<Clip>>(doc.Tracks.Length);
        foreach (var t in doc.Tracks)
        {
            _tracksById[t.Id] = t;
            temp[t.Id] = new List<Clip>();
        }

        foreach (var c in doc.Clips)
        {
            if (temp.TryGetValue(c.TrackId, out var list))
                list.Add(c);
        }

        foreach (var kv in temp)
        {
            kv.Value.Sort((a, b) => a.TrackStart.Flicks.CompareTo(b.TrackStart.Flicks));
            _clipsByTrack[kv.Key] = kv.Value.ToArray();
        }
    }

    private double PixelsPerSecond => PixelsPerFrame * Document.Settings.Fps.ToDouble();

    private double TimeToX(TimeCode t) => (t.Seconds - ScrollOffsetSeconds) * PixelsPerSecond;

    private TimeCode XToQuantizedTime(double x)
    {
        double sec = Math.Max(0.0, ScrollOffsetSeconds + (x / PixelsPerSecond));
        return TimeCode.FromSeconds(sec).QuantizeToFrameGrid(Document.Settings.Fps);
    }

    public bool CancelActiveGesture()
    {
        if (_dragMode == DragMode.None)
            return false;

        bool wasScrub = _dragMode == DragMode.Scrub;
        if (_dragTransactionOpen)
        {
            EditHost?.CancelTransaction();
            _dragTransactionOpen = false;
        }

        _dragMode = DragMode.None;
        _dragInitialClip = null;
        _dragAsset = null;
        _dragInitialTrack = null;
        _snapGuideTime = null;
        Cursor = Cursor.Default;

        if (wasScrub)
            ScrubEnded?.Invoke();

        InvalidateVisual();
        return true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && CancelActiveGesture())
        {
            e.Handled = true;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var pt = e.GetCurrentPoint(this);
        var pos = pt.Position;

        if (pt.Properties.IsMiddleButtonPressed)
        {
            _dragMode = DragMode.Pan;
            _dragStartX = pos.X;
            _panStartScrollSec = ScrollOffsetSeconds;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        var hit = HitTest(pos, out var hitClip, out var hitTrack);

        if (pt.Properties.IsRightButtonPressed)
        {
            if (hitClip is not null)
                SelectedClipId = hitClip.Id;
            var t = XToQuantizedTime(pos.X);
            ContextMenuRequested?.Invoke(hitClip?.Id, hitTrack?.Id ?? Guid.Empty, t, e);
            e.Handled = true;
            return;
        }

        if (!pt.Properties.IsLeftButtonPressed) return;

        if (hit == HitKind.Ruler || hit == HitKind.EmptyTrack || hit == HitKind.None)
        {
            if (hit != HitKind.Ruler)
                SelectedClipId = null;

            _dragMode = DragMode.Scrub;
            ScrubStarted?.Invoke();
            var t = XToQuantizedTime(pos.X);
            Playhead = t;
            Scrubbed?.Invoke(t);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (hitClip is null || hitTrack is null) return;

        SelectedClipId = hitClip.Id;

        if (hitTrack.Locked || EditHost is null)
        {
            e.Handled = true;
            return;
        }

        _dragInitialClip = hitClip;
        _dragInitialTrack = hitTrack;
        _assetsById.TryGetValue(hitClip.AssetId, out _dragAsset);
        _dragStartX = pos.X;
        _dragStartY = pos.Y;
        _snapGuideTime = null;

        bool ripple = IsRippleMode ^ e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        switch (hit)
        {
            case HitKind.ClipEdgeL:
                _dragMode = DragMode.TrimLeft;
                EditHost.BeginTransaction("Trim clip");
                _dragTransactionOpen = true;
                _dragSnapCandidates = CollectSnapCandidates(hitClip.Id, ripple ? hitClip : null);
                break;

            case HitKind.ClipEdgeR:
                _dragMode = DragMode.TrimRight;
                EditHost.BeginTransaction("Trim clip");
                _dragTransactionOpen = true;
                _dragSnapCandidates = CollectSnapCandidates(hitClip.Id, ripple ? hitClip : null);
                break;

            case HitKind.ClipFadeL:
                _dragMode = DragMode.FadeIn;
                EditHost.BeginTransaction("Adjust fade in");
                _dragTransactionOpen = true;
                break;

            case HitKind.ClipFadeR:
                _dragMode = DragMode.FadeOut;
                EditHost.BeginTransaction("Adjust fade out");
                _dragTransactionOpen = true;
                break;

            case HitKind.ClipBody:
                _dragMode = DragMode.MoveClip;
                EditHost.BeginTransaction("Move clip");
                _dragTransactionOpen = true;
                _dragSnapCandidates = CollectSnapCandidates(hitClip.Id, ripple ? hitClip : null);
                break;
        }

        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);

        if (_dragMode == DragMode.Pan)
        {
            double dx = pos.X - _dragStartX;
            ScrollOffsetSeconds = Math.Max(0.0, _panStartScrollSec - (dx / PixelsPerSecond));
            e.Handled = true;
            return;
        }

        if (_dragMode == DragMode.Scrub)
        {
            var t = XToQuantizedTime(pos.X);
            Playhead = t;
            Scrubbed?.Invoke(t);
            e.Handled = true;
            return;
        }

        if (_dragMode != DragMode.None && _dragInitialClip is not null && EditHost is not null)
        {
            double pps = PixelsPerSecond;
            double deltaSec = (pos.X - _dragStartX) / pps;
            var fps = Document.Settings.Fps;
            bool snapActive = IsSnapEnabled && !e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            bool ripple = IsRippleMode ^ e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var threshold = TimeCode.FromSeconds(SnapThresholdPx / pps);
            var orig = _dragInitialClip;

            try
            {
                switch (_dragMode)
                {
                    case DragMode.MoveClip:
                    {
                        var desiredStart = TimeCode.Max(TimeCode.Zero, orig.TrackStart + TimeCode.FromSeconds(deltaSec)).QuantizeToFrameGrid(fps);
                        Guid targetTrackId = ResolveCompatibleTrackId(pos.Y, _dragAsset, orig.TrackId);

                        _snapGuideTime = null;
                        if (snapActive)
                        {
                            var snapStart = TimelineSnapping.Snap(desiredStart, _dragSnapCandidates, threshold);
                            var desiredEnd = desiredStart + orig.Length;
                            var snapEnd = TimelineSnapping.Snap(desiredEnd, _dragSnapCandidates, threshold);

                            long distStart = snapStart.DidSnap ? Math.Abs(snapStart.SnappedTime.Flicks - desiredStart.Flicks) : long.MaxValue;
                            long distEnd = snapEnd.DidSnap ? Math.Abs(snapEnd.SnappedTime.Flicks - desiredEnd.Flicks) : long.MaxValue;

                            if (distStart <= distEnd && snapStart.DidSnap)
                            {
                                desiredStart = snapStart.SnappedTime;
                                _snapGuideTime = snapStart.MatchedCandidate;
                            }
                            else if (snapEnd.DidSnap)
                            {
                                desiredStart = TimeCode.Max(TimeCode.Zero, snapEnd.SnappedTime - orig.Length);
                                _snapGuideTime = snapEnd.MatchedCandidate;
                            }
                        }

                        EditHost.PreviewMoveClip(orig.Id, targetTrackId, desiredStart, ripple);
                        break;
                    }

                    case DragMode.TrimLeft:
                    {
                        var desiredLeft = TimeCode.Max(TimeCode.Zero, orig.TrackStart + TimeCode.FromSeconds(deltaSec)).QuantizeToFrameGrid(fps);
                        _snapGuideTime = null;
                        if (snapActive)
                        {
                            var snap = TimelineSnapping.Snap(desiredLeft, _dragSnapCandidates, threshold);
                            if (snap.DidSnap)
                            {
                                desiredLeft = snap.SnappedTime;
                                _snapGuideTime = snap.MatchedCandidate;
                            }
                        }
                        var delta = desiredLeft - orig.TrackStart;
                        EditHost.PreviewTrimClip(orig.Id, trimLeftEdge: true, delta, ripple);
                        break;
                    }

                    case DragMode.TrimRight:
                    {
                        var desiredRight = TimeCode.Max(TimeCode.Zero, orig.TrackEnd + TimeCode.FromSeconds(deltaSec)).QuantizeToFrameGrid(fps);
                        _snapGuideTime = null;
                        if (snapActive)
                        {
                            var snap = TimelineSnapping.Snap(desiredRight, _dragSnapCandidates, threshold);
                            if (snap.DidSnap)
                            {
                                desiredRight = snap.SnappedTime;
                                _snapGuideTime = snap.MatchedCandidate;
                            }
                        }
                        var delta = desiredRight - orig.TrackEnd;
                        EditHost.PreviewTrimClip(orig.Id, trimLeftEdge: false, delta, ripple);
                        break;
                    }

                    case DragMode.FadeIn:
                    {
                        var nextFadeIn = TimeCode.Clamp(
                            (orig.FadeIn + TimeCode.FromSeconds(deltaSec)).QuantizeToFrameGrid(fps),
                            TimeCode.Zero,
                            orig.Length - orig.FadeOut);
                        EditHost.PreviewSetClipFades(orig.Id, nextFadeIn, orig.FadeOut);
                        break;
                    }

                    case DragMode.FadeOut:
                    {
                        var nextFadeOut = TimeCode.Clamp(
                            (orig.FadeOut - TimeCode.FromSeconds(deltaSec)).QuantizeToFrameGrid(fps),
                            TimeCode.Zero,
                            orig.Length - orig.FadeIn);
                        EditHost.PreviewSetClipFades(orig.Id, orig.FadeIn, nextFadeOut);
                        break;
                    }
                }
            }
            catch
            {
                // Transient invariant violation mid-drag stays safely clamped at last valid preview
            }

            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // Hover tracking for cursor, trim handles, and scrub shadow
        var nextHit = HitTest(pos, out var hoverClip, out var hoverTrack);
        _hoverKind = nextHit;
        _hoverClipId = hoverClip?.Id;
        _hoverPointerX = (nextHit == HitKind.Ruler || nextHit == HitKind.EmptyTrack) ? pos.X : null;

        bool canEditHover = hoverTrack is null || !hoverTrack.Locked;
        Cursor = !canEditHover ? Cursor.Default : nextHit switch
        {
            HitKind.ClipEdgeL or HitKind.ClipEdgeR or HitKind.ClipFadeL or HitKind.ClipFadeR => new Cursor(StandardCursorType.SizeWestEast),
            HitKind.ClipBody => new Cursor(StandardCursorType.Hand),
            _ => Cursor.Default
        };

        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_dragMode == DragMode.None)
        {
            _hoverKind = HitKind.None;
            _hoverClipId = null;
            _hoverPointerX = null;
            Cursor = Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragMode == DragMode.None) return;

        bool wasScrubbing = _dragMode == DragMode.Scrub;
        if (_dragTransactionOpen)
        {
            EditHost?.CommitTransaction();
            _dragTransactionOpen = false;
        }

        _dragMode = DragMode.None;
        _dragInitialClip = null;
        _dragAsset = null;
        _dragInitialTrack = null;
        _snapGuideTime = null;
        e.Pointer.Capture(null);

        if (wasScrubbing)
            ScrubEnded?.Invoke();

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var pos = e.GetPosition(this);

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            double oldPps = PixelsPerSecond;
            double pointerTime = ScrollOffsetSeconds + (pos.X / oldPps);
            double factor = e.Delta.Y > 0 ? 1.2 : (1.0 / 1.2);
            PixelsPerFrame = Math.Clamp(PixelsPerFrame * factor, 0.02, 8.0);
            double newPps = PixelsPerSecond;
            ScrollOffsetSeconds = Math.Max(0.0, pointerTime - (pos.X / newPps));
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            double maxV = GetMaxVerticalScroll();
            VerticalScrollOffset = Math.Clamp(VerticalScrollOffset - e.Delta.Y * 28.0, 0.0, maxV);
            e.Handled = true;
        }
        else
        {
            double deltaPixels = (e.Delta.Y != 0 ? -e.Delta.Y : -e.Delta.X) * 60.0;
            ScrollOffsetSeconds = Math.Max(0.0, ScrollOffsetSeconds + (deltaPixels / PixelsPerSecond));
            e.Handled = true;
        }
    }

    private double GetMaxVerticalScroll()
    {
        double totalTracksH = 0.0;
        foreach (var t in Document.Tracks)
            totalTracksH += t.HeightPx;
        double viewportH = Math.Max(0.0, Bounds.Height - RulerHeight);
        return Math.Max(0.0, totalTracksH - viewportH);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.Data.Contains("NinjaVideo.AssetId"))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (e.Data.Get("NinjaVideo.AssetId") is string idStr && Guid.TryParse(idStr, out var assetId))
        {
            var pos = e.GetPosition(this);
            var dropTime = XToQuantizedTime(pos.X);
            var trackId = HitTestTrackId(pos.Y);
            AssetDropped?.Invoke(assetId, trackId, dropTime);
            e.Handled = true;
        }
    }

    private HitKind HitTest(Point pos, out Clip? hitClip, out Track? hitTrack)
    {
        hitClip = null;
        hitTrack = null;

        if (pos.Y < RulerHeight)
            return HitKind.Ruler;

        double curY = RulerHeight - VerticalScrollOffset;
        foreach (var track in Document.Tracks)
        {
            if (pos.Y >= curY && pos.Y < curY + track.HeightPx)
            {
                hitTrack = track;
                break;
            }
            curY += track.HeightPx;
        }

        if (hitTrack is null)
            return HitKind.None;

        if (!_clipsByTrack.TryGetValue(hitTrack.Id, out var clips) || clips.Length == 0)
            return HitKind.EmptyTrack;

        double timeSec = ScrollOffsetSeconds + (pos.X / PixelsPerSecond);
        int idx = BinarySearchFirstIntersecting(clips, timeSec - (10.0 / PixelsPerSecond));
        for (int i = idx; i < clips.Length; i++)
        {
            var c = clips[i];
            double x0 = TimeToX(c.TrackStart);
            double x1 = TimeToX(c.TrackEnd);
            if (x0 > pos.X + 8.0) break;
            if (pos.X >= x0 - 3.0 && pos.X <= x1 + 3.0)
            {
                hitClip = c;
                double w = x1 - x0;
                double edgeZone = Math.Min(6.0, Math.Max(2.5, w * 0.2));

                if (w >= 40.0 && pos.Y <= curY + 18.0)
                {
                    double fadeInX = x0 + Math.Min(w * 0.45, c.FadeIn.Seconds * PixelsPerSecond);
                    double fadeOutX = x1 - Math.Min(w * 0.45, c.FadeOut.Seconds * PixelsPerSecond);
                    if ((c.FadeIn > TimeCode.Zero || SelectedClipId == c.Id) && Math.Abs(pos.X - fadeInX) <= 6.0 && pos.X >= x0 + 2.0)
                        return HitKind.ClipFadeL;
                    if ((c.FadeOut > TimeCode.Zero || SelectedClipId == c.Id) && Math.Abs(pos.X - fadeOutX) <= 6.0 && pos.X <= x1 - 2.0)
                        return HitKind.ClipFadeR;
                }

                if (pos.X <= x0 + edgeZone)
                    return HitKind.ClipEdgeL;
                if (pos.X >= x1 - edgeZone)
                    return HitKind.ClipEdgeR;

                return HitKind.ClipBody;
            }
        }

        return HitKind.EmptyTrack;
    }

    private Guid HitTestTrackId(double y)
    {
        double curY = RulerHeight - VerticalScrollOffset;
        foreach (var track in Document.Tracks)
        {
            if (y >= curY && y < curY + track.HeightPx)
                return track.Id;
            curY += track.HeightPx;
        }
        return Document.Tracks.FirstOrDefault()?.Id ?? Guid.Empty;
    }

    private Guid ResolveCompatibleTrackId(double y, MediaAsset? asset, Guid fallbackTrackId)
    {
        TrackKind? requiredKind = asset?.Kind switch
        {
            MediaKind.Audio => TrackKind.Audio,
            MediaKind.Image => TrackKind.Video,
            MediaKind.Video => _tracksById.TryGetValue(fallbackTrackId, out var origTr) ? origTr.Kind : TrackKind.Video,
            _ => null
        };

        double curY = RulerHeight - VerticalScrollOffset;
        foreach (var track in Document.Tracks)
        {
            if (y >= curY && y < curY + track.HeightPx)
            {
                if (!track.Locked && (requiredKind is null || track.Kind == requiredKind.Value))
                    return track.Id;
                return fallbackTrackId;
            }
            curY += track.HeightPx;
        }
        return fallbackTrackId;
    }

    private TimeCode[] CollectSnapCandidates(Guid excludeClipId, Clip? excludeDownstreamFromClip)
    {
        var list = new List<TimeCode>(64) { TimeCode.Zero, Playhead };
        double visStart = Math.Max(0.0, ScrollOffsetSeconds - 10.0);
        double visEnd = ScrollOffsetSeconds + (Math.Max(400.0, Bounds.Width) / PixelsPerSecond) + 10.0;

        foreach (var c in Document.Clips)
        {
            if (c.Id == excludeClipId) continue;
            if (excludeDownstreamFromClip is not null &&
                c.TrackId == excludeDownstreamFromClip.TrackId &&
                c.TrackStart >= excludeDownstreamFromClip.TrackEnd)
            {
                continue;
            }

            if (c.TrackEnd.Seconds >= visStart && c.TrackStart.Seconds <= visEnd)
            {
                list.Add(c.TrackStart);
                list.Add(c.TrackEnd);
            }
        }

        foreach (var tr in Document.Transitions)
        {
            var left = Document.Clips.FirstOrDefault(c => c.Id == tr.LeftClipId);
            if (left is not null)
                list.Add(left.TrackEnd);
        }

        if (PixelsPerFrame >= 1.0)
        {
            double stepSec = ChooseMajorStepSeconds(PixelsPerSecond);
            double minorSec = stepSec / 5.0;
            long k0 = (long)Math.Floor(Math.Max(0.0, visStart) / minorSec);
            long k1 = (long)Math.Ceiling(visEnd / minorSec);
            var fps = Document.Settings.Fps;
            for (long k = k0; k <= k1 && k - k0 <= 250; k++)
            {
                if (k >= 0)
                    list.Add(TimeCode.FromSeconds(k * minorSec).QuantizeToFrameGrid(fps));
            }
        }

        return list.ToArray();
    }

    private static int BinarySearchFirstIntersecting(Clip[] clips, double minEndSec)
    {
        int lo = 0;
        int hi = clips.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (clips[mid].TrackEnd.Seconds < minEndSec)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        double width = bounds.Width;
        double height = bounds.Height;
        if (width <= 0 || height <= 0) return;

        var doc = Document;
        var fps = doc.Settings.Fps;
        double pps = PixelsPerSecond;
        double startSec = ScrollOffsetSeconds;
        double endSec = startSec + (width / pps);

        // 1. Background & track lanes (clipped below RulerHeight)
        context.FillRectangle(BgBrush, new Rect(0, 0, width, height));

        double y = RulerHeight - VerticalScrollOffset;
        var trackRects = new Dictionary<Guid, Rect>(doc.Tracks.Length);
        var lanesViewport = new Rect(0, RulerHeight, width, Math.Max(0, height - RulerHeight));

        using (context.PushClip(lanesViewport))
        {
            for (int i = 0; i < doc.Tracks.Length; i++)
            {
                var track = doc.Tracks[i];
                var rect = new Rect(0, y, width, track.HeightPx);
                trackRects[track.Id] = rect;
                if (rect.Bottom >= RulerHeight && rect.Y <= height)
                {
                    context.FillRectangle(i % 2 == 0 ? LaneEvenBrush : LaneOddBrush, rect);
                    if (track.Muted)
                        context.FillRectangle(LaneMutedTintBrush, rect);
                    if (track.Locked)
                        context.FillRectangle(LaneLockedTintBrush, rect);
                    context.DrawLine(GridPen, new Point(0, y + track.HeightPx), new Point(width, y + track.HeightPx));
                }
                y += track.HeightPx;
            }
        }

        // 2. Adaptive ruler & vertical grid lines
        context.FillRectangle(RulerBgBrush, new Rect(0, 0, width, RulerHeight));
        context.DrawLine(RulerBorderPen, new Point(0, RulerHeight), new Point(width, RulerHeight));

        double majorStepSec = ChooseMajorStepSeconds(pps);
        double minorStepSec = majorStepSec / 5.0;

        long firstMinor = (long)Math.Floor(startSec / minorStepSec);
        long lastMinor = (long)Math.Ceiling(endSec / minorStepSec);

        for (long idx = firstMinor; idx <= lastMinor; idx++)
        {
            double tSec = idx * minorStepSec;
            if (tSec < 0) continue;
            double x = (tSec - startSec) * pps;
            if (x < -1 || x > width + 1) continue;

            bool isMajor = idx % 5 == 0;
            if (isMajor)
            {
                context.DrawLine(MajorTickPen, new Point(x, RulerHeight - 10), new Point(x, RulerHeight));
                context.DrawLine(GridPen, new Point(x, RulerHeight), new Point(x, height));

                var tc = TimeCode.FromSeconds(tSec).QuantizeToFrameGrid(fps);
                string tcStr = tc.ToTimecodeString(fps);
                context.DrawText(GetCachedText(tcStr, MonoTypeface, 10, TickTextBrush), new Point(x + 4, 4));
            }
            else
            {
                context.DrawLine(MinorTickPen, new Point(x, RulerHeight - 5), new Point(x, RulerHeight));
            }
        }

        // 3. Virtualized clips (binary search per track, clipped below RulerHeight)
        if (doc.Clips.Length > 0)
        {
            using (context.PushClip(lanesViewport))
            {
                var selectedId = SelectedClipId;
                foreach (var track in doc.Tracks)
                {
                    if (!trackRects.TryGetValue(track.Id, out var lane)) continue;
                    if (lane.Bottom < RulerHeight || lane.Y > height) continue;
                    if (!_clipsByTrack.TryGetValue(track.Id, out var clips) || clips.Length == 0) continue;

                    int firstIdx = BinarySearchFirstIntersecting(clips, startSec);
                    for (int ci = firstIdx; ci < clips.Length; ci++)
                    {
                        var clip = clips[ci];
                        if (clip.TrackStart.Seconds > endSec) break;

                        double x0 = TimeToX(clip.TrackStart);
                        double x1 = TimeToX(clip.TrackEnd);
                        double rawW = x1 - x0;

                        double drawX = Math.Max(0, x0);
                        double drawRight = Math.Min(width, x1);
                        double drawW = Math.Max(2, drawRight - drawX);
                        var clipRect = new Rect(drawX, lane.Y + 4, drawW, Math.Max(8, lane.Height - 8));

                        _assetsById.TryGetValue(clip.AssetId, out var asset);
                        var brush = asset?.Kind switch
                        {
                            MediaKind.Audio => AudioClipBrush,
                            MediaKind.Image => ImageClipBrush,
                            _ => clip.MuteSourceAudio ? VideoMutedClipBrush : VideoClipBrush
                        };

                        context.FillRectangle(brush, clipRect, 2.0f);

                        if (rawW >= SubPixelThresholdPx && drawW >= 8.0)
                        {
                            RenderClipContents(context, clip, asset, clipRect, x0, x1, pps);
                        }

                        bool isSelected = selectedId == clip.Id;
                        context.DrawRectangle(isSelected ? SelectedClipPen : ClipBorderPen, clipRect, 2.0f);

                        // Hover/selection trim edge highlights
                        if ((isSelected || _hoverClipId == clip.Id) && rawW >= 12.0)
                        {
                            if (_hoverClipId == clip.Id && _hoverKind == HitKind.ClipEdgeL && x0 >= -2 && x0 <= width + 2)
                                context.DrawLine(TrimHoverPen, new Point(x0 + 1.5, clipRect.Y + 1), new Point(x0 + 1.5, clipRect.Bottom - 1));
                            else if (_hoverClipId == clip.Id && _hoverKind == HitKind.ClipEdgeR && x1 >= -2 && x1 <= width + 2)
                                context.DrawLine(TrimHoverPen, new Point(x1 - 1.5, clipRect.Y + 1), new Point(x1 - 1.5, clipRect.Bottom - 1));
                        }
                    }
                }

                // 4. Transition brackets
                if (doc.Transitions.Length > 0)
                {
                    var clipsById = doc.Clips.ToDictionary(c => c.Id);
                    foreach (var tr in doc.Transitions)
                    {
                        if (!trackRects.TryGetValue(tr.TrackId, out var lane)) continue;
                        if (lane.Bottom < RulerHeight || lane.Y > height) continue;
                        if (!clipsById.TryGetValue(tr.LeftClipId, out var leftClip)) continue;
                        double cutX = TimeToX(leftClip.TrackEnd);
                        double halfW = (tr.Duration.Seconds * 0.5) * pps;
                        double tx0 = Math.Max(0, cutX - halfW);
                        double tx1 = Math.Min(width, cutX + halfW);
                        if (tx1 > tx0)
                        {
                            context.FillRectangle(TransitionBrush, new Rect(tx0, lane.Y + 4, tx1 - tx0, Math.Max(8, lane.Height - 8)), 2.0f);
                        }
                    }
                }
            }
        }
        else
        {
            var hint = GetCachedText("Drop media here or press Ctrl+I to begin", UiTypeface, 13, EmptyHintBrush);
            double hx = Math.Max(24, (width - hint.Width) * 0.5);
            double hy = RulerHeight + Math.Max(24, (height - RulerHeight - hint.Height) * 0.5);
            context.DrawText(hint, new Point(hx, hy));
        }

        // 5. Snapping guide (vertical line + diamond marker)
        if (_snapGuideTime.HasValue)
        {
            double sx = TimeToX(_snapGuideTime.Value);
            if (sx >= 0 && sx <= width)
            {
                context.DrawLine(SnapGuidePen, new Point(sx, 0), new Point(sx, height));
                using (context.PushTransform(Matrix.CreateTranslation(sx, 0)))
                {
                    context.DrawGeometry(SnapGuideBrush, null, SnapDiamondGeometry);
                }
            }
        }

        // 6. Hover scrub shadow
        if (_hoverPointerX.HasValue && _dragMode == DragMode.None)
        {
            double hx = _hoverPointerX.Value;
            if (hx >= 0 && hx <= width)
                context.DrawLine(ScrubShadowPen, new Point(hx, RulerHeight), new Point(hx, height));
        }

        // 7. Playhead (line + ruler grab handle)
        double px = TimeToX(Playhead);
        if (px >= -8 && px <= width + 8)
        {
            context.DrawLine(PlayheadPen, new Point(px, RulerHeight), new Point(px, height));
            using (context.PushTransform(Matrix.CreateTranslation(px, 0)))
            {
                context.DrawGeometry(PlayheadBrush, null, PlayheadHandleGeometry);
            }
        }
    }

    private void RenderClipContents(
        DrawingContext context,
        Clip clip,
        MediaAsset? asset,
        Rect clipRect,
        double rawX0,
        double rawX1,
        double pps)
    {
        using var _ = context.PushClip(clipRect);

        // Filmstrip thumbnails (Video / Image)
        if (MediaCache is not null && asset is not null && asset.Kind is MediaKind.Video or MediaKind.Image)
        {
            double headerH = 16.0;
            double thumbY = clipRect.Y + headerH;
            double thumbH = Math.Max(0, clipRect.Height - headerH - 2);
            if (thumbH >= 12.0)
            {
                double thumbW = Math.Max(28.0, thumbH * (16.0 / 9.0));
                int slot0 = Math.Max(0, (int)Math.Floor((clipRect.X - rawX0) / thumbW));
                int slot1 = (int)Math.Ceiling((clipRect.Right - rawX0) / thumbW);

                for (int s = slot0; s < slot1; s++)
                {
                    double sx = rawX0 + s * thumbW;
                    double centerRelSec = ((s + 0.5) * thumbW) / pps;
                    double srcSec = asset.Kind == MediaKind.Image ? 0.0 : clip.SourceIn.Seconds + centerRelSec;
                    int thumbIdx = ThumbTimeMapping.GetOneBasedIndexForTime(srcSec);
                    var bmp = MediaCache.TryGetThumb(asset, thumbIdx);
                    if (bmp is not null)
                    {
                        var dst = new Rect(sx, thumbY, thumbW + 0.5, thumbH);
                        context.DrawImage(bmp, dst);
                    }
                }
            }
        }

        // Waveform (Audio clips, or unmuted Video clips with audio)
        if (MediaCache is not null && asset is not null && asset.HasAudio && !clip.MuteSourceAudio)
        {
            var wf = MediaCache.TryGetWaveform(asset);
            if (wf is not null && wf.Min.Length > 0)
            {
                var wKey = new WaveformGeoKey(
                    clip.Id,
                    clip.SourceIn.Flicks,
                    clip.Length.Flicks,
                    (int)Math.Round(clip.Gain * 1000.0),
                    (int)Math.Round(clipRect.X),
                    (int)Math.Round(clipRect.Width),
                    (int)Math.Round(clipRect.Height),
                    (int)Math.Round(pps * 1000.0));

                var geo = GetOrBuildWaveformGeometry(wKey, wf, clip, asset.Kind == MediaKind.Audio, clipRect, rawX0, pps);
                context.DrawGeometry(null, WaveformStrokePen, geo);
            }
        }

        // Fade triangles (unit triangles scaled & translated with zero allocation)
        if (clip.FadeIn > TimeCode.Zero)
        {
            double fw = Math.Min((rawX1 - rawX0) * 0.5, clip.FadeIn.Seconds * pps);
            if (fw >= 2.0)
            {
                var mat = Matrix.CreateScale(fw, clipRect.Height) * Matrix.CreateTranslation(rawX0, clipRect.Y);
                using (context.PushTransform(mat))
                {
                    context.DrawGeometry(FadeShadeBrush, null, FadeInUnitTriangle);
                }
            }
        }

        if (clip.FadeOut > TimeCode.Zero)
        {
            double fw = Math.Min((rawX1 - rawX0) * 0.5, clip.FadeOut.Seconds * pps);
            if (fw >= 2.0)
            {
                var mat = Matrix.CreateScale(fw, clipRect.Height) * Matrix.CreateTranslation(rawX1, clipRect.Y);
                using (context.PushTransform(mat))
                {
                    context.DrawGeometry(FadeShadeBrush, null, FadeOutUnitTriangle);
                }
            }
        }

        // Header bar + filename + detached/muted audio link badge
        context.FillRectangle(ClipHeaderBgBrush, new Rect(clipRect.X, clipRect.Y, clipRect.Width, 16));
        string label = asset is not null ? Path.GetFileName(asset.OriginalPath) : "Clip";
        if (clipRect.Width >= 44.0)
        {
            context.DrawText(GetCachedText(label, UiTypeface, 10, ClipLabelBrush), new Point(clipRect.X + 4, clipRect.Y + 2));
        }

        if (clip.MuteSourceAudio && clipRect.Width >= 76.0)
        {
            var badge = GetCachedText("MUTED", UiTypeface, 9, BadgeTextBrush);
            double bx = clipRect.Right - badge.Width - 8;
            if (bx > clipRect.X + 36)
            {
                context.FillRectangle(BadgeBgBrush, new Rect(bx - 3, clipRect.Y + 2, badge.Width + 6, 12), 2);
                context.DrawText(badge, new Point(bx, clipRect.Y + 2));
            }
        }

        // Fade handle dots when selected
        if (SelectedClipId == clip.Id && (rawX1 - rawX0) >= 40.0)
        {
            double fInX = rawX0 + Math.Min((rawX1 - rawX0) * 0.45, clip.FadeIn.Seconds * pps);
            double fOutX = rawX1 - Math.Min((rawX1 - rawX0) * 0.45, clip.FadeOut.Seconds * pps);
            context.DrawEllipse(SelectionHandleBrush, null, new Point(Math.Max(rawX0 + 4, fInX), clipRect.Y + 6), 3.5, 3.5);
            context.DrawEllipse(SelectionHandleBrush, null, new Point(Math.Min(rawX1 - 4, fOutX), clipRect.Y + 6), 3.5, 3.5);
        }
    }

    private StreamGeometry GetOrBuildWaveformGeometry(
        WaveformGeoKey key,
        TimelineMediaCache.CachedWaveform wf,
        Clip clip,
        bool fullLane,
        Rect clipRect,
        double rawX0,
        double pps)
    {
        if (_waveformGeoCache.TryGetValue(key, out var existing))
        {
            _waveformGeoLru.Remove(existing);
            _waveformGeoLru.AddLast(existing);
            return existing.Value.Geo;
        }

        double waveTop = fullLane ? clipRect.Y + 16 : clipRect.Bottom - Math.Max(14.0, clipRect.Height * 0.35);
        double waveBot = clipRect.Bottom - 2;
        double midY = (waveTop + waveBot) * 0.5;
        double halfAmp = Math.Max(3.0, (waveBot - waveTop) * 0.48);

        var geo = new StreamGeometry();
        using (var sg = geo.Open())
        {
            const double stepPx = 3.0;
            double startCol = Math.Ceiling(clipRect.X / stepPx) * stepPx;
            for (double x = startCol; x < clipRect.Right; x += stepPx)
            {
                double t0 = clip.SourceIn.Seconds + ((x - rawX0) / pps);
                double t1 = clip.SourceIn.Seconds + ((x + stepPx - rawX0) / pps);
                var (lo, hi) = wf.SampleRange(t0, t1);
                double peak = Math.Max(Math.Abs((int)lo), Math.Abs((int)hi)) / 32768.0;
                peak = Math.Clamp(peak * clip.Gain, 0.0, 1.0);
                double h = Math.Max(1.0, peak * halfAmp);
                sg.BeginFigure(new Point(x, midY - h), false);
                sg.LineTo(new Point(x, midY + h));
                sg.EndFigure(false);
            }
        }

        var node = new LinkedListNode<(WaveformGeoKey, StreamGeometry)>((key, geo));
        _waveformGeoLru.AddLast(node);
        _waveformGeoCache[key] = node;
        while (_waveformGeoCache.Count > MaxWaveformGeometryEntries && _waveformGeoLru.First is { } oldest)
        {
            _waveformGeoLru.RemoveFirst();
            _waveformGeoCache.Remove(oldest.Value.Key);
        }

        return geo;
    }

    private FormattedText GetCachedText(string text, Typeface typeface, double size, IBrush brush)
    {
        string key = $"{size}:{typeface.FontFamily.Name}:{text}";
        if (_textCache.TryGetValue(key, out var existing))
        {
            _textLru.Remove(existing);
            _textLru.AddLast(existing);
            return existing.Value.Text;
        }

        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, brush);
        var node = new LinkedListNode<(string, FormattedText)>((key, formatted));
        _textLru.AddLast(node);
        _textCache[key] = node;

        while (_textCache.Count > MaxTextCacheEntries && _textLru.First is { } oldest)
        {
            _textLru.RemoveFirst();
            _textCache.Remove(oldest.Value.Key);
        }

        return formatted;
    }

    private static double ChooseMajorStepSeconds(double pps)
    {
        double[] steps = [0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600];
        foreach (double s in steps)
        {
            if (s * pps >= 75.0) return s;
        }
        return 600.0;
    }
}
