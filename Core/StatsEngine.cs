namespace KeyStep.Core;

/// <summary>
/// 计数引擎：接收钩子事件，内存聚合，定时/跨天/退出时落盘。
/// 所有计数方法都在钩子线程被调用，需保证极快返回。
/// </summary>
public sealed class StatsEngine : IDisposable
{
    private readonly DataStore _store;
    private readonly object _gate = new();
    private readonly Timer _appTimer;

    private string _date;
    private string? _currentApp;

    // 鼠标移动距离采样
    private bool _hasLastPoint;
    private int _lastX;
    private int _lastY;

    // 最近 60 秒按键时间戳，用于实时 KPM
    private readonly Queue<DateTime> _keyEvents = new();
    private DateTime? _lastInputAt;

    public Settings Settings { get; }
    public DayStats Today { get; private set; }
    public LifetimeStats Lifetime { get; private set; }

    public StatsEngine(DataStore store, Settings settings)
    {
        _store = store;
        Settings = settings;

        _date = DateTime.Now.ToString("yyyy-MM-dd");
        Today = _store.LoadDay(_date);
        Lifetime = _store.LoadLifetime();

        // 每 2 秒刷新一次前台进程，并检查自动重置周期；关闭对应功能时几乎零开销。
        _appTimer = new Timer(_ =>
        {
            RefreshForegroundApp();
            CheckAutoReset();
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    /// <summary>键盘按下。repeat=true 表示长按自动重复。</summary>
    public void OnKey(int vk, bool repeat)
    {
        if (Settings.Paused) return;
        if (repeat && !Settings.CountKeyRepeat) return;

        lock (_gate)
        {
            EnsureDayLocked();

            Today.KeyTotal++;
            Lifetime.KeyTotal++;
            Today.KeyCounts.TryGetValue(vk, out var c);
            Today.KeyCounts[vk] = c + 1;

            EnsureHourArraysLocked();
            Today.HourKeys[DateTime.Now.Hour]++;
            NoteActivityLocked();

            var nowKey = DateTime.Now;
            while (_keyEvents.Count > 0 && _keyEvents.Peek() < nowKey.AddSeconds(-60))
                _keyEvents.Dequeue();
            _keyEvents.Enqueue(nowKey);

            if (Settings.TrackApps && _currentApp != null)
            {
                var app = GetOrCreateAppLocked(_currentApp);
                app.Key++;
            }
        }
    }

    /// <summary>鼠标事件。</summary>
    public void OnMouse(InputMouseData e)
    {
        if (Settings.Paused) return;

        // 移动事件最高频，关闭移动统计时直接返回，不做任何计算。
        if (e.Kind == MouseKind.Move)
        {
            if (!Settings.TrackMouseDistance)
            {
                _hasLastPoint = false;
                return;
            }

            lock (_gate)
            {
                EnsureDayLocked();
                if (_hasLastPoint)
                {
                    int dx = e.X - _lastX;
                    int dy = e.Y - _lastY;
                    if (dx is >= -200 and <= 200 && dy is >= -200 and <= 200)
                    {
                        Today.MovePx += (long)Math.Sqrt(dx * dx + dy * dy);
                    }
                }
                _lastX = e.X;
                _lastY = e.Y;
                _hasLastPoint = true;
            }
            return;
        }

        lock (_gate)
        {
            EnsureDayLocked();

            bool isClick = true;
            switch (e.Kind)
            {
                case MouseKind.LeftDown:
                    Today.LeftClicks++;
                    Lifetime.LeftClicks++;
                    break;
                case MouseKind.RightDown:
                    Today.RightClicks++;
                    Lifetime.RightClicks++;
                    break;
                case MouseKind.MiddleDown:
                    Today.MiddleClicks++;
                    Lifetime.MiddleClicks++;
                    break;
                case MouseKind.X1Down:
                    Today.X1Clicks++;
                    break;
                case MouseKind.X2Down:
                    Today.X2Clicks++;
                    break;
                case MouseKind.Wheel:
                    // 累计滚动格数（绝对值），避免上下滚动互相抵消。
                    Today.Wheel += Math.Abs(Math.Sign(e.WheelDelta));
                    isClick = false;
                    break;
                default:
                    isClick = false;
                    break;
            }

            if (isClick)
            {
                Today.MouseTotal++;
                Lifetime.MouseTotal++;

                EnsureHourArraysLocked();
                Today.HourClicks[DateTime.Now.Hour]++;
                NoteActivityLocked();

                if (Settings.TrackApps && _currentApp != null)
                {
                    var app = GetOrCreateAppLocked(_currentApp);
                    app.Click++;
                }
            }
        }
    }

    /// <summary>当前托盘主指标数值。</summary>
    public long GetTrayMetric()
    {
        lock (_gate)
        {
            return Settings.TrayMetric == "lifetime"
                ? Lifetime.KeyTotal
                : Today.KeyTotal;
        }
    }

    /// <summary>今日最常用的前 N 个键（键名, 次数）。</summary>
    public List<(string Name, long Count)> TopKeys(int n)
    {
        lock (_gate)
        {
            return Today.KeyCounts
                .OrderByDescending(kv => kv.Value)
                .Take(n)
                .Select(kv => (KeyNames.Friendly(kv.Key), kv.Value))
                .ToList();
        }
    }

    /// <summary>把当前数据落盘（定时器 / 退出 / 切换设置时调用）。</summary>
    public void Save()
    {
        lock (_gate)
        {
            _store.SaveDay(Today);
            _store.SaveLifetime(Lifetime);
            _store.SaveSettings(Settings);
        }
    }

    /// <summary>清空全部统计并从零开始（设置不变）。</summary>
    public void ResetAll()
    {
        lock (_gate)
        {
            _store.ResetStats();
            Today = new DayStats { Date = _date };
            Lifetime = new LifetimeStats();
            _hasLastPoint = false;
            _currentApp = null;
            _lastInputAt = null;
            _keyEvents.Clear();
            Settings.LastResetAt = DateTime.Now.ToString("o");
            EnsureHourArraysLocked();
            _store.SaveDay(Today);
            _store.SaveLifetime(Lifetime);
            _store.SaveSettings(Settings);
        }
    }

    /// <summary>立即结束当前统计周期：归档当前日快照后清零当前计数（累计与历史保留）。</summary>
    public void ResetCycleNow()
    {
        lock (_gate)
        {
            ArchiveAndResetCycleLocked();
        }
    }

    /// <summary>按设置的分钟间隔自动重置当前周期。</summary>
    private void CheckAutoReset()
    {
        long minutes = Settings.AutoResetMinutes;
        if (minutes <= 0) return;

        lock (_gate)
        {
            var now = DateTime.Now;

            if (string.IsNullOrWhiteSpace(Settings.LastResetAt) ||
                !DateTime.TryParse(Settings.LastResetAt, out var last))
            {
                Settings.LastResetAt = now.ToString("o");
                _store.SaveSettings(Settings);
                return;
            }

            if ((now - last).TotalMinutes >= minutes)
                ArchiveAndResetCycleLocked();
        }
    }

    private void ArchiveAndResetCycleLocked()
    {
        try { _store.ArchiveDay(Today); } catch { }

        Today = new DayStats { Date = _date };
        EnsureHourArraysLocked();
        _hasLastPoint = false;
        _currentApp = null;
        _lastInputAt = null;
        _keyEvents.Clear();
        Settings.LastResetAt = DateTime.Now.ToString("o");

        _store.SaveDay(Today);
        _store.SaveSettings(Settings);
    }

    /// <summary>读取最近 N 天数据用于趋势图。</summary>
    public List<DayStats> RecentDays(int days) => _store.LoadRecent(days);

    /// <summary>读取全部日期数据（CSV 导出用）。</summary>
    public List<DayStats> AllDays() => _store.LoadAll();

    private void RefreshForegroundApp()
    {
        if (!Settings.TrackApps)
        {
            _currentApp = null;
            return;
        }
        _currentApp = ForegroundApp.GetProcessName();
    }

    private AppCount GetOrCreateAppLocked(string name)
    {
        if (!Today.Apps.TryGetValue(name, out var app))
        {
            app = new AppCount();
            Today.Apps[name] = app;
        }
        return app;
    }

    private void EnsureDayLocked()
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        if (today == _date) return;

        _store.SaveDay(Today);
        Today = _store.LoadDay(today);
        _date = today;
        _hasLastPoint = false;
        EnsureHourArraysLocked();
    }

    private void EnsureHourArraysLocked()
    {
        Today.HourKeys ??= new long[24];
        Today.HourClicks ??= new long[24];
        if (Today.HourKeys.Length != 24) Today.HourKeys = new long[24];
        if (Today.HourClicks.Length != 24) Today.HourClicks = new long[24];
    }

    /// <summary>把连续操作间隔（≤120s）累计为活跃时长，离开很久后的间隔不计。</summary>
    private void NoteActivityLocked()
    {
        var now = DateTime.Now;
        if (_lastInputAt is { } last)
        {
            double gap = (now - last).TotalSeconds;
            if (gap is > 0 and <= 120)
                Today.ActiveSec += (long)gap;
        }
        _lastInputAt = now;
    }

    /// <summary>最近 60 秒按键数（实时键速 KPM）。</summary>
    public int GetKeyPerMinute()
    {
        lock (_gate)
        {
            var cutoff = DateTime.Now.AddSeconds(-60);
            while (_keyEvents.Count > 0 && _keyEvents.Peek() < cutoff)
                _keyEvents.Dequeue();
            return _keyEvents.Count;
        }
    }

    public void Dispose()
    {
        _appTimer.Dispose();
        Save();
    }
}
