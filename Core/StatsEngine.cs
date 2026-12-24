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

    // 今日已通过周期重置归档的片段累计（自然日口径）。实时 Today 只代表当前周期，
    // 每日目标/趋势/对比等“自然日”视图 = 归档累计 + 当前周期，重置不会吞掉进度。
    private string _archivedDate = "";
    private DayStats _archivedDay = new();
    private bool _hasArchivedToday;

    // 忽略进程名单的解析缓存（设置变更后按原文比对并惰性重建）。
    private string? _ignoreSource;
    private HashSet<string> _ignoreSet = new(StringComparer.OrdinalIgnoreCase);
    // 高频鼠标移动分支不抢统计锁，直接读这个由 2s 前台采样刷新的标记。
    private volatile bool _foregroundIgnored;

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

        // 汇总今天此前历次周期重置留下的归档片段（与当前主文件不重叠）。
        _archivedDate = _date;
        ReloadArchivedTodayLocked();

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
            if (IsIgnoredLocked()) return;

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
            // 命中忽略进程时不计里程，并断开相邻点，避免切回正常窗口时产生大跳变。
            if (_foregroundIgnored)
            {
                _hasLastPoint = false;
                return;
            }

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
            if (IsIgnoredLocked()) return;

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
                    !IsIgnoredLocked() &&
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
            _foregroundIgnored = false;
            _lastInputAt = null;
            _lastAppTick = null;
            _keyEvents.Clear();
            // 归档文件已被 ResetStats 删除，内存中的“今日归档累计”必须同步清零，
            // 否则清空全部数据后目标环仍显示清空前的归档量。
            _archivedDay = new DayStats { Date = _date };
            _hasArchivedToday = false;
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

        // 累加进“今日已归档”，供每日目标/自然日视图使用，避免重置把目标进度清零。
        if (_archivedDate != _date) ReloadArchivedTodayLocked();
        DataStore.MergeInto(_archivedDay, Today);
        _hasArchivedToday = DayHasContent(_archivedDay);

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

    /// <summary>
    /// 今日“自然日”完整数据 = 已归档周期片段 + 当前周期。
    /// 实时计数/HUD 仍直接读写 <see cref="Today"/>（重置即开始新周期）；
    /// 每日目标、昨日对比、趋势等自然日口径使用本方法，重置不会吞掉当天进度。
    /// 无归档片段时直接返回 <see cref="Today"/>（调用方只读，不修改）。
    /// </summary>
    public DayStats GetNaturalToday()
    {
        lock (_gate)
        {
            EnsureDayLocked();
            if (!_hasArchivedToday) return Today;

            var result = new DayStats { Date = _date };
            DataStore.MergeInto(result, _archivedDay);
            DataStore.MergeInto(result, Today);
            return result;
        }
    }

    /// <summary>读取最近 N 天数据用于趋势图（已合并各日周期归档片段）。</summary>
    public List<DayStats> RecentDays(int days)
    {
        var list = _store.LoadRecent(days);
        var today = DateTime.Today.ToString("yyyy-MM-dd");
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Date == today)
            {
                list[i] = GetNaturalToday();
            }
            else
            {
                foreach (var part in _store.LoadArchiveParts(list[i].Date))
                    DataStore.MergeInto(list[i], part);
            }
        }
        return list;
    }

    /// <summary>读取全部日期数据（CSV 导出用，已合并周期归档片段）。</summary>
    public List<DayStats> AllDays()
    {
        var result = new List<DayStats>();
        var today = DateTime.Today.ToString("yyyy-MM-dd");
        foreach (var date in _store.GetKnownDates())
        {
            if (date == today)
            {
                result.Add(GetNaturalToday());
            }
            else
            {
                result.Add(_store.LoadDayAggregated(date));
            }
        }
        return result;
    }

    /// <summary>按日期读取单日完整数据（不存在返回 null），供“昨日同时段”等低频对比使用。</summary>
    public DayStats? TryGetDay(DateTime date)
    {
        var ds = date.ToString("yyyy-MM-dd");
        if (ds == DateTime.Today.ToString("yyyy-MM-dd"))
            return GetNaturalToday();

        var path = _store.DayPath(ds);
        if (File.Exists(path))
            return _store.LoadDayAggregated(ds);

        var parts = _store.LoadArchiveParts(ds);
        if (parts.Count == 0) return null;

        var agg = new DayStats { Date = ds };
        foreach (var p in parts) DataStore.MergeInto(agg, p);
        return agg;
    }

    private void ReloadArchivedTodayLocked()
    {
        _archivedDay = new DayStats { Date = _date };
        foreach (var part in _store.LoadArchiveParts(_date))
            DataStore.MergeInto(_archivedDay, part);
        _hasArchivedToday = DayHasContent(_archivedDay);
    }

    private static bool DayHasContent(DayStats d) =>
        d.KeyTotal > 0 || d.MouseTotal > 0 || d.Wheel > 0 ||
        d.MovePx > 0 || d.ActiveSec > 0 ||
        d.KeyCounts.Count > 0 || d.Shortcuts.Count > 0 || d.Apps.Count > 0;

    private void RefreshForegroundApp()
    {
        // 忽略名单与应用统计是两件事：即使关闭“按应用统计”，也要低频采样前台进程，
        // 否则无法识别需要忽略的游戏/脚本进程。每 2s 一次 GetForegroundWindow 开销极小。
        var info = ForegroundApp.GetForegroundApp();
        var name = info?.Name;
        lock (_gate)
        {
            _currentApp = name;
            _foregroundIgnored = IsIgnoredLocked();

            if (Settings.TrackApps &&
                !string.IsNullOrWhiteSpace(info?.ExePath) &&
                !string.IsNullOrWhiteSpace(name))
            {
                _appExePaths[name] = info!.ExePath!;
            }
        }
    }

    /// <summary>
    /// 判断当前前台进程是否在忽略名单内（调用方须持有 _gate）。
    /// 名单支持逗号/分号/换行/中文标点分隔，进程名可带或不带 .exe，大小写不敏感。
    /// </summary>
    private bool IsIgnoredLocked()
    {
        var src = Settings.IgnoredProcesses ?? string.Empty;
        if (!string.Equals(src, _ignoreSource, StringComparison.Ordinal))
        {
            _ignoreSet = BuildIgnoreSet(src);
            _ignoreSource = src;
        }

        if (_ignoreSet.Count == 0 || string.IsNullOrWhiteSpace(_currentApp))
            return false;

        return _ignoreSet.Contains(NormalizeProcessName(_currentApp!));
    }

    private static HashSet<string> BuildIgnoreSet(string src)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = src.Split(new[] { ',', ';', '\n', '\r', '，', '；', '、' },
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
        {
            var name = NormalizeProcessName(p.Trim());
            if (!string.IsNullOrEmpty(name)) set.Add(name);
        }
        return set;
    }

    private static string NormalizeProcessName(string name)
    {
        name = name.Trim().Trim('"').Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return name;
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

        // 新一天的归档累计从零开始（旧天片段仍留在 archive 供历史聚合）。
        _archivedDate = today;
        ReloadArchivedTodayLocked();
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
