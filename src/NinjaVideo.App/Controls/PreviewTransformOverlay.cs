using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using NinjaVideo.Compositing;
using NinjaVideo.Core;

namespace NinjaVideo.App.Controls;

/// <summary>
/// Interactive canvas overlay aligned over the video preview area.
/// Displays transform wireframe, corner/edge scale handles, rotation handle,
/// move interaction, and optional border/center snapping when a video-track clip is selected.
/// </summary>
public sealed class PreviewTransformOverlay : Control, ICustomHitTest
{
    private const double HandleHitRadiusPx = 9.0;
    private const double HandleDrawHalfPx = 4.0;
    private const double RotateArmScreenPx = 22.0;
    private const double SnapThresholdScreenPx = 8.0;

    public static readonly StyledProperty<TimelineDocument> DocumentProperty =
        AvaloniaProperty.Register<PreviewTransformOverlay, TimelineDocument>(
            nameof(Document),
            TimelineDocument.CreateDefault());

    public static readonly StyledProperty<Guid?> SelectedClipIdProperty =
        AvaloniaProperty.Register<PreviewTransformOverlay, Guid?>(nameof(SelectedClipId));

    public static readonly StyledProperty<TimeCode> PlayheadProperty =
        AvaloniaProperty.Register<PreviewTransformOverlay, TimeCode>(nameof(Playhead), TimeCode.Zero);

    public static readonly StyledProperty<bool> IsPlayingProperty =
        AvaloniaProperty.Register<PreviewTransformOverlay, bool>(nameof(IsPlaying));

    public static readonly StyledProperty<bool> IsSnapEnabledProperty =
        AvaloniaProperty.Register<PreviewTransformOverlay, bool>(nameof(IsSnapEnabled), true);

    private static readonly IPen FrameBorderPen = new Pen(new SolidColorBrush(Color.Parse("#5594A3B8")), 1, new DashStyle([4, 4], 0));
    private static readonly IPen BoxPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 1.5);
    private static readonly IPen LockedBoxPen = new Pen(new SolidColorBrush(Color.Parse("#809AA4B5")), 1.5, new DashStyle([4, 3], 0));
    private static readonly IBrush HandleFillBrush = new SolidColorBrush(Color.Parse("#F8FAFC"));
    private static readonly IPen HandleBorderPen = new Pen(new SolidColorBrush(Color.Parse("#0EA5E9")), 1.5);
    private static readonly IPen ActiveHandleBorderPen = new Pen(new SolidColorBrush(Color.Parse("#FACC15")), 2.0);
    private static readonly IPen SnapGuidePen = new Pen(new SolidColorBrush(Color.Parse("#22D3EE")), 1.5);
    private static readonly IBrush ReadoutBgBrush = new SolidColorBrush(Color.Parse("#D8181C24"));
    private static readonly IPen ReadoutBorderPen = new Pen(new SolidColorBrush(Color.Parse("#38BDF8")), 1);
    private static readonly IBrush ReadoutTextBrush = new SolidColorBrush(Color.Parse("#F0F4FA"));

    private enum HandleKind
    {
        None,
        Move,
        TopLeft,
        Top,
        TopRight,
        Right,
        BottomRight,
        Bottom,
        BottomLeft,
        Left,
        Rotate
    }

    private HandleKind _hoverHandle;
    private HandleKind _dragHandle;
    private Guid _dragClipId;
    private Point _dragStartScreen;
    private double _dragStartScale;
    private double _dragStartOffsetX;
    private double _dragStartOffsetY;
    private double _dragStartRotDeg;
    private double _dragStartAngleRad;
    private double _dragBaseW;
    private double _dragBaseH;
    private int _dragProjW;
    private int _dragProjH;
    private Rect _dragViewport;
    private double _dragUiScale;
    private double? _snapGuideProjX;
    private double? _snapGuideProjY;
    private string? _liveReadout;

    static PreviewTransformOverlay()
    {
        AffectsRender<PreviewTransformOverlay>(
            DocumentProperty,
            SelectedClipIdProperty,
            PlayheadProperty,
            IsPlayingProperty,
            IsSnapEnabledProperty);
    }

    public PreviewTransformOverlay()
    {
        ClipToBounds = true;
    }

    public TimelineDocument Document
    {
        get => GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    public Guid? SelectedClipId
    {
        get => GetValue(SelectedClipIdProperty);
        set => SetValue(SelectedClipIdProperty, value);
    }

    public TimeCode Playhead
    {
        get => GetValue(PlayheadProperty);
        set => SetValue(PlayheadProperty, value);
    }

    public bool IsPlaying
    {
        get => GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public bool IsSnapEnabled
    {
        get => GetValue(IsSnapEnabledProperty);
        set => SetValue(IsSnapEnabledProperty, value);
    }

    public Action? TransformDragStarted { get; set; }
    public Action<Guid, double, double, double, double>? TransformPreviewed { get; set; }
    public Action? TransformDragCommitted { get; set; }
    public Action? TransformDragCancelled { get; set; }

    public bool CancelActiveGesture()
    {
        if (_dragHandle == HandleKind.None) return false;
        _dragHandle = HandleKind.None;
        _snapGuideProjX = null;
        _snapGuideProjY = null;
        _liveReadout = null;
        TransformDragCancelled?.Invoke();
        InvalidateVisual();
        return true;
    }

    private readonly record struct ClipOverlayLayout(
        Clip Clip,
        bool TrackLocked,
        int ProjW,
        int ProjH,
        Rect Viewport,
        double UiScale,
        double BaseW,
        double BaseH,
        double CenterProjX,
        double CenterProjY,
        double HalfW,
        double HalfH,
        double Cos,
        double Sin,
        Point CenterScreen,
        Point[] CornersScreen,
        Point[] MidpointsScreen,
        Point RotateScreen);

    private bool TryComputeLayout(out ClipOverlayLayout layout)
    {
        layout = default;
        if (IsPlaying || SelectedClipId is not { } clipId)
            return false;

        var doc = Document;
        Clip? clip = null;
        for (int i = 0; i < doc.Clips.Length; i++)
        {
            if (doc.Clips[i].Id == clipId)
            {
                clip = doc.Clips[i];
                break;
            }
        }
        if (clip is null) return false;

        if (Playhead < clip.TrackStart || Playhead >= clip.TrackEnd)
            return false;

        Track? track = null;
        for (int i = 0; i < doc.Tracks.Length; i++)
        {
            if (doc.Tracks[i].Id == clip.TrackId)
            {
                track = doc.Tracks[i];
                break;
            }
        }
        if (track is null || track.Kind != TrackKind.Video)
            return false;

        MediaAsset? asset = null;
        for (int i = 0; i < doc.Assets.Length; i++)
        {
            if (doc.Assets[i].Id == clip.AssetId)
            {
                asset = doc.Assets[i];
                break;
            }
        }
        if (asset is null) return false;

        var bounds = Bounds;
        if (bounds.Width <= 4.0 || bounds.Height <= 4.0)
            return false;

        int projW = Math.Max(1, doc.Settings.Width);
        int projH = Math.Max(1, doc.Settings.Height);
        double projAspect = (double)projW / projH;
        double ctrlAspect = bounds.Width / bounds.Height;

        double vw, vh;
        if (ctrlAspect > projAspect)
        {
            vh = bounds.Height;
            vw = vh * projAspect;
        }
        else
        {
            vw = bounds.Width;
            vh = vw / projAspect;
        }
        double vx = (bounds.Width - vw) * 0.5;
        double vy = (bounds.Height - vh) * 0.5;
        var viewport = new Rect(vx, vy, vw, vh);
        double uiScale = vw / projW;
        if (uiScale <= 1e-6) return false;

        int srcW = asset.Width > 0 ? asset.Width : projW;
        int srcH = asset.Height > 0 ? asset.Height : projH;
        var mediaRect = Compositor.ComputeMediaRect(srcW, srcH, projW, projH, clip.FillFrame);

        double baseW = Math.Max(1.0, mediaRect.Width);
        double baseH = Math.Max(1.0, mediaRect.Height);
        double scale = double.IsFinite(clip.Scale) ? Math.Clamp(clip.Scale, 0.05, 8.0) : 1.0;
        double offX = double.IsFinite(clip.OffsetX) ? clip.OffsetX : 0.0;
        double offY = double.IsFinite(clip.OffsetY) ? clip.OffsetY : 0.0;
        double rotRad = (double.IsFinite(clip.RotationDegrees) ? clip.RotationDegrees : 0.0) * (Math.PI / 180.0);

        double cos = Math.Cos(rotRad);
        double sin = Math.Sin(rotRad);
        double centerProjX = projW * 0.5 + offX;
        double centerProjY = projH * 0.5 + offY;
        double halfW = baseW * 0.5 * scale;
        double halfH = baseH * 0.5 * scale;

        Point LocalToScreen(double lx, double ly)
        {
            double px = centerProjX + lx * cos - ly * sin;
            double py = centerProjY + lx * sin + ly * cos;
            return new Point(vx + px * uiScale, vy + py * uiScale);
        }

        var corners = new[]
        {
            LocalToScreen(-halfW, -halfH),
            LocalToScreen(halfW, -halfH),
            LocalToScreen(halfW, halfH),
            LocalToScreen(-halfW, halfH)
        };
        var midpoints = new[]
        {
            LocalToScreen(0.0, -halfH),
            LocalToScreen(halfW, 0.0),
            LocalToScreen(0.0, halfH),
            LocalToScreen(-halfW, 0.0)
        };
        var centerScreen = new Point(vx + centerProjX * uiScale, vy + centerProjY * uiScale);
        var rotateScreen = LocalToScreen(0.0, -halfH - (RotateArmScreenPx / uiScale));

        layout = new ClipOverlayLayout(
            clip,
            track.Locked,
            projW,
            projH,
            viewport,
            uiScale,
            baseW,
            baseH,
            centerProjX,
            centerProjY,
            halfW,
            halfH,
            cos,
            sin,
            centerScreen,
            corners,
            midpoints,
            rotateScreen);
        return true;
    }

    public bool HitTest(Point point)
    {
        if (_dragHandle != HandleKind.None)
            return true;
        return TryComputeLayout(out var layout) && HitTestHandle(point, layout) != HandleKind.None;
    }

    private static HandleKind HitTestHandle(Point pos, in ClipOverlayLayout layout)
    {
        if (layout.TrackLocked) return HandleKind.None;

        static bool Near(Point a, Point b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            return dx * dx + dy * dy <= HandleHitRadiusPx * HandleHitRadiusPx;
        }

        if (Near(pos, layout.RotateScreen)) return HandleKind.Rotate;
        if (Near(pos, layout.CornersScreen[0])) return HandleKind.TopLeft;
        if (Near(pos, layout.CornersScreen[1])) return HandleKind.TopRight;
        if (Near(pos, layout.CornersScreen[2])) return HandleKind.BottomRight;
        if (Near(pos, layout.CornersScreen[3])) return HandleKind.BottomLeft;
        if (Near(pos, layout.MidpointsScreen[0])) return HandleKind.Top;
        if (Near(pos, layout.MidpointsScreen[1])) return HandleKind.Right;
        if (Near(pos, layout.MidpointsScreen[2])) return HandleKind.Bottom;
        if (Near(pos, layout.MidpointsScreen[3])) return HandleKind.Left;

        // Check interior in local unrotated coordinates
        double px = (pos.X - layout.Viewport.X) / layout.UiScale - layout.CenterProjX;
        double py = (pos.Y - layout.Viewport.Y) / layout.UiScale - layout.CenterProjY;
        double lx = px * layout.Cos + py * layout.Sin;
        double ly = -px * layout.Sin + py * layout.Cos;
        if (Math.Abs(lx) <= layout.HalfW && Math.Abs(ly) <= layout.HalfH)
            return HandleKind.Move;

        return HandleKind.None;
    }

    private static Cursor ResolveCursorForHandle(HandleKind handle, double rotationDeg)
    {
        switch (handle)
        {
            case HandleKind.Move:
                return new Cursor(StandardCursorType.SizeAll);
            case HandleKind.Rotate:
                return new Cursor(StandardCursorType.Hand);
            case HandleKind.None:
                return Cursor.Default;
        }

        double baseAngle = handle switch
        {
            HandleKind.Right or HandleKind.Left => 0.0,
            HandleKind.BottomRight or HandleKind.TopLeft => 45.0,
            HandleKind.Bottom or HandleKind.Top => 90.0,
            HandleKind.BottomLeft or HandleKind.TopRight => 135.0,
            _ => 0.0
        };

        double norm = ((baseAngle + rotationDeg) % 180.0 + 180.0) % 180.0;
        if (norm < 22.5 || norm >= 157.5)
            return new Cursor(StandardCursorType.SizeWestEast);
        if (norm < 67.5)
            return new Cursor(StandardCursorType.TopLeftCorner);
        if (norm < 112.5)
            return new Cursor(StandardCursorType.SizeNorthSouth);
        return new Cursor(StandardCursorType.TopRightCorner);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!TryComputeLayout(out var layout)) return;
        var pt = e.GetCurrentPoint(this);
        if (!pt.Properties.IsLeftButtonPressed) return;

        var hit = HitTestHandle(pt.Position, layout);
        if (hit == HandleKind.None) return;

        _dragHandle = hit;
        _dragClipId = layout.Clip.Id;
        _dragStartScreen = pt.Position;
        _dragStartScale = layout.Clip.Scale;
        _dragStartOffsetX = layout.Clip.OffsetX;
        _dragStartOffsetY = layout.Clip.OffsetY;
        _dragStartRotDeg = layout.Clip.RotationDegrees;
        _dragStartAngleRad = Math.Atan2(pt.Position.Y - layout.CenterScreen.Y, pt.Position.X - layout.CenterScreen.X);
        _dragBaseW = layout.BaseW;
        _dragBaseH = layout.BaseH;
        _dragProjW = layout.ProjW;
        _dragProjH = layout.ProjH;
        _dragViewport = layout.Viewport;
        _dragUiScale = layout.UiScale;
        _snapGuideProjX = null;
        _snapGuideProjY = null;
        _liveReadout = null;

        TransformDragStarted?.Invoke();
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);

        if (_dragHandle != HandleKind.None)
        {
            ApplyActiveDrag(pos, e.KeyModifiers);
            e.Handled = true;
            return;
        }

        if (TryComputeLayout(out var layout))
        {
            var nextHover = HitTestHandle(pos, layout);
            if (nextHover != _hoverHandle)
            {
                _hoverHandle = nextHover;
                Cursor = ResolveCursorForHandle(_hoverHandle, layout.Clip.RotationDegrees);
                InvalidateVisual();
            }
            else
            {
                Cursor = ResolveCursorForHandle(_hoverHandle, layout.Clip.RotationDegrees);
            }
        }
        else if (_hoverHandle != HandleKind.None)
        {
            _hoverHandle = HandleKind.None;
            Cursor = Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragHandle == HandleKind.None) return;

        _dragHandle = HandleKind.None;
        _snapGuideProjX = null;
        _snapGuideProjY = null;
        _liveReadout = null;
        TransformDragCommitted?.Invoke();
        e.Pointer.Capture(null);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_dragHandle == HandleKind.None) return;

        _dragHandle = HandleKind.None;
        _snapGuideProjX = null;
        _snapGuideProjY = null;
        _liveReadout = null;
        TransformDragCommitted?.Invoke();
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_dragHandle == HandleKind.None && _hoverHandle != HandleKind.None)
        {
            _hoverHandle = HandleKind.None;
            Cursor = Cursor.Default;
            InvalidateVisual();
        }
    }

    private void ApplyActiveDrag(Point screenPos, KeyModifiers mods)
    {
        bool snapActive = IsSnapEnabled && !mods.HasFlag(KeyModifiers.Alt);
        bool symFromCenter = mods.HasFlag(KeyModifiers.Control);
        double snapThreshProj = SnapThresholdScreenPx / Math.Max(1e-6, _dragUiScale);

        double pcx = _dragProjW * 0.5;
        double pcy = _dragProjH * 0.5;
        double rotRad = _dragStartRotDeg * (Math.PI / 180.0);
        double cos = Math.Cos(rotRad);
        double sin = Math.Sin(rotRad);

        _snapGuideProjX = null;
        _snapGuideProjY = null;

        if (_dragHandle == HandleKind.Rotate)
        {
            double curAngle = Math.Atan2(screenPos.Y - (_dragViewport.Y + (pcy + _dragStartOffsetY) * _dragUiScale),
                                         screenPos.X - (_dragViewport.X + (pcx + _dragStartOffsetX) * _dragUiScale));
            double deltaDeg = (curAngle - _dragStartAngleRad) * (180.0 / Math.PI);
            double nextDeg = NormalizeAngleDegrees(_dragStartRotDeg + deltaDeg);

            if (snapActive)
            {
                double nearest45 = Math.Round(nextDeg / 45.0) * 45.0;
                if (Math.Abs(nextDeg - nearest45) <= 4.0)
                    nextDeg = NormalizeAngleDegrees(nearest45);
            }

            nextDeg = Math.Round(nextDeg, 1);
            _liveReadout = $"{nextDeg:0.#}°";
            TransformPreviewed?.Invoke(_dragClipId, _dragStartScale, _dragStartOffsetX, _dragStartOffsetY, nextDeg);
            InvalidateVisual();
            return;
        }

        if (_dragHandle == HandleKind.Move)
        {
            double dxProj = (screenPos.X - _dragStartScreen.X) / _dragUiScale;
            double dyProj = (screenPos.Y - _dragStartScreen.Y) / _dragUiScale;
            double rawOffX = _dragStartOffsetX + dxProj;
            double rawOffY = _dragStartOffsetY + dyProj;

            if (snapActive)
            {
                double halfW = _dragBaseW * 0.5 * _dragStartScale;
                double halfH = _dragBaseH * 0.5 * _dragStartScale;
                double aabbHalfW = Math.Abs(cos) * halfW + Math.Abs(sin) * halfH;
                double aabbHalfH = Math.Abs(sin) * halfW + Math.Abs(cos) * halfH;

                double rawCx = pcx + rawOffX;
                if (TrySnapScalarFeature(rawCx - aabbHalfW, rawCx, rawCx + aabbHalfW, 0.0, pcx, _dragProjW, snapThreshProj, out double adjX, out double gx))
                {
                    rawOffX += adjX;
                    _snapGuideProjX = gx;
                }

                double rawCy = pcy + rawOffY;
                if (TrySnapScalarFeature(rawCy - aabbHalfH, rawCy, rawCy + aabbHalfH, 0.0, pcy, _dragProjH, snapThreshProj, out double adjY, out double gy))
                {
                    rawOffY += adjY;
                    _snapGuideProjY = gy;
                }
            }

            double finalOffX = Math.Round(Math.Clamp(rawOffX, -_dragProjW * 2.0, _dragProjW * 2.0), 1);
            double finalOffY = Math.Round(Math.Clamp(rawOffY, -_dragProjH * 2.0, _dragProjH * 2.0), 1);
            _liveReadout = $"X: {finalOffX:+0;-0;0}  Y: {finalOffY:+0;-0;0}";
            TransformPreviewed?.Invoke(_dragClipId, _dragStartScale, finalOffX, finalOffY, _dragStartRotDeg);
            InvalidateVisual();
            return;
        }

        // Scale handles
        var (hx, hy) = GetHandleUnitDirection(_dragHandle);
        double ptrProjX = (screenPos.X - _dragViewport.X) / _dragUiScale;
        double ptrProjY = (screenPos.Y - _dragViewport.Y) / _dragUiScale;
        double unitAabbHalfW = 0.5 * (Math.Abs(cos) * _dragBaseW + Math.Abs(sin) * _dragBaseH);
        double unitAabbHalfH = 0.5 * (Math.Abs(sin) * _dragBaseW + Math.Abs(cos) * _dragBaseH);

        double startCx = pcx + _dragStartOffsetX;
        double startCy = pcy + _dragStartOffsetY;

        if (symFromCenter)
        {
            double dx = ptrProjX - startCx;
            double dy = ptrProjY - startCy;
            double projU = dx * cos + dy * sin;
            double projV = -dx * sin + dy * cos;

            double rawScale = ComputeRawScale(hx, hy, projU, projV, _dragBaseW * 0.5, _dragBaseH * 0.5);
            rawScale = Math.Clamp(rawScale, 0.1, 4.0);

            if (snapActive)
            {
                double bestErr = snapThreshProj + 1e-6;
                double snappedScale = rawScale;

                void ConsiderSym(double edgeBase, double rate, double target, bool isX)
                {
                    if (Math.Abs(rate) < 1e-4) return;
                    double sCand = (target - edgeBase) / rate;
                    if (sCand < 0.1 || sCand > 4.0) return;
                    double err = Math.Abs(target - (edgeBase + rawScale * rate));
                    if (err <= snapThreshProj && err < bestErr)
                    {
                        bestErr = err;
                        snappedScale = sCand;
                        if (isX) { _snapGuideProjX = target; _snapGuideProjY = null; }
                        else { _snapGuideProjY = target; _snapGuideProjX = null; }
                    }
                }

                if (hx != 0)
                {
                    ConsiderSym(startCx, -unitAabbHalfW, 0.0, true);
                    ConsiderSym(startCx, +unitAabbHalfW, _dragProjW, true);
                }
                if (hy != 0)
                {
                    ConsiderSym(startCy, -unitAabbHalfH, 0.0, false);
                    ConsiderSym(startCy, +unitAabbHalfH, _dragProjH, false);
                }
                rawScale = snappedScale;
            }

            double finalScale = Math.Round(rawScale, 4);
            _liveReadout = $"{finalScale * 100.0:0}%";
            TransformPreviewed?.Invoke(_dragClipId, finalScale, _dragStartOffsetX, _dragStartOffsetY, _dragStartRotDeg);
            InvalidateVisual();
            return;
        }

        // Opposite-anchor scale (keeps opposite corner/edge anchored while snapping dragged edge to borders)
        double anchorX = startCx + (-hx * 0.5 * _dragStartScale * _dragBaseW) * cos - (-hy * 0.5 * _dragStartScale * _dragBaseH) * sin;
        double anchorY = startCy + (-hx * 0.5 * _dragStartScale * _dragBaseW) * sin + (-hy * 0.5 * _dragStartScale * _dragBaseH) * cos;

        double adx = ptrProjX - anchorX;
        double ady = ptrProjY - anchorY;
        double aProjU = adx * cos + ady * sin;
        double aProjV = -adx * sin + ady * cos;

        double nextScale = Math.Clamp(ComputeRawScale(hx, hy, aProjU, aProjV, _dragBaseW, _dragBaseH), 0.1, 4.0);

        double stepCx = 0.5 * (hx * _dragBaseW * cos - hy * _dragBaseH * sin);
        double stepCy = 0.5 * (hx * _dragBaseW * sin + hy * _dragBaseH * cos);

        if (snapActive)
        {
            double bestErr = snapThreshProj + 1e-6;
            double snappedScale = nextScale;

            void ConsiderAnchor(double edgeBase, double rate, double target, bool isX)
            {
                if (Math.Abs(rate) < 1e-4) return;
                double sCand = (target - edgeBase) / rate;
                if (sCand < 0.1 || sCand > 4.0) return;
                double err = Math.Abs(target - (edgeBase + nextScale * rate));
                if (err <= snapThreshProj && err < bestErr)
                {
                    bestErr = err;
                    snappedScale = sCand;
                    if (isX) { _snapGuideProjX = target; _snapGuideProjY = null; }
                    else { _snapGuideProjY = target; _snapGuideProjX = null; }
                }
            }

            if (hx < 0 || Math.Abs(sin) >= 1e-3)
            {
                ConsiderAnchor(anchorX, stepCx - unitAabbHalfW, 0.0, true);
                ConsiderAnchor(anchorX, stepCx - unitAabbHalfW, pcx, true);
            }
            if (hx > 0 || Math.Abs(sin) >= 1e-3)
            {
                ConsiderAnchor(anchorX, stepCx + unitAabbHalfW, _dragProjW, true);
                ConsiderAnchor(anchorX, stepCx + unitAabbHalfW, pcx, true);
            }
            if (hy < 0 || Math.Abs(sin) >= 1e-3)
            {
                ConsiderAnchor(anchorY, stepCy - unitAabbHalfH, 0.0, false);
                ConsiderAnchor(anchorY, stepCy - unitAabbHalfH, pcy, false);
            }
            if (hy > 0 || Math.Abs(sin) >= 1e-3)
            {
                ConsiderAnchor(anchorY, stepCy + unitAabbHalfH, _dragProjH, false);
                ConsiderAnchor(anchorY, stepCy + unitAabbHalfH, pcy, false);
            }

            nextScale = snappedScale;
        }

        nextScale = Math.Round(Math.Clamp(nextScale, 0.1, 4.0), 4);
        double newCx = anchorX + nextScale * stepCx;
        double newCy = anchorY + nextScale * stepCy;
        double newOffX = Math.Round(newCx - pcx, 1);
        double newOffY = Math.Round(newCy - pcy, 1);

        // Highlight any frame borders aligned after snap
        double finalAabbHalfW = nextScale * unitAabbHalfW;
        double finalAabbHalfH = nextScale * unitAabbHalfH;
        if (snapActive)
        {
            if (Math.Abs((newCx - finalAabbHalfW) - 0.0) <= 0.75) _snapGuideProjX = 0.0;
            else if (Math.Abs((newCx + finalAabbHalfW) - _dragProjW) <= 0.75) _snapGuideProjX = _dragProjW;
            if (Math.Abs((newCy - finalAabbHalfH) - 0.0) <= 0.75) _snapGuideProjY = 0.0;
            else if (Math.Abs((newCy + finalAabbHalfH) - _dragProjH) <= 0.75) _snapGuideProjY = _dragProjH;
        }

        _liveReadout = $"{nextScale * 100.0:0}%";
        TransformPreviewed?.Invoke(_dragClipId, nextScale, newOffX, newOffY, _dragStartRotDeg);
        InvalidateVisual();
    }

    private static (int Hx, int Hy) GetHandleUnitDirection(HandleKind handle) => handle switch
    {
        HandleKind.TopLeft => (-1, -1),
        HandleKind.Top => (0, -1),
        HandleKind.TopRight => (1, -1),
        HandleKind.Right => (1, 0),
        HandleKind.BottomRight => (1, 1),
        HandleKind.Bottom => (0, 1),
        HandleKind.BottomLeft => (-1, 1),
        HandleKind.Left => (-1, 0),
        _ => (0, 0)
    };

    private static double ComputeRawScale(int hx, int hy, double projU, double projV, double refW, double refH)
    {
        if (hx != 0 && hy == 0) return (hx * projU) / Math.Max(1.0, refW);
        if (hx == 0 && hy != 0) return (hy * projV) / Math.Max(1.0, refH);
        double sx = (hx * projU) / Math.Max(1.0, refW);
        double sy = (hy * projV) / Math.Max(1.0, refH);
        return Math.Max(sx, sy);
    }

    private static bool TrySnapScalarFeature(
        double minEdge,
        double center,
        double maxEdge,
        double targetMin,
        double targetCenter,
        double targetMax,
        double threshold,
        out double adjustment,
        out double snappedTarget)
    {
        double bestAdj = 0.0;
        double bestTarget = 0.0;
        double bestDist = threshold + 1e-6;
        bool snapped = false;

        void Test(double feature, double target)
        {
            double delta = target - feature;
            double abs = Math.Abs(delta);
            if (abs <= threshold && abs < bestDist)
            {
                bestDist = abs;
                bestAdj = delta;
                bestTarget = target;
                snapped = true;
            }
        }

        Test(minEdge, targetMin);
        Test(center, targetCenter);
        Test(maxEdge, targetMax);
        adjustment = bestAdj;
        snappedTarget = bestTarget;
        return snapped;
    }

    private static double NormalizeAngleDegrees(double deg)
    {
        double a = ((deg + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
        return a <= -180.0 ? 180.0 : a;
    }

    public override void Render(DrawingContext context)
    {
        if (!TryComputeLayout(out var layout))
            return;

        // Transparent hit-test fill + subtle dashed outline of the video area frame borders
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        context.DrawRectangle(null, FrameBorderPen, layout.Viewport);

        // Snap alignment guide lines along snapped video borders / center axes
        if (_dragHandle != HandleKind.None)
        {
            if (_snapGuideProjX is { } sxProj)
            {
                double sx = layout.Viewport.X + sxProj * layout.UiScale;
                context.DrawLine(SnapGuidePen, new Point(sx, layout.Viewport.Y), new Point(sx, layout.Viewport.Bottom));
            }
            if (_snapGuideProjY is { } syProj)
            {
                double sy = layout.Viewport.Y + syProj * layout.UiScale;
                context.DrawLine(SnapGuidePen, new Point(layout.Viewport.X, sy), new Point(layout.Viewport.Right, sy));
            }
        }

        // Clip outline polygon
        var outlinePen = layout.TrackLocked ? LockedBoxPen : BoxPen;
        var c = layout.CornersScreen;
        context.DrawLine(outlinePen, c[0], c[1]);
        context.DrawLine(outlinePen, c[1], c[2]);
        context.DrawLine(outlinePen, c[2], c[3]);
        context.DrawLine(outlinePen, c[3], c[0]);

        if (layout.TrackLocked)
            return;

        // Rotation stem & knob
        context.DrawLine(BoxPen, layout.MidpointsScreen[0], layout.RotateScreen);
        bool rotActive = _dragHandle == HandleKind.Rotate || _hoverHandle == HandleKind.Rotate;
        context.DrawEllipse(HandleFillBrush, rotActive ? ActiveHandleBorderPen : HandleBorderPen, layout.RotateScreen, 4.5, 4.5);

        // 4 corner + 4 edge scale handles
        HandleKind active = _dragHandle != HandleKind.None ? _dragHandle : _hoverHandle;
        DrawHandleSquare(context, c[0], active == HandleKind.TopLeft);
        DrawHandleSquare(context, c[1], active == HandleKind.TopRight);
        DrawHandleSquare(context, c[2], active == HandleKind.BottomRight);
        DrawHandleSquare(context, c[3], active == HandleKind.BottomLeft);

        var m = layout.MidpointsScreen;
        DrawHandleSquare(context, m[0], active == HandleKind.Top);
        DrawHandleSquare(context, m[1], active == HandleKind.Right);
        DrawHandleSquare(context, m[2], active == HandleKind.Bottom);
        DrawHandleSquare(context, m[3], active == HandleKind.Left);

        // Live numeric badge during active drag
        if (!string.IsNullOrEmpty(_liveReadout))
        {
            var ft = new FormattedText(
                _liveReadout,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                11,
                ReadoutTextBrush);

            double bx = Math.Clamp(layout.CenterScreen.X - ft.Width * 0.5 - 6, 8, Math.Max(8, Bounds.Width - ft.Width - 20));
            double by = Math.Clamp(layout.MidpointsScreen[0].Y - 26, 8, Math.Max(8, Bounds.Height - 28));
            var pill = new Rect(bx, by, ft.Width + 12, ft.Height + 6);
            context.FillRectangle(ReadoutBgBrush, pill, 4);
            context.DrawRectangle(ReadoutBorderPen, pill, 4);
            context.DrawText(ft, new Point(bx + 6, by + 3));
        }
    }

    private static void DrawHandleSquare(DrawingContext context, Point center, bool highlighted)
    {
        var rect = new Rect(
            center.X - HandleDrawHalfPx,
            center.Y - HandleDrawHalfPx,
            HandleDrawHalfPx * 2.0,
            HandleDrawHalfPx * 2.0);
        context.DrawRectangle(HandleFillBrush, highlighted ? ActiveHandleBorderPen : HandleBorderPen, rect, 1.5);
    }
}
