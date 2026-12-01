namespace NinjaVideo.Compositing;

/// <summary>
/// Automatic preview degradation ladder per 04-playback-engine:
///   Level 0: 540p every frame
///   Level 1: 540p every 2nd frame (triggered after 3 consecutive over-budget frames)
///   Level 2: 270p half resolution every 2nd frame (triggered if still over budget after 2 s)
/// Recovers one step up after 2 consecutive seconds within budget.
/// </summary>
public sealed class DegradationLadder
{
    public const int MaxLevel = 2;
    public const int OverBudgetStreakThreshold = 3;
    public const double EscalateSeconds = 2.0;
    public const double RecoverSeconds = 2.0;

    private int _level;
    private int _overBudgetStreak;
    private double _overBudgetSeconds;
    private double _withinBudgetSeconds;

    public int CurrentLevel => _level;

    public int FrameStride => _level >= 1 ? 2 : 1;
    public double ResolutionScale => _level >= 2 ? 0.5 : 1.0;

    public string Description => _level switch
    {
        0 => "Full 540p",
        1 => "Half rate (every 2nd frame)",
        2 => "Half res 270p + half rate",
        _ => "Unknown"
    };

    public int RecordFrameTiming(double renderMs, double frameBudgetMs, double frameIntervalSec)
    {
        bool over = renderMs > frameBudgetMs;

        if (over)
        {
            _withinBudgetSeconds = 0.0;
            _overBudgetStreak++;
            _overBudgetSeconds += frameIntervalSec;

            if (_level == 0 && _overBudgetStreak >= OverBudgetStreakThreshold)
            {
                _level = 1;
                _overBudgetSeconds = 0.0;
            }
            else if (_level == 1 && _overBudgetSeconds >= EscalateSeconds)
            {
                _level = 2;
                _overBudgetSeconds = 0.0;
            }
        }
        else
        {
            _overBudgetStreak = 0;
            _overBudgetSeconds = 0.0;
            if (_level > 0)
            {
                _withinBudgetSeconds += frameIntervalSec;
                if (_withinBudgetSeconds >= RecoverSeconds)
                {
                    _level--;
                    _withinBudgetSeconds = 0.0;
                }
            }
        }

        return _level;
    }

    public void Reset()
    {
        _level = 0;
        _overBudgetStreak = 0;
        _overBudgetSeconds = 0.0;
        _withinBudgetSeconds = 0.0;
    }
}
