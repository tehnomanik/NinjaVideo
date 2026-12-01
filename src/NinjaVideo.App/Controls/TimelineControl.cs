using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using NinjaVideo.Core;

namespace NinjaVideo.App.Controls;

/// <summary>
/// Single-pass custom-drawn timeline canvas (no per-clip child controls).
/// M0 provides adaptive time ruler, track lane strips, empty state, and interactive playhead scrubbing.
/// </summary>
public sealed class TimelineControl : Control
{
    public const double RulerHeight = 28.0;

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

    private static readonly IBrush BgBrush = new SolidColorBrush(Color.Parse("#14161B"));
    private static readonly IBrush RulerBgBrush = new SolidColorBrush(Color.Parse("#1B1E25"));
    private static readonly IBrush LaneEvenBrush = new SolidColorBrush(Color.Parse("#181B21"));
    private static readonly IBrush LaneOddBrush = new SolidColorBrush(Color.Parse("#15181E"));
    private static readonly IBrush VideoClipBrush = new SolidColorBrush(Color.Parse("#325886"));
    private static readonly IBrush AudioClipBrush = new SolidColorBrush(Color.Parse("#2B6A58"));
    private static readonly IBrush ImageClipBrush = new SolidColorBrush(Color.Parse("#5F4B8B"));
    private static readonly IBrush EmptyHintBrush = new SolidColorBrush(Color.Parse("#6E7787"));
    private static readonly IBrush TickTextBrush = new SolidColorBrush(Color.Parse("#9AA4B5"));
    private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.Parse("#232732")), 1);
    private static readonly IPen MajorTickPen = new Pen(new SolidColorBrush(Color.Parse("#586173")), 1);
    private static readonly IPen MinorTickPen = new Pen(new SolidColorBrush(Color.Parse("#343A47")), 1);
    private static readonly IPen RulerBorderPen = new Pen(new SolidColorBrush(Color.Parse("#2C313C")), 1);
    private static readonly IBrush PlayheadBrush = new SolidColorBrush(Color.Parse("#F55D3E"));
    private static readonly IPen PlayheadPen = new Pen(PlayheadBrush, 1.5);
    private static readonly Typeface MonoTypeface = new("Consolas, Menlo, monospace");

    private bool _scrubbing;
    private bool _panning;
    private double _panStartX;
    private double _panStartScrollSec;

    static TimelineControl()
    {
        AffectsRender<TimelineControl>(DocumentProperty, PlayheadProperty, PixelsPerFrameProperty, ScrollOffsetSecondsProperty);
    }

    public TimelineControl()
    {
        ClipToBounds = true;
        Focusable = true;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    public event Action<Guid, Guid, TimeCode>? AssetDropped;
    public event Action? ScrubStarted;
    public event Action<TimeCode>? Scrubbed;
    public event Action? ScrubEnded;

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

    private double PixelsPerSecond => PixelsPerFrame * Document.Settings.Fps.ToDouble();

    private double TimeToX(TimeCode t) => (t.Seconds - ScrollOffsetSeconds) * PixelsPerSecond;

    private TimeCode XToQuantizedTime(double x)
    {
        double sec = Math.Max(0.0, ScrollOffsetSeconds + (x / PixelsPerSecond));
        return TimeCode.FromSeconds(sec).QuantizeToFrameGrid(Document.Settings.Fps);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetCurrentPoint(this);

        if (pt.Properties.IsMiddleButtonPressed)
        {
            _panning = true;
            _panStartX = pt.Position.X;
            _panStartScrollSec = ScrollOffsetSeconds;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (pt.Properties.IsLeftButtonPressed)
        {
            _scrubbing = true;
            ScrubStarted?.Invoke();
            var t = XToQuantizedTime(pt.Position.X);
            Playhead = t;
            Scrubbed?.Invoke(t);
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);

        if (_panning)
        {
            double dx = pos.X - _panStartX;
            ScrollOffsetSeconds = Math.Max(0.0, _panStartScrollSec - (dx / PixelsPerSecond));
            e.Handled = true;
            return;
        }

        if (_scrubbing)
        {
            var t = XToQuantizedTime(pos.X);
            Playhead = t;
            Scrubbed?.Invoke(t);
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_scrubbing || _panning)
        {
            bool wasScrubbing = _scrubbing;
            _scrubbing = false;
            _panning = false;
            e.Pointer.Capture(null);
            if (wasScrubbing)
                ScrubEnded?.Invoke();
            e.Handled = true;
        }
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
        else
        {
            double deltaPixels = (e.Delta.Y != 0 ? -e.Delta.Y : -e.Delta.X) * 60.0;
            ScrollOffsetSeconds = Math.Max(0.0, ScrollOffsetSeconds + (deltaPixels / PixelsPerSecond));
            e.Handled = true;
        }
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

    private Guid HitTestTrackId(double y)
    {
        double curY = RulerHeight;
        foreach (var track in Document.Tracks)
        {
            if (y >= curY && y < curY + track.HeightPx)
                return track.Id;
            curY += track.HeightPx;
        }
        return Document.Tracks.FirstOrDefault()?.Id ?? Guid.Empty;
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

        // 1. Background & tracks
        context.FillRectangle(BgBrush, new Rect(0, 0, width, height));

        double y = RulerHeight;
        var trackRects = new Dictionary<Guid, Rect>(doc.Tracks.Length);
        for (int i = 0; i < doc.Tracks.Length; i++)
        {
            var track = doc.Tracks[i];
            var rect = new Rect(0, y, width, track.HeightPx);
            trackRects[track.Id] = rect;
            context.FillRectangle(i % 2 == 0 ? LaneEvenBrush : LaneOddBrush, rect);
            context.DrawLine(GridPen, new Point(0, y + track.HeightPx), new Point(width, y + track.HeightPx));
            y += track.HeightPx;
        }

        // 2. Adaptive ruler & vertical grid lines
        context.FillRectangle(RulerBgBrush, new Rect(0, 0, width, RulerHeight));
        context.DrawLine(RulerBorderPen, new Point(0, RulerHeight), new Point(width, RulerHeight));

        double majorStepSec = ChooseMajorStepSeconds(pps);
        double minorStepSec = majorStepSec / 5.0;
        double startSec = ScrollOffsetSeconds;
        double endSec = startSec + (width / pps);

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
                var formatted = new FormattedText(
                    tc.ToTimecodeString(fps),
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    MonoTypeface,
                    10,
                    TickTextBrush);
                context.DrawText(formatted, new Point(x + 4, 4));
            }
            else
            {
                context.DrawLine(MinorTickPen, new Point(x, RulerHeight - 5), new Point(x, RulerHeight));
            }
        }

        // 3. Clips (if any exist in loaded projects)
        if (doc.Clips.Length > 0)
        {
            var assets = doc.Assets.ToDictionary(a => a.Id);
            foreach (var clip in doc.Clips)
            {
                if (!trackRects.TryGetValue(clip.TrackId, out var lane)) continue;
                double x0 = TimeToX(clip.TrackStart);
                double x1 = TimeToX(clip.TrackEnd);
                if (x1 < 0 || x0 > width) continue;

                double drawX = Math.Max(0, x0);
                double drawW = Math.Max(2, Math.Min(width, x1) - drawX);
                var clipRect = new Rect(drawX, lane.Y + 4, drawW, Math.Max(8, lane.Height - 8));

                var brush = assets.TryGetValue(clip.AssetId, out var asset)
                    ? asset.Kind switch
                    {
                        MediaKind.Audio => AudioClipBrush,
                        MediaKind.Image => ImageClipBrush,
                        _ => VideoClipBrush
                    }
                    : VideoClipBrush;

                context.FillRectangle(brush, clipRect, 2.0f);
            }
        }
        else
        {
            var hint = new FormattedText(
                "Drop media here or press Ctrl+I to begin",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                13,
                EmptyHintBrush);
            double hx = Math.Max(24, (width - hint.Width) * 0.5);
            double hy = RulerHeight + Math.Max(24, (height - RulerHeight - hint.Height) * 0.5);
            context.DrawText(hint, new Point(hx, hy));
        }

        // 4. Playhead (line + ruler grab handle)
        double px = TimeToX(Playhead);
        if (px >= -8 && px <= width + 8)
        {
            context.DrawLine(PlayheadPen, new Point(px, RulerHeight), new Point(px, height));
            var handle = new PolylineGeometry(
                new[]
                {
                    new Point(px - 6, 2),
                    new Point(px + 6, 2),
                    new Point(px + 6, 12),
                    new Point(px, 19),
                    new Point(px - 6, 12)
                },
                isFilled: true);
            context.DrawGeometry(PlayheadBrush, null, handle);
        }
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
