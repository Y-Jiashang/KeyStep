using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;

namespace KeyStep.Core;

/// <summary>
/// 计数引擎：接收钩子事件，内存聚合，定时/跨天/退出时落盘。
/// 所有计数方法都在钩子线程被调用，需保证极快返回。
/// </summary>
public sealed class StatsEngine : IDisposable
{
    private readonly DataStore _store;
    private readonly object _gate = new();
    private readonly object _saveLock = new();
    private readonly Timer _appTimer;

    private string _date;
    private string? _currentApp;

    // 本次运行内见过的进程名 → exe 路径，供界面解析中文名与图标（不持久化）。
    private readonly ConcurrentDictionary<string, string> _appExePaths =
        new(StringComparer.OrdinalIgnoreCase);

    // 鼠标移动距离采样：坐标只在鼠标钩子回调线程读写，无需加锁。
    private bool _hasLastPoint;
    private int _lastX;
    private int _lastY;
    // 高频移动里程先无锁累加到这里，由定时心跳/存盘时用 Interlocked 刷入 DayStats，
    // 避免每秒数百上千次移动去抢统计锁、被磁盘写入阻塞而造成鼠标卡顿。
    private long _movePxPending;

    // 最近 60 秒按键时间戳，用于实时 KPM
    private readonly Queue<DateTime> _keyEvents = new();
    private DateTime? _lastInputAt;

    // 应用时长心跳：上一次 2s 采样时刻
    private DateTime? _lastAppTick;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;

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
            FlushMoveDistance();
            RefreshForegroundApp();
            AccumulateAppTime();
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

            DetectShortcutLocked(vk);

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

        // 移动事件最高频（每秒可达数百上千次）：全程不抢统计锁、不碰文件 IO，
        // 只在鼠标钩子线程做相邻点距离计算，并用 Interlocked 累加待刷里程，
        // 避免低级鼠标钩子被存盘/序列化阻塞而造成指针卡顿。
        if (e.Kind == MouseKind.Move)
        {
            if (!Settings.TrackMouseDistance)
            {
                _hasLastPoint = false;
                return;
            }

            if (_hasLastPoint)
            {
                int dx = e.X - _lastX;
                int dy = e.Y - _lastY;
                // 单帧位移异常大（分辨率切换/坐标跳变）时丢弃，避免污染里程。
                if (dx is >= -200 and <= 200 && dy is >= -200 and <= 200)
                {
                    long dist = (long)Math.Sqrt(dx * dx + dy * dy);
                    if (dist > 0) Interlocked.Add(ref _movePxPending, dist);
                }
            }
            _lastX = e.X;
            _lastY = e.Y;
            _hasLastPoint = true;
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

    /// <summary>最常用的前 N 个组合快捷键（名称, 次数）。</summary>
    public List<(string Name, long Count)> TopShortcuts(int n)
    {
        lock (_gate)
        {
            return Today.Shortcuts
                .OrderByDescending(kv => kv.Value)
                .Take(n)
                .Select(kv => (kv.Key, kv.Value))
                .ToList();
        }
    }

    /// <summary>当前前台进程名（悬浮窗展示用），未开启应用统计时也可读取最近一次采样。</summary>
    public string? CurrentAppName
    {
        get { lock (_gate) { return _currentApp; } }
    }

    /// <summary>识别 Ctrl/Alt/Win 组合键并累计；单独 Shift 与修饰键自身不计。</summary>
    private void DetectShortcutLocked(int vk)
    {
        // 主键本身是修饰键（含左右变体）时跳过。
        if (vk is VkShift or VkControl or VkMenu or VkLWin or VkRWin
            or >= 0xA0 and <= 0xA5)
            return;

        bool ctrl = IsPhysicalKeyDown(VkControl);
        bool alt = IsPhysicalKeyDown(VkMenu);
        bool shift = IsPhysicalKeyDown(VkShift);
        bool win = IsPhysicalKeyDown(VkLWin) || IsPhysicalKeyDown(VkRWin);

        // 仅 Shift 通常用于输入大写，不算快捷键；必须有 Ctrl/Alt/Win。
        if (!ctrl && !alt && !win) return;

        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        if (win) parts.Add("Win");
        parts.Add(KeyNames.Friendly(vk));

        string name = string.Join("+", parts);
        Today.Shortcuts.TryGetValue(name, out var c);
        Today.Shortcuts[name] = c + 1;
    }

    private static bool IsPhysicalKeyDown(int vk) =>
        (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>
    /// 每 2s 采样一次应用时长：仅当未暂停、开启应用统计、有前台应用，
    /// 且最近 120s 内存在输入时，才把该心跳计入对应应用，避免挂机虚增。
    /// </summary>
    private void AccumulateAppTime()
    {
        lock (_gate)
        {
            var now = DateTime.Now;
            if (_lastAppTick is { } last)
            {
                double dt = (now - last).TotalSeconds;
                if (dt is > 0 and <= 10 &&
                    !Settings.Paused &&
                    Settings.TrackApps &&
                    !string.IsNullOrEmpty(_currentApp) &&
                    _lastInputAt is { } inputAt &&
                    (now - inputAt).TotalSeconds <= 120)
                {
                    var app = GetOrCreateAppLocked(_currentApp!);
                    app.ActiveSec += (long)Math.Round(dt);
                }
            }
            _lastAppTick = now;
        }
    }

    /// <summary>
    /// 把当前数据落盘（退出 / 切换设置 / 备份前调用）。
    /// 锁内只做内存序列化与里程刷入，文件写入放到锁外，避免磁盘 IO 阻塞输入钩子。
    /// </summary>
    public void Save()
    {
        // 串行化整次保存：后台周期保存与退出/手动保存不会交错写文件。
        lock (_saveLock)
        {
            string dayPath, dayJson, lifeJson, settingsJson;
            lock (_gate)
            {
                FlushMovePendingLocked();
                dayPath = _store.DayPath(_date);
                dayJson = _store.Serialize(Today);
                lifeJson = _store.Serialize(Lifetime);
                settingsJson = _store.Serialize(Settings);
            }

            // 文件写入在计数锁外，磁盘抖动/杀软扫描不阻塞输入钩子。
            _store.WriteRaw(dayPath, dayJson);
            _store.WriteRaw(_store.LifetimePath, lifeJson);
            _store.WriteRaw(_store.SettingsPath, settingsJson);
        }
    }

    /// <summary>周期自动保存：丢到后台线程，不占用 UI/鼠标钩子线程。</summary>
    public void RequestSave() => Task.Run(Save);

    /// <summary>2s 心跳：先处理跨天，再把无锁累计的移动里程并入今日数据。</summary>
    private void FlushMoveDistance()
    {
        lock (_gate)
        {
            EnsureDayLocked();
            FlushMovePendingLocked();
        }
    }

    /// <summary>把鼠标钩子线程无锁累加的里程取出并写入今日统计（调用方须持有 _gate）。</summary>
    private void FlushMovePendingLocked()
    {
        long px = Interlocked.Exchange(ref _movePxPending, 0);
        if (px > 0) Today.MovePx += px;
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
            Interlocked.Exchange(ref _movePxPending, 0);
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
        // 先把尚未刷入的移动里程并入当前周期，保证归档快照完整。
        FlushMovePendingLocked();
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

    /// <summary>按日期读取单日数据（不存在返回 null），供“昨日同时段”等低频对比使用。</summary>
    public DayStats? TryGetDay(DateTime date)
    {
        var path = _store.DayPath(date.ToString("yyyy-MM-dd"));
        return File.Exists(path) ? _store.LoadDay(date.ToString("yyyy-MM-dd")) : null;
    }

    private void RefreshForegroundApp()
    {
        if (!Settings.TrackApps)
        {
            _currentApp = null;
            return;
        }

        var info = ForegroundApp.GetForegroundApp();
        _currentApp = info?.Name;
        if (!string.IsNullOrWhiteSpace(info?.ExePath) && !string.IsNullOrWhiteSpace(info?.Name))
            _appExePaths[info.Name] = info.ExePath!;
    }

    /// <summary>查询本次运行缓存的某进程 exe 路径（界面解析图标/中文名用）。</summary>
    public string? TryGetAppExePath(string processName) =>
        !string.IsNullOrWhiteSpace(processName) &&
        _appExePaths.TryGetValue(processName, out var path)
            ? path
            : null;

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

        FlushMovePendingLocked();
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
