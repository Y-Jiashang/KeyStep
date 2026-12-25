namespace KeyStep.Core;

public enum HealthKind
{
    Rest,
    Water,
    Eye
}

/// <summary>
/// 健康提醒调度：支持「真实时间」（不操作也计时）与「仅活跃时长」两种口径；
/// 全屏 / 免打扰 / 锁屏 / 睡眠 / 暂停期间冻结倒计时，恢复后继续且不补弹。
/// 所有方法均在 UI 定时器线程调用，不做额外加锁。
/// </summary>
public sealed class HealthTracker
{
    private readonly Settings _s;
    private readonly DataStore _store;
    private HealthDay _day;

    // 各提醒剩余秒数；负数表示尚未按当前间隔初始化。
    private readonly Dictionary<HealthKind, double> _remain = new();
    private DateTime _lastWallUtc;
    private double _lastActive;
    private int _restTipIndex;

    /// <summary>提醒到点：参数为类型、标题、正文。由 App 统一用应用内卡片队列与提示音呈现。</summary>
    public event Action<HealthKind, string, string>? Due;

    public HealthTracker(Settings settings, DataStore store)
    {
        _s = settings;
        _store = store;
        _day = store.LoadHealth();
        if (_day.Date != TodayText())
        {
            _day = new HealthDay { Date = TodayText() };
            Save();
        }

        foreach (HealthKind k in Enum.GetValues<HealthKind>())
            _remain[k] = -1;

        _lastWallUtc = DateTime.UtcNow;
        _lastActive = 0;
    }

    public HealthDay Day => _day;

    public bool NaturalMode => !string.Equals(_s.ReminderTimeMode, "active", StringComparison.OrdinalIgnoreCase);

    public bool IsEnabled(HealthKind kind) => kind switch
    {
        HealthKind.Rest => _s.RestReminderEnabled,
        HealthKind.Water => _s.WaterReminderEnabled,
        HealthKind.Eye => _s.EyeReminderEnabled,
        _ => false
    };

    public int IntervalMinutes(HealthKind kind) => kind switch
    {
        HealthKind.Rest => Clamp(_s.RestReminderMinutes, 45),
        HealthKind.Water => Clamp(_s.WaterReminderMinutes, 60),
        HealthKind.Eye => Clamp(_s.EyeReminderMinutes, 20),
        _ => 45
    };

    private static int Clamp(int v, int fallback)
    {
        if (v <= 0) v = fallback;
        return Math.Clamp(v, 1, 240);
    }

    /// <summary>按当前设置间隔重新起算某一项（开关、改间隔后调用）。</summary>
    public void ResetTimer(HealthKind kind)
    {
        _remain[kind] = IntervalMinutes(kind) * 60.0;
    }

    /// <summary>切换计时模式或需要整体重新锚定时调用。</summary>
    public void ResetAllTimers()
    {
        foreach (HealthKind k in Enum.GetValues<HealthKind>())
            _remain[k] = IsEnabled(k) ? IntervalMinutes(k) * 60.0 : -1;
        _lastWallUtc = DateTime.UtcNow;
        _lastActive = 0;
    }

    /// <summary>贪睡：延后指定分钟再提醒。</summary>
    public void Snooze(HealthKind kind)
    {
        int m = Math.Clamp(_s.ReminderSnoozeMinutes <= 0 ? 5 : _s.ReminderSnoozeMinutes, 1, 60);
        _remain[kind] = m * 60.0;
    }

    /// <summary>用户确认喝了一杯水。</summary>
    public void AddWaterCup()
    {
        EnsureDay();
        _day.WaterCups++;
        Save();
    }

    public void Save()
    {
        try { _store.SaveHealth(_day); } catch { }
    }

    private static string TodayText() => DateTime.Today.ToString("yyyy-MM-dd");

    private void EnsureDay()
    {
        if (_day.Date != TodayText())
        {
            _day = new HealthDay { Date = TodayText() };
            Save();
        }
    }

    /// <summary>
    /// 推进计时。
    /// </summary>
    /// <param name="activeSec">引擎当前周期活跃秒数。</param>
    /// <param name="blocked">是否处于不应计时状态（暂停 / 全屏 / 免打扰 / 锁屏 / 睡眠）。</param>
    public void Tick(double activeSec, bool blocked)
    {
        EnsureDay();

        var now = DateTime.UtcNow;
        double wall = (now - _lastWallUtc).TotalSeconds;
        _lastWallUtc = now;
        // 单次间隔仅数秒；出现超大跨度通常是系统睡眠 / 卡顿，这段时间不计入。
        if (wall is < 0 or > 180) wall = 0;

        double activeDelta = 0;
        if (activeSec >= _lastActive)
            activeDelta = activeSec - _lastActive;
        _lastActive = activeSec;
        if (activeDelta > 180) activeDelta = 0; // 周期重置或异常跳变

        double dt = NaturalMode ? wall : activeDelta;

        foreach (HealthKind kind in Enum.GetValues<HealthKind>())
        {
            if (!IsEnabled(kind))
            {
                _remain[kind] = -1;
                continue;
            }

            if (_remain[kind] < 0)
            {
                _remain[kind] = IntervalMinutes(kind) * 60.0;
                continue;
            }

            // 冻结期不扣减；墙钟与活跃基准都已推进，恢复后从当前继续。
            if (blocked)
                continue;

            _remain[kind] -= dt;
            if (_remain[kind] <= 0)
            {
                Fire(kind);
                _remain[kind] = IntervalMinutes(kind) * 60.0;
            }
        }
    }

    private static readonly string[] RestTips =
    {
        "起身倒杯水、走动两分钟，让肩颈和腰放松一下。",
        "站起来伸个懒腰，转一转脖子和肩膀，别一直弓着背。",
        "离开座位走几步，看看远处，让眼睛和身体都歇一歇。",
        "做几组扩胸和转腰动作，缓解久坐的僵硬感。",
        "去窗边站一会儿，深呼吸几次，再回来继续。"
    };

    private void Fire(HealthKind kind)
    {
        string title, message;
        switch (kind)
        {
            case HealthKind.Water:
                title = "该喝水啦";
                message = "补充一点水分，顺便起身接杯水吧。";
                break;
            case HealthKind.Eye:
                _day.EyeCount++;
                title = "让眼睛休息 20 秒";
                message = "试试 20-20-20：抬头看约 6 米外的地方 20 秒，多眨眨眼。";
                break;
            default:
                _day.RestCount++;
                int idx = _restTipIndex++ % RestTips.Length;
                title = "该起身活动啦";
                message = RestTips[idx];
                break;
        }

        Save();
        Due?.Invoke(kind, title, message);
    }
}
