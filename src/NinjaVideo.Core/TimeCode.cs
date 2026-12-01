using System.Globalization;

namespace NinjaVideo.Core;

/// <summary>
/// Represents a frame rate or sample rate as an exact rational number (Num / Den).
/// </summary>
public readonly record struct Rational
{
    public int Num { get; }
    public int Den { get; }

    public Rational(int num, int den)
    {
        if (num <= 0) throw new ArgumentOutOfRangeException(nameof(num), "Numerator must be positive.");
        if (den <= 0) throw new ArgumentOutOfRangeException(nameof(den), "Denominator must be positive.");
        Num = num;
        Den = den;
    }

    public static readonly Rational Fps23_976 = new(24000, 1001);
    public static readonly Rational Fps24 = new(24, 1);
    public static readonly Rational Fps25 = new(25, 1);
    public static readonly Rational Fps29_97 = new(30000, 1001);
    public static readonly Rational Fps30 = new(30, 1);
    public static readonly Rational Fps50 = new(50, 1);
    public static readonly Rational Fps59_94 = new(60000, 1001);
    public static readonly Rational Fps60 = new(60, 1);

    public double ToDouble() => (double)Num / Den;

    /// <summary>
    /// Number of Flicks per single frame at this rate.
    /// Exact for all standard rates (23.976, 24, 25, 29.97, 30, 50, 59.94, 60).
    /// </summary>
    public long FlicksPerFrame
    {
        get
        {
            long numerator = TimeCode.FlicksPerSecond * Den;
            if (numerator % Num == 0)
            {
                return numerator / Num;
            }
            return (long)Math.Round((double)numerator / Num, MidpointRounding.AwayFromZero);
        }
    }

    public int NominalFpsInt => (int)Math.Ceiling(ToDouble());

    public override string ToString() => Den == 1 ? $"{Num}" : $"{Num}/{Den}";
}

/// <summary>
/// Exact time representation in Flicks (1 / 705,600,000 second).
/// All standard video rates (23.976..60) and audio rates (44.1/48 kHz) divide 1 second exactly.
/// </summary>
public readonly record struct TimeCode : IComparable<TimeCode>
{
    public const long FlicksPerSecond = 705_600_000L;
    public const long FlicksPerMillisecond = 705_600L;

    public long Flicks { get; }

    public TimeCode(long flicks)
    {
        Flicks = flicks;
    }

    public static readonly TimeCode Zero = new(0);

    public double Seconds => (double)Flicks / FlicksPerSecond;

    public static TimeCode FromFlicks(long flicks) => new(flicks);

    public static TimeCode FromSeconds(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds))
            throw new ArgumentOutOfRangeException(nameof(seconds), "Seconds must be finite.");
        return new TimeCode((long)Math.Round(seconds * FlicksPerSecond, MidpointRounding.AwayFromZero));
    }

    public static TimeCode FromFrames(long frames, Rational fps)
    {
        checked
        {
            return new TimeCode(frames * fps.FlicksPerFrame);
        }
    }

    public long TotalFrames(Rational fps)
    {
        long fpf = fps.FlicksPerFrame;
        if (Flicks % fpf == 0)
        {
            return Flicks / fpf;
        }
        return (long)Math.Round((double)Flicks / fpf, MidpointRounding.AwayFromZero);
    }

    public TimeCode QuantizeToFrameGrid(Rational fps)
    {
        return FromFrames(TotalFrames(fps), fps);
    }

    public TimeCode QuantizeFloor(Rational fps)
    {
        long fpf = fps.FlicksPerFrame;
        long frames = Flicks >= 0 ? Flicks / fpf : (Flicks - fpf + 1) / fpf;
        return new TimeCode(frames * fpf);
    }

    public static TimeCode Min(TimeCode a, TimeCode b) => a.Flicks <= b.Flicks ? a : b;
    public static TimeCode Max(TimeCode a, TimeCode b) => a.Flicks >= b.Flicks ? a : b;
    public static TimeCode Clamp(TimeCode value, TimeCode min, TimeCode max) => Min(Max(value, min), max);

    public string ToTimecodeString(Rational fps)
    {
        long totalFrames = Math.Max(0, TotalFrames(fps));
        int nominalFps = Math.Max(1, fps.NominalFpsInt);

        long ff = totalFrames % nominalFps;
        long totalSeconds = totalFrames / nominalFps;
        long ss = totalSeconds % 60;
        long totalMinutes = totalSeconds / 60;
        long mm = totalMinutes % 60;
        long hh = totalMinutes / 60;

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:D2}:{1:D2}:{2:D2}:{3:D2}",
            hh, mm, ss, ff);
    }

    public int CompareTo(TimeCode other) => Flicks.CompareTo(other.Flicks);

    public static TimeCode operator +(TimeCode a, TimeCode b) => new(checked(a.Flicks + b.Flicks));
    public static TimeCode operator -(TimeCode a, TimeCode b) => new(checked(a.Flicks - b.Flicks));
    public static TimeCode operator -(TimeCode a) => new(checked(-a.Flicks));
    public static TimeCode operator *(TimeCode a, long factor) => new(checked(a.Flicks * factor));
    public static TimeCode operator /(TimeCode a, long divisor) => new(a.Flicks / divisor);
    public static bool operator <(TimeCode a, TimeCode b) => a.Flicks < b.Flicks;
    public static bool operator <=(TimeCode a, TimeCode b) => a.Flicks <= b.Flicks;
    public static bool operator >(TimeCode a, TimeCode b) => a.Flicks > b.Flicks;
    public static bool operator >=(TimeCode a, TimeCode b) => a.Flicks >= b.Flicks;

    public override string ToString() => $"{Flicks} flicks ({Seconds:F3}s)";
}
