using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using KeyStep.Core;
using Microsoft.Win32;

namespace KeyStep.UI;

public partial class DashboardWindow : Window
{
    private readonly App _app;
    private readonly StatsEngine _engine;
    private readonly DispatcherTimer _timer;
    private bool _ready;
    private bool _settingsDirty;
    private string _trendMode = "7";
    private string _trendShort = "近 7 天";
    private bool _appSortByTime = true;

    // “昨日同时段”对比按天缓存，避免每秒读盘。
    private string? _compareDate;
    private DayStats? _compareYesterday;

    private readonly UpdateService _updater;
    private UpdateInfo? _updateInfo;
    private string? _downloadedInstaller;
    private bool _downloading;

    // 最大化前的窗口还原矩形
    private bool _maximized;
    private double _normLeft, _normTop, _normWidth, _normHeight;

    // 动效状态：段位进度、KPI 数字补间
    private double _levelP = -1;
    private readonly Dictionary<TextBlock, long> _kpiShown = new();
    private readonly Dictionary<TextBlock, DispatcherTimer> _kpiTimers = new();

    private static readonly (long Threshold, string Name)[] Levels =
    {
        (0, "键盘萌新"),
        (1_000, "初露锋芒"),
        (10_000, "熟练打字"),
        (50_000, "高速输入"),
        (100_000, "键盘狂人"),
        (500_000, "键步如飞"),
        (1_000_000, "百万键传奇")
    };

    // 热力图键帽缓存：vk -> (底板, 文字)
    private readonly Dictionary<int, (Border Bd, TextBlock Tb)> _keyCells = new();
    private bool _keyboardBuilt;

    private static readonly string[] MouseNames = { "左键", "右键", "中键", "侧键 X1", "侧键 X2" };
    private static readonly string[] MouseColors = { "#0A84FF", "#5AC8FA", "#AF52DE", "#FF9500", "#FF3B30" };

    public bool AllowClose { get; set; }

    public DashboardWindow(App app)
    {
        _app = app;
        _engine = app.Engine;

        InitializeComponent();

        string ver = GetVersion();
        VersionText.Text = "v" + ver;
        UpdateCurrentVersion.Text = "当前版本 v" + ver;
        _updater = new UpdateService(Version.TryParse(ver, out var cv) ? cv : new Version(1, 4, 0));
        InitSettings();

        HourCanvas.SizeChanged += (_, _) => { if (PageOverview.Visibility == Visibility.Visible) RenderOverview(); };
        TrendCanvas.SizeChanged += (_, _) => { if (PageTrend.Visibility == Visibility.Visible) RenderTrend(); };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();

        _ready = true;
        RefreshAll();

        // 每次从托盘重新打开时播放一次轻量入场
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) PlayWindowEnter(); };
    }

    // ============ 动效 ============

    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };

    /// <summary>窗口出现时的淡入 + 轻微放大。</summary>
    private void PlayWindowEnter()
    {
        var root = Content as FrameworkElement;
        if (root == null) return;

        var scale = root.RenderTransform as ScaleTransform;
        if (scale == null)
        {
            scale = new ScaleTransform(0.985, 0.985);
            root.RenderTransformOrigin = new Point(0.5, 0.5);
            root.RenderTransform = scale;
        }

        BeginAnimation(OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        Opacity = 0;
        scale.ScaleX = scale.ScaleY = 0.985;

        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.985, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = EaseOut });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.985, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = EaseOut });
    }

    /// <summary>页面切换时的淡入上移。</summary>
    private static void PlayPageEnter(FrameworkElement page)
    {
        var tt = page.RenderTransform as TranslateTransform;
        if (tt == null)
        {
            tt = new TranslateTransform();
            page.RenderTransform = tt;
        }

        page.BeginAnimation(UIElement.OpacityProperty, null);
        tt.BeginAnimation(TranslateTransform.YProperty, null);

        page.Opacity = 0;
        tt.Y = 14;

        page.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = EaseOut });
        tt.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(300)) { EasingFunction = EaseOut });
    }

    /// <summary>
    /// KPI 整数补间：仅在变化足够大（重置 / 跨天 / 归档）时滚动，
    /// 日常每秒小增量直接赋值，避免高频动画与数字发糊。
    /// </summary>
    private void SetKpiAnimated(TextBlock tb, long target, Func<long, string> format)
    {
        if (!_kpiShown.TryGetValue(tb, out long from))
        {
            _kpiShown[tb] = target;
            tb.Text = format(target);
            return;
        }

        if (Math.Abs(target - from) < 25 || !IsVisible)
        {
            _kpiShown[tb] = target;
            tb.Text = format(target);
            return;
        }

        if (_kpiTimers.TryGetValue(tb, out var old)) old.Stop();

        var sw = Stopwatch.StartNew();
        const int ms = 420;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            double p = Math.Min(1.0, sw.ElapsedMilliseconds / (double)ms);
            double e = 1 - Math.Pow(1 - p, 3);
            long v = (long)Math.Round(from + (target - from) * e);
            tb.Text = format(v);
            if (p >= 1)
            {
                timer.Stop();
                tb.Text = format(target);
                _kpiShown[tb] = target;
            }
        };
        _kpiTimers[tb] = timer;
        timer.Start();
    }

    private static string GetVersion()
    {
        var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        return v != null ? $"{v.Major}.{v.Minor}.{v.Build}" : "2.1.1";
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        _timer.Stop();
        if (_settingsDirty) _engine.Save();
        base.OnClosing(e);
    }

    private void OnTick()
    {
        if (!IsVisible) return;

        if (_settingsDirty)
        {
            _engine.Save();
            _settingsDirty = false;
        }

        if (PageOverview.Visibility == Visibility.Visible) RenderOverview();
        else if (PageStats.Visibility == Visibility.Visible &&
                 StatsAppsPanel.Visibility == Visibility.Visible) RenderApps();

        // 弹窗里记一杯后，设置页计数最多 1 秒内同步。
        if (PageSettings.Visibility == Visibility.Visible) RefreshHealthToday();
    }

    public void RefreshAll()
    {
        RenderOverview();
        RenderTrend();
        RenderApps();
        UpdateHeatmap();
        RefreshHealthToday();
    }

    /// <summary>刷新设置页“今日健康”计数。</summary>
    private void RefreshHealthToday()
    {
        if (HealthTodayText == null || _app == null) return;
        var d = _app.Health.Day;
        int goal = _engine.Settings.WaterGoalCups;
        string water = goal > 0 ? $"喝水 {d.WaterCups}/{goal} 杯" : $"喝水 {d.WaterCups} 杯";
        string text = $"{water}　·　起身 {d.RestCount} 次　·　护眼 {d.EyeCount} 次";
        if (HealthTodayText.Text != text) HealthTodayText.Text = text;
    }

    // ============ 导航 ============

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;

        var tag = (sender as RadioButton)?.Tag as string ?? "概览";
        PageTitle.Text = tag;

        PageOverview.Visibility = tag == "概览" ? Visibility.Visible : Visibility.Collapsed;
        PageTrend.Visibility = tag == "趋势" ? Visibility.Visible : Visibility.Collapsed;
        PageStats.Visibility = tag == "统计" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = tag == "设置" ? Visibility.Visible : Visibility.Collapsed;

        PageSubtitle.Text = tag switch
        {
            "概览" => DateTime.Now.ToString("yyyy 年 M 月 d 日 dddd", new CultureInfo("zh-CN")),
            "趋势" => $"{_trendShort}输入趋势",
            "统计" => "键盘热力、快捷键与应用维度明细",
            "设置" => "悬浮窗、统计、提醒与数据管理",
            _ => ""
        };

        if (tag == "趋势") RenderTrend();
        if (tag == "统计") RenderCurrentStatsTab();

        var current = tag switch
        {
            "趋势" => PageTrend,
            "统计" => PageStats,
            "设置" => PageSettings,
            _ => PageOverview
        };
        PlayPageEnter(current);
    }

    /// <summary>统计页内分段：键盘热力 / 快捷键 / 应用排行。</summary>
    private void StatsTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var tab = (sender as RadioButton)?.Tag as string ?? "keyboard";

        StatsKeyboardPanel.Visibility = tab == "keyboard" ? Visibility.Visible : Visibility.Collapsed;
        StatsShortcutsPanel.Visibility = tab == "shortcuts" ? Visibility.Visible : Visibility.Collapsed;
        StatsAppsPanel.Visibility = tab == "apps" ? Visibility.Visible : Visibility.Collapsed;

        RenderStatsTab(tab);
    }

    private void RenderCurrentStatsTab()
    {
        string tab =
            StatsShortcutsPanel.Visibility == Visibility.Visible ? "shortcuts" :
            StatsAppsPanel.Visibility == Visibility.Visible ? "apps" : "keyboard";
        RenderStatsTab(tab);
    }

    private void RenderStatsTab(string tab)
    {
        if (tab == "keyboard")
        {
            EnsureKeyboardBuilt();
            UpdateHeatmap();
        }
        else if (tab == "shortcuts")
        {
            RenderShortcuts();
        }
        else if (tab == "apps")
        {
            RenderApps();
        }
    }

    /// <summary>概览“输入构成”卡片分段：鼠标分布 / 常用按键。</summary>
    private void OverviewTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var tab = (sender as RadioButton)?.Tag as string ?? "mouse";
        OverviewMousePanel.Visibility = tab == "mouse" ? Visibility.Visible : Visibility.Collapsed;
        OverviewKeysPanel.Visibility = tab == "keys" ? Visibility.Visible : Visibility.Collapsed;
        if (tab == "keys") BuildTopKeys();
    }

    // ============ 概览 ============

    private void RenderOverview()
    {
        var d = _engine.Today;
        var life = _engine.Lifetime;

        SetKpiAnimated(KpiKey, d.KeyTotal, UiFormat.Compact);
        KeySub.Text = $"累计 {UiFormat.Compact(life.KeyTotal)} 次";

        SetKpiAnimated(KpiClick, d.MouseTotal, UiFormat.Compact);
        ClickSub.Text = $"左 {d.LeftClicks} · 右 {d.RightClicks} · 中 {d.MiddleClicks}";

        KpiActive.Text = FormatDuration(d.ActiveSec);
        KpiKpm.Text = _engine.GetKeyPerMinute().ToString();

        DrawHourChart(d);
        BuildMouseBars(d);
        BuildTopKeys();
        RenderExtras(d, life);
    }

    private void RenderExtras(DayStats d, LifetimeStats life)
    {
        // 每日目标按“自然日”累计：即使设置了短周期自动重置/手动开新周期，
        // 已归档的当天片段仍计入目标，不会出现目标反复归零。
        var natural = _engine.GetNaturalToday();

        // 每日目标环
        long goal = _engine.Settings.DailyGoal;
        double gp = goal > 0 ? Math.Clamp(natural.KeyTotal / (double)goal, 0, 1) : 0;
        const double ringR = 26;
        double circumference = 2 * Math.PI * ringR;

        SetKpiAnimated(GoalValue, natural.KeyTotal, UiFormat.Compact);
        if (goal > 0)
        {
            GoalTotal.Text = "/ " + UiFormat.Compact(goal);
            GoalHint.Text = gp >= 1 ? "目标已达成，稳！" : $"已完成 {gp * 100:0}%";
            GoalHint.Foreground = Brush(gp >= 1 ? "#34C759" : "#0A84FF");
            GoalPercent.Text = $"{gp * 100:0}%";
        }
        else
        {
            GoalTotal.Text = "目标未开启";
            GoalHint.Text = "在设置中设置每日目标";
            GoalHint.Foreground = Brush("#A1A1A6");
            GoalPercent.Text = "—";
        }
        GoalRing.StrokeDashArray = new DoubleCollection(new[] { circumference * gp, circumference });

        // 鼠标里程（按 96 DPI 估算物理长度）与滚轮
        if (!_engine.Settings.TrackMouseDistance)
        {
            MoveValue.Text = "—";
            MoveUnit.Text = "未统计";
        }
        else
        {
            double cm = d.MovePx * 2.54 / 96.0;
            if (cm >= 100_000) // 1 km = 100000 cm
            {
                MoveValue.Text = (cm / 100_000).ToString("0.00");
                MoveUnit.Text = "km";
            }
            else if (cm >= 100)
            {
                MoveValue.Text = (cm / 100).ToString("0.0");
                MoveUnit.Text = "m";
            }
            else
            {
                MoveValue.Text = cm.ToString("0");
                MoveUnit.Text = "cm";
            }
        }

        // 旧版本滚轮按净滚动累计可能为负，展示时取绝对值。
        WheelValue.Text = $"按 96 DPI 估算 · 滚轮 {UiFormat.Compact(Math.Abs(d.Wheel))} 格";

        // 昨日同时段对比同样使用自然日小时分布，避免周期重置后今天前段被清空而误判下滑。
        RenderCompare(natural);
    }

    /// <summary>今日当前已过小时 vs 昨日同一时段的键盘量，昨日数据按天缓存、跨天自动刷新。</summary>
    private void RenderCompare(DayStats today)
    {
        int elapsedHours = Math.Min(DateTime.Now.Hour + 1, 24);
        long todaySoFar = SumHours(today, elapsedHours);

        CompareValue.Text = UiFormat.Compact(todaySoFar);
        CompareUnit.Text = "键";

        string yesterday = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd");
        if (_compareDate != yesterday || _compareYesterday == null)
        {
            _compareDate = yesterday;
            _compareYesterday = _engine.TryGetDay(DateTime.Today.AddDays(-1));
        }

        var y = _compareYesterday;
        if (y == null)
        {
            CompareHint.Text = "昨日同时段暂无记录";
            CompareHint.Foreground = Brush("#A1A1A6");
            return;
        }

        long yesterdaySoFar = SumHours(y, elapsedHours);
        if (yesterdaySoFar <= 0)
        {
            CompareHint.Text = todaySoFar > 0 ? "昨日同时段为 0，今天已开始" : "昨日同时段暂无敲击";
            CompareHint.Foreground = Brush("#A1A1A6");
            return;
        }

        double pct = (todaySoFar - yesterdaySoFar) / (double)yesterdaySoFar * 100;
        string arrow = pct >= 0 ? "↑" : "↓";
        CompareHint.Text = $"昨日同期 {UiFormat.Compact(yesterdaySoFar)} · {arrow}{Math.Abs(pct):0}%";
        CompareHint.Foreground = Brush(pct >= 0 ? "#34C759" : "#FF3B30");
    }

    private static long SumHours(DayStats d, int count)
    {
        long sum = 0;
        int n = Math.Min(count, 24);
        for (int i = 0; i < n; i++)
            sum += d.HourKeys?[i] ?? 0;
        return sum;
    }

    /// <summary>段位进度条仅在档位/进度明显变化时补间，避免每秒重启动画。</summary>
    private void AnimateLevel(double p)
    {
        if (_levelP < 0 || Math.Abs(p - _levelP) > 0.02)
        {
            LevelScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(p, TimeSpan.FromMilliseconds(340)) { EasingFunction = EaseOut });
        }
        else
        {
            LevelScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            LevelScale.ScaleX = p;
        }
        _levelP = p;
    }

    private void DrawHourChart(DayStats d)
    {
        var c = HourCanvas;
        c.Children.Clear();

        bool empty = true;
        for (int i = 0; i < 24; i++)
        {
            if ((d.HourKeys?[i] ?? 0) > 0 || (d.HourClicks?[i] ?? 0) > 0)
            {
                empty = false;
                break;
            }
        }
        HourEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;

        double w = c.ActualWidth > 10 ? c.ActualWidth : 760;
        double h = 130;
        double top = 12, bottom = 24;
        double chartH = h - top - bottom;

        long max = 1;
        for (int i = 0; i < 24; i++) max = Math.Max(max, d.HourKeys?[i] ?? 0);

        double slot = w / 24.0;
        double barW = Math.Min(14, slot * 0.56);
        int curHour = DateTime.Now.Hour;

        for (int i = 0; i < 24; i++)
        {
            long v = d.HourKeys?[i] ?? 0;
            double x = i * slot + (slot - barW) / 2;

            if (v > 0)
            {
                double bh = Math.Max(3, chartH * v / max);
                double y = top + chartH - bh;

                var fill = i == curHour ? ColorFrom("#0A84FF") : ColorFrom("#D8E5FB");
                var bar = new Rectangle
                {
                    Width = barW,
                    Height = bh,
                    RadiusX = 3,
                    RadiusY = 3,
                    Fill = new SolidColorBrush(fill)
                };
                Canvas.SetLeft(bar, x);
                Canvas.SetTop(bar, y);
                bar.ToolTip = $"{i}:00 - {i + 1}:00　键盘 {v} 次，点击 {d.HourClicks?[i] ?? 0} 次";
                c.Children.Add(bar);
            }

            if (i % 6 == 0)
            {
                var lbl = new TextBlock
                {
                    Text = i.ToString(),
                    FontSize = 10,
                    Foreground = Brush("#A1A1A6")
                };
                Canvas.SetLeft(lbl, x - 2);
                Canvas.SetTop(lbl, h - 18);
                c.Children.Add(lbl);
            }
        }
    }

    private void BuildMouseBars(DayStats d)
    {
        MouseBars.Children.Clear();
        long[] vals = { d.LeftClicks, d.RightClicks, d.MiddleClicks, d.X1Clicks, d.X2Clicks };
        long max = Math.Max(1, vals.Max());

        for (int i = 0; i < 5; i++)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 13) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock
            {
                Text = MouseNames[i],
                FontSize = 12,
                Foreground = Brush("#3A3A3C"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(name, 0);
            grid.Children.Add(name);

            var track = new Grid
            {
                Height = 8,
                Background = Brush("#F1F2F6"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            track.ClipToBounds = true;
            Grid.SetColumn(track, 1);

            double ratio = Math.Clamp(vals[i] / (double)max, 0, 1);
            if (ratio > 0)
            {
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - ratio, GridUnitType.Star) });
                var fill = new Border
                {
                    Background = Brush(MouseColors[i]),
                    CornerRadius = new CornerRadius(4)
                };
                Grid.SetColumn(fill, 0);
                track.Children.Add(fill);
            }
            grid.Children.Add(track);

            var num = new TextBlock
            {
                Text = UiFormat.Compact(vals[i]),
                FontSize = 11,
                Foreground = Brush("#8E8E93"),
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right,
                MinWidth = 44
            };
            Grid.SetColumn(num, 2);
            grid.Children.Add(num);

            MouseBars.Children.Add(grid);
        }
    }

    private void BuildTopKeys()
    {
        // “常用按键”分段折叠时无需每秒重建可视化树；切到该分段时会主动刷新一次。
        if (OverviewKeysPanel.Visibility != Visibility.Visible) return;

        KeyRanks.Children.Clear();
        var top = _engine.TopKeys(10);

        if (top.Count == 0)
        {
            KeyRanks.Children.Add(new TextBlock
            {
                Text = "今天还没有按键记录",
                FontSize = 12,
                Foreground = Brush("#B0B0B7"),
                Margin = new Thickness(0, 8, 0, 0)
            });
            return;
        }

        long max = Math.Max(1, top[0].Count);
        for (int i = 0; i < top.Count; i++)
        {
            var (name, count) = top[i];

            var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameTb = new TextBlock
            {
                Text = $"{i + 1}. {name}",
                FontSize = 12,
                Foreground = Brush("#3A3A3C"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = name
            };
            Grid.SetColumn(nameTb, 0);
            grid.Children.Add(nameTb);

            var track = new Grid
            {
                Height = 6,
                Background = Brush("#F4F5F8"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            double ratio = Math.Clamp(count / (double)max, 0.02, 1);
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - ratio, GridUnitType.Star) });
            var fill = new Border
            {
                Background = Brush(i == 0 ? "#0A84FF" : "#A9CBFF"),
                CornerRadius = new CornerRadius(3)
            };
            Grid.SetColumn(fill, 0);
            track.Children.Add(fill);
            Grid.SetColumn(track, 1);
            grid.Children.Add(track);

            var num = new TextBlock
            {
                Text = UiFormat.Compact(count),
                FontSize = 11,
                Foreground = Brush("#8E8E93"),
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right,
                MinWidth = 40
            };
            Grid.SetColumn(num, 2);
            grid.Children.Add(num);

            KeyRanks.Children.Add(grid);
        }
    }

    // ============ 趋势 ============

    private void Range_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;

        if (Btn30.IsChecked == true) { _trendMode = "30"; _trendShort = "近 30 天"; }
        else if (BtnMonth.IsChecked == true) { _trendMode = "month"; _trendShort = "本月"; }
        else if (BtnAll.IsChecked == true) { _trendMode = "all"; _trendShort = "全部"; }
        else { _trendMode = "7"; _trendShort = "近 7 天"; }

        PageSubtitle.Text = $"{_trendShort}输入趋势";
        RenderTrend();
    }

    /// <summary>按当前区间返回连续日历日（缺失补零）与起始日期。</summary>
    private List<DayStats> GetTrendDays(out DateTime start)
    {
        var today = DateTime.Today;

        if (_trendMode == "30")
        {
            start = today.AddDays(-29);
            return _engine.RecentDays(30);
        }
        if (_trendMode == "month")
        {
            start = new DateTime(today.Year, today.Month, 1);
            return _engine.RecentDays(today.Day);
        }
        if (_trendMode == "all")
        {
            var all = _engine.AllDays();
            if (all.Count == 0)
            {
                start = today;
                return new List<DayStats> { new() { Date = today.ToString("yyyy-MM-dd") } };
            }

            var dates = all
                .Select(d => DateTime.TryParse(d.Date, out var dt) ? dt.Date : today)
                .OrderBy(d => d)
                .ToList();
            start = dates.First();
            var byDate = all.ToDictionary(d => d.Date);
            var result = new List<DayStats>();
            for (var dt = start; dt <= today; dt = dt.AddDays(1))
            {
                var key = dt.ToString("yyyy-MM-dd");
                result.Add(byDate.TryGetValue(key, out var d)
                    ? d
                    : new DayStats { Date = key });
            }
            return result;
        }

        start = today.AddDays(-6);
        return _engine.RecentDays(7);
    }

    /// <summary>统计从 start 起连续 count 个日历日的键盘总量（用于环比上一等长周期）。</summary>
    private long SumKeyRange(DateTime start, int count)
    {
        long sum = 0;
        for (int i = 0; i < count; i++)
            sum += _engine.TryGetDay(start.AddDays(i))?.KeyTotal ?? 0;
        return sum;
    }

    private void RenderLongTerm(List<DayStats> days, long sumKey, long prevKey, bool hasPrev)
    {
        var all = _engine.AllDays();

        AvgTitle.Text = $"{_trendShort}日均键盘";
        int n = Math.Max(1, days.Count);
        AvgValue.Text = UiFormat.Compact((long)Math.Round(sumKey / (double)n));
        AvgHint.Text = _trendMode == "all"
            ? "按最早记录至今天的自然日平均"
            : "按自然日平均（含未记录日）";

        if (!hasPrev)
        {
            AvgCompare.Text = "";
        }
        else if (prevKey <= 0)
        {
            AvgCompare.Text = sumKey > 0 ? "上一等长周期无记录" : "暂无环比数据";
            AvgCompare.Foreground = Brush("#A1A1A6");
        }
        else
        {
            double pct = (sumKey - prevKey) / (double)prevKey * 100;
            string arrow = pct >= 0 ? "↑" : "↓";
            AvgCompare.Text = $"环比上一周期 {arrow}{Math.Abs(pct):0}%";
            AvgCompare.Foreground = Brush(pct >= 0 ? "#34C759" : "#FF3B30");
        }

        bool IsActive(DayStats d) => d.KeyTotal + d.MouseTotal > 0;

        var activeDates = all
            .Where(IsActive)
            .Select(d => DateTime.TryParse(d.Date, out var dt) ? dt.Date : DateTime.MinValue)
            .Where(dt => dt != DateTime.MinValue)
            .ToHashSet();

        // 连续天数：今天还没记录时，从昨天往前数，不把“今天尚未操作”判为断签。
        var cursor = DateTime.Today;
        if (!activeDates.Contains(cursor)) cursor = cursor.AddDays(-1);
        int streak = 0;
        while (activeDates.Contains(cursor))
        {
            streak++;
            cursor = cursor.AddDays(-1);
        }

        StreakValue.Text = streak.ToString();
        StreakHint.Text = streak > 0 ? $"已连续记录 {streak} 天，继续保持" : "今天开始记录第一天";

        var best = all
            .Where(d => d.KeyTotal > 0)
            .OrderByDescending(d => d.KeyTotal)
            .FirstOrDefault();
        if (best != null)
        {
            BestValue.Text = UiFormat.Compact(best.KeyTotal);
            BestHint.Text = DateTime.TryParse(best.Date, out var bd)
                ? bd.ToString("M月d日") + " 创下的纪录"
                : best.Date;
        }
        else
        {
            BestValue.Text = "0";
            BestHint.Text = "暂无记录";
        }
    }

    private void RenderTrend()
    {
        if (TrendCanvas == null) return;
        var c = TrendCanvas;
        c.Children.Clear();

        var days = GetTrendDays(out var rangeStart);
        int trendN = days.Count;

        // 环比上一等长周期；“全部”没有上一周期。本月对比上月同期天数。
        long prevKey = 0;
        bool hasPrev = _trendMode != "all";
        if (hasPrev)
        {
            if (_trendMode == "month")
            {
                var firstThis = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
                var prevMonth = firstThis.AddMonths(-1);
                int prevLen = Math.Min(trendN, DateTime.DaysInMonth(prevMonth.Year, prevMonth.Month));
                prevKey = SumKeyRange(prevMonth, prevLen);
            }
            else
            {
                prevKey = SumKeyRange(rangeStart.AddDays(-trendN), trendN);
            }
        }

        double w = c.ActualWidth > 10 ? c.ActualWidth : 820;
        double h = 250;
        double top = 16, bottom = 28;
        double chartH = h - top - bottom;

        long max = 1;
        long sumKey = 0, sumClick = 0;
        foreach (var d in days)
        {
            max = Math.Max(max, Math.Max(d.KeyTotal, d.MouseTotal));
            sumKey += d.KeyTotal;
            sumClick += d.MouseTotal;
        }

        // 网格线
        for (int g = 0; g <= 3; g++)
        {
            double y = top + chartH * g / 3.0;
            var line = new Line
            {
                X1 = 0, X2 = w, Y1 = y, Y2 = y,
                Stroke = Brush("#F0F1F5"),
                StrokeThickness = 1
            };
            c.Children.Add(line);

            long val = (long)(max * (3 - g) / 3.0);
            var lbl = new TextBlock
            {
                Text = UiFormat.Compact(val),
                FontSize = 10,
                Foreground = Brush("#B0B0B7")
            };
            Canvas.SetLeft(lbl, 0);
            Canvas.SetTop(lbl, y - 14);
            c.Children.Add(lbl);
        }

        double plotLeft = 44;
        double plotW = w - plotLeft;
        int n = days.Count;
        double slot = plotW / n;
        double barW = Math.Min(11, slot * 0.30);

        for (int i = 0; i < n; i++)
        {
            var d = days[i];
            double cx = plotLeft + i * slot + slot / 2;

            AddTrendBar(c, d.KeyTotal, cx - barW - 1, barW, top, chartH, "#0A84FF", max, d.Date + " 键盘");
            AddTrendBar(c, d.MouseTotal, cx + 1, barW, top, chartH, "#9CC4FF", max, d.Date + " 点击");

            int labelStep = Math.Max(1, n / 8);
            bool showLabel = i % labelStep == 0 || i == n - 1;
            if (showLabel)
            {
                var dt = DateTime.Parse(d.Date);
                var lbl = new TextBlock
                {
                    Text = $"{dt.Month}/{dt.Day}",
                    FontSize = 10,
                    Foreground = Brush("#A1A1A6")
                };
                Canvas.SetLeft(lbl, cx - 14);
                Canvas.SetTop(lbl, h - 20);
                c.Children.Add(lbl);
            }
        }

        int activeDays = days.Count(x => x.KeyTotal + x.MouseTotal > 0);
        long avg = activeDays > 0 ? sumKey / activeDays : 0;
        var peak = days.OrderByDescending(x => x.KeyTotal).FirstOrDefault();
        TrendSummary.Text =
            $"键盘共 {UiFormat.Compact(sumKey)} 次 · 点击 {UiFormat.Compact(sumClick)} 次 · " +
            $"活跃日均 {UiFormat.Compact(avg)} 次" +
            (peak != null && peak.KeyTotal > 0 ? $" · 峰值 {peak.Date}（{UiFormat.Compact(peak.KeyTotal)}）" : "");

        RenderLongTerm(days, sumKey, prevKey, hasPrev);
        RenderLevel(_engine.Lifetime);
    }

    /// <summary>趋势页底部的段位进度（从概览迁移）。</summary>
    private void RenderLevel(LifetimeStats life)
    {
        long total = life.KeyTotal;
        int idx = 0;
        for (int i = 0; i < Levels.Length; i++)
            if (total >= Levels[i].Threshold) idx = i;

        var (curThreshold, curName) = Levels[idx];
        LevelName.Text = curName;

        if (idx >= Levels.Length - 1)
        {
            AnimateLevel(1);
            LevelHint.Text = "已达最高段位";
        }
        else
        {
            var (nextThreshold, nextName) = Levels[idx + 1];
            double lp = Math.Clamp((total - curThreshold) / (double)(nextThreshold - curThreshold), 0, 1);
            AnimateLevel(lp);
            LevelHint.Text = $"距「{nextName}」还需 {UiFormat.Compact(nextThreshold - total)} 键";
        }
    }

    private static void AddTrendBar(Canvas c, long value, double x, double barW,
        double top, double chartH, string color, long max, string tip)
    {
        double bh = value == 0 ? 2 : Math.Max(3, chartH * value / max);
        var bar = new Rectangle
        {
            Width = barW,
            Height = bh,
            RadiusX = 3,
            RadiusY = 3,
            Fill = new SolidColorBrush(ColorFrom(color))
        };
        Canvas.SetLeft(bar, x);
        Canvas.SetTop(bar, top + chartH - bh);
        bar.ToolTip = $"{tip}：{value:N0}";
        c.Children.Add(bar);
    }

    // ============ 键盘热力图 ============

    private void EnsureKeyboardBuilt()
    {
        if (_keyboardBuilt) return;
        _keyboardBuilt = true;

        // (显示名, VK, 宽度单位)
        (string Label, int Vk, double W)[][] rows =
        {
            new (string, int, double)[]
            {
                ("`",0xC0,1), ("1",0x31,1), ("2",0x32,1), ("3",0x33,1), ("4",0x34,1),
                ("5",0x35,1), ("6",0x36,1), ("7",0x37,1), ("8",0x38,1), ("9",0x39,1),
                ("0",0x30,1), ("-",0xBD,1), ("=",0xBB,1), ("退格",0x08,2)
            },
            new (string, int, double)[]
            {
                ("Tab",0x09,1.5), ("Q",0x51,1), ("W",0x57,1), ("E",0x45,1), ("R",0x52,1),
                ("T",0x54,1), ("Y",0x59,1), ("U",0x55,1), ("I",0x49,1), ("O",0x4F,1),
                ("P",0x50,1), ("[",0xDB,1), ("]",0xDD,1), ("\\",0xDC,1.5)
            },
            new (string, int, double)[]
            {
                ("Caps",0x14,1.75), ("A",0x41,1), ("S",0x53,1), ("D",0x44,1), ("F",0x46,1),
                ("G",0x47,1), ("H",0x48,1), ("J",0x4A,1), ("K",0x4B,1), ("L",0x4C,1),
                (";",0xBA,1), ("'",0xDE,1), ("回车",0x0D,2.25)
            },
            new (string, int, double)[]
            {
                ("Shift",0xA0,2.25), ("Z",0x5A,1), ("X",0x58,1), ("C",0x43,1), ("V",0x56,1),
                ("B",0x42,1), ("N",0x4E,1), ("M",0x4D,1), (",",0xBC,1), (".",0xBE,1),
                ("/",0xBF,1), ("Shift",0xA1,2.75)
            },
            new (string, int, double)[]
            {
                ("Ctrl",0xA2,1.25), ("Win",0x5B,1.25), ("Alt",0xA4,1.25), ("",0x20,6.25),
                ("Alt",0xA5,1.25), ("Win",0x5C,1.25), ("Menu",0x5D,1.25), ("Ctrl",0xA3,1.25)
            }
        };

        const double U = 40, H = 38, Gap = 5;

        KeyboardHost.Children.Clear();
        foreach (var row in rows)
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, Gap)
            };

            foreach (var (label, vk, w) in row)
            {
                double kw = U * w + Gap * (w - 1);
                var tb = new TextBlock
                {
                    Text = label,
                    FontSize = label.Length > 2 ? 10 : 12,
                    Foreground = Brush("#3A3A3C"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var bd = new Border
                {
                    Width = kw,
                    Height = H,
                    CornerRadius = new CornerRadius(7),
                    Background = Brush("#F1F2F6"),
                    Margin = new Thickness(0, 0, Gap, 0),
                    Child = tb
                };
                bd.ToolTip = $"{(string.IsNullOrEmpty(label) ? "空格" : label)}　0 次";
                panel.Children.Add(bd);
                _keyCells[vk] = (bd, tb);
            }

            KeyboardHost.Children.Add(panel);
        }
    }

    private void UpdateHeatmap()
    {
        if (!_keyboardBuilt) return;

        var counts = _engine.Today.KeyCounts;
        long max = 1;
        foreach (var v in counts.Values) max = Math.Max(max, v);

        var zero = ColorFrom("#F1F2F6");
        var low = ColorFrom("#D7E6FF");
        var high = ColorFrom("#0A84FF");

        foreach (var (vk, (bd, tb)) in _keyCells)
        {
            long count = counts != null && counts.TryGetValue(vk, out var c) ? c : 0;
            double t = count <= 0 ? 0 : Math.Sqrt(count / (double)max);

            Color col = t <= 0.35
                ? Lerp(zero, low, t / 0.35)
                : Lerp(low, high, (t - 0.35) / 0.65);

            bd.Background = new SolidColorBrush(col);
            tb.Foreground = new SolidColorBrush(t > 0.55 ? Colors.White : ColorFrom("#3A3A3C"));

            string label = tb.Text;
            if (string.IsNullOrEmpty(label)) label = "空格";
            bd.ToolTip = $"{label}　{count:N0} 次";
        }
    }

    // ============ 应用 ============

    private void AppSort_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _appSortByTime = AppSortTime.IsChecked == true;
        RenderApps();
    }

    private void RenderApps()
    {
        if (AppRanks == null) return;
        AppRanks.Children.Clear();

        bool enabled = _engine.Settings.TrackApps;
        EnableAppsBtn.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        AppSortBar.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

        if (!enabled)
        {
            AppRanks.Children.Add(new TextBlock
            {
                Text = "应用统计未开启。开启后按前台程序分别汇总使用时长、按键与点击。",
                FontSize = 12,
                Foreground = Brush("#B0B0B7"),
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        var apps = _engine.Today.Apps?
            .Select(kv => (Name: kv.Key, Key: kv.Value.Key, Click: kv.Value.Click,
                           Ops: kv.Value.Key + kv.Value.Click, Sec: kv.Value.ActiveSec))
            .ToList() ?? new List<(string, long, long, long, long)>();

        // 主排序按所选口径；时长刚开启可能都为 0，用操作量兜底，避免顺序随机。
        apps = (_appSortByTime
                ? apps.OrderByDescending(a => a.Sec).ThenByDescending(a => a.Ops)
                : apps.OrderByDescending(a => a.Ops).ThenByDescending(a => a.Sec))
            .Take(12)
            .ToList();

        if (apps.Count == 0)
        {
            AppRanks.Children.Add(new TextBlock
            {
                Text = "暂无数据，使用一段时间后这里会出现各应用排行。",
                FontSize = 12,
                Foreground = Brush("#B0B0B7"),
                Margin = new Thickness(0, 6, 0, 0)
            });
            return;
        }

        long max = Math.Max(1, _appSortByTime ? apps[0].Sec : apps[0].Ops);
        string barColor = _appSortByTime ? "#34C759" : "#7AB8FF";
        var pendingDisplay = new List<(string, string?)>();

        foreach (var a in apps)
        {
            long metric = _appSortByTime ? a.Sec : a.Ops;
            string detail = _appSortByTime
                ? $"{FormatDuration(a.Sec)} · 键 {UiFormat.Compact(a.Key)} · 鼠 {UiFormat.Compact(a.Click)}"
                : $"键 {UiFormat.Compact(a.Key)} · 鼠 {UiFormat.Compact(a.Click)} · {FormatDuration(a.Sec)}";

            var display = AppDisplay.GetImmediate(a.Name);
            if (!display.Resolved)
                pendingDisplay.Add((a.Name, _engine.TryGetAppExePath(a.Name)));

            var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(188) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock
            {
                Text = display.Name,
                FontSize = 12,
                Foreground = Brush("#3A3A3C"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 118
            };

            // 有真实 exe 图标用图标；取不到时用首字圆角占位，保持胶囊视觉统一。
            FrameworkElement icon;
            if (display.Icon != null)
            {
                var img = new Image
                {
                    Source = display.Icon,
                    Width = 16,
                    Height = 16,
                    Margin = new Thickness(0, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                icon = img;
            }
            else
            {
                string initial = string.IsNullOrWhiteSpace(display.Name)
                    ? "?"
                    : display.Name.Trim()[0].ToString().ToUpperInvariant();
                icon = new Border
                {
                    Width = 16,
                    Height = 16,
                    CornerRadius = new CornerRadius(4),
                    Margin = new Thickness(0, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = Brush("#ECECF1"),
                    Child = new TextBlock
                    {
                        Text = initial,
                        FontSize = 9,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Brush("#6E6E73"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
            }

            var pillContent = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            pillContent.Children.Add(icon);
            pillContent.Children.Add(name);

            var pill = new Border
            {
                Style = (Style)FindResource("Pill"),
                Margin = new Thickness(0, 0, 12, 0),
                MaxWidth = 184,
                Child = pillContent,
                ToolTip = display.Resolved &&
                          !string.Equals(display.Name, a.Name, StringComparison.OrdinalIgnoreCase)
                    ? $"{display.Name}（{a.Name}.exe）"
                    : a.Name
            };
            Grid.SetColumn(pill, 0);
            grid.Children.Add(pill);

            var track = new Grid { Height = 8, Background = Brush("#F1F2F6"), VerticalAlignment = VerticalAlignment.Center };
            double ratio = metric <= 0 ? 0 : Math.Clamp(metric / (double)max, 0.02, 1);
            if (ratio > 0)
            {
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - ratio, GridUnitType.Star) });
                var fill = new Border { Background = Brush(barColor), CornerRadius = new CornerRadius(4) };
                Grid.SetColumn(fill, 0);
                track.Children.Add(fill);
            }
            Grid.SetColumn(track, 1);
            grid.Children.Add(track);

            var num = new TextBlock
            {
                Text = detail,
                FontSize = 11,
                Foreground = Brush("#8E8E93"),
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right,
                MinWidth = 168
            };
            Grid.SetColumn(num, 2);
            grid.Children.Add(num);

            AppRanks.Children.Add(grid);
        }

        // 图标/中文名在后台解析，完成后回到 UI 线程重绘一次；解析期间不阻塞面板与输入钩子。
        if (pendingDisplay.Count > 0)
        {
            AppDisplay.RequestResolveMany(pendingDisplay, () =>
            {
                if (AppRanks != null &&
                    PageStats.Visibility == Visibility.Visible &&
                    StatsAppsPanel.Visibility == Visibility.Visible)
                    RenderApps();
            });
        }
    }

    private void RenderShortcuts()
    {
        if (ShortcutRanks == null) return;
        ShortcutRanks.Children.Clear();

        var list = _engine.TopShortcuts(12);
        if (list.Count == 0)
        {
            ShortcutRanks.Children.Add(new TextBlock
            {
                Text = "暂无组合键记录。试试 Ctrl+C、Ctrl+Z、Alt+Tab。",
                FontSize = 12,
                Foreground = Brush("#B0B0B7"),
                Margin = new Thickness(0, 8, 0, 0)
            });
            return;
        }

        long max = Math.Max(1, list[0].Count);
        for (int i = 0; i < list.Count; i++)
        {
            var (name, count) = list[i];

            var grid = new Grid { Margin = new Thickness(0, 0, 0, 11) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameTb = new TextBlock
            {
                Text = name,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = Brush("#3A3A3C"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = name
            };
            Grid.SetColumn(nameTb, 0);
            grid.Children.Add(nameTb);

            var track = new Grid
            {
                Height = 6,
                Background = Brush("#F4F5F8"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            double ratio = Math.Clamp(count / (double)max, 0.02, 1);
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - ratio, GridUnitType.Star) });
            var fill = new Border
            {
                Background = Brush(i == 0 ? "#0A84FF" : "#A9CBFF"),
                CornerRadius = new CornerRadius(3)
            };
            Grid.SetColumn(fill, 0);
            track.Children.Add(fill);
            Grid.SetColumn(track, 1);
            grid.Children.Add(track);

            var num = new TextBlock
            {
                Text = UiFormat.Compact(count),
                FontSize = 11,
                Foreground = Brush("#8E8E93"),
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right,
                MinWidth = 40
            };
            Grid.SetColumn(num, 2);
            grid.Children.Add(num);

            ShortcutRanks.Children.Add(grid);
        }
    }

    private void EnableApps_Click(object sender, RoutedEventArgs e)
    {
        _engine.Settings.TrackApps = true;
        _engine.Save();
        RenderApps();
    }

    // ============ 设置 ============

    private void InitSettings()
    {
        var s = _engine.Settings;
        ChkRepeat.IsChecked = s.CountKeyRepeat;
        ChkDistance.IsChecked = s.TrackMouseDistance;
        ChkApps.IsChecked = s.TrackApps;
        ChkNet.IsChecked = s.HudShowNetwork;
        if (s.HudTheme == "light") ThemeLight.IsChecked = true;
        else ThemeDark.IsChecked = true;
        ChkRest.IsChecked = s.RestReminderEnabled;
        RestMinutes.Text = Math.Clamp(s.RestReminderMinutes <= 0 ? 45 : s.RestReminderMinutes, 1, 240).ToString();
        ChkWater.IsChecked = s.WaterReminderEnabled;
        WaterMinutes.Text = Math.Clamp(s.WaterReminderMinutes <= 0 ? 60 : s.WaterReminderMinutes, 1, 240).ToString();
        ChkHudActive.IsChecked = s.HudShowActive;
        ChkHudKpm.IsChecked = s.HudShowKpm;
        ChkHudApp.IsChecked = s.HudShowApp;
        ChkLockHud.IsChecked = s.WindowLocked;
        ChkHudAutoHide.IsChecked = s.HudAutoHide;
        ChkAutoUpdate.IsChecked = s.AutoCheckUpdates;
        ChkAutoStart.IsChecked = s.AutoStart;
        OpacitySlider.Value = Math.Clamp(s.WindowOpacity, 0.3, 1);
        OpacityValue.Text = $"{OpacitySlider.Value * 100:0}%";
        if (s.TrayMetric == "lifetime") MetricLife.IsChecked = true;
        else MetricToday.IsChecked = true;

        GoalBox.Text = (s.DailyGoal > 0 ? s.DailyGoal : 0).ToString();
        long mins = s.AutoResetMinutes;
        ResetDays.Text = (mins / 1440).ToString();
        ResetHours.Text = (mins % 1440 / 60).ToString();
        ResetMinutes.Text = (mins % 60).ToString();

        ChkHudFsHide.IsChecked = s.HudHideFullscreen;
        ChkClickThrough.IsChecked = s.HudClickThrough;
        ChkQuietFs.IsChecked = s.ReminderQuietFullscreen;
        ChkQuietHours.IsChecked = s.ReminderQuietHours;
        QuietStart.Text = s.ReminderQuietStart;
        QuietEnd.Text = s.ReminderQuietEnd;

        // 健康提醒 v2.1
        if (s.ReminderTimeMode == "active") ModeActive.IsChecked = true;
        else ModeNatural.IsChecked = true;
        ChkEye.IsChecked = s.EyeReminderEnabled;
        EyeMinutes.Text = Math.Clamp(s.EyeReminderMinutes <= 0 ? 20 : s.EyeReminderMinutes, 1, 240).ToString();
        WaterGoalBox.Text = Math.Max(0, s.WaterGoalCups).ToString();
        ChkPopup.IsChecked = s.ReminderPopupEnabled;
        ChkSound.IsChecked = s.ReminderSoundEnabled;
        ChkLockPause.IsChecked = s.PauseReminderOnLock;
        SnoozeBox.Text = Math.Clamp(s.ReminderSnoozeMinutes <= 0 ? 5 : s.ReminderSnoozeMinutes, 1, 60).ToString();
        RefreshHealthToday();

        try
        {
            var storage = BackupService.GetStorageInfo(_app.DataDir);
            StorageText.Text =
                $"本地数据约 {storage.FormatBytes()}　·　每日记录 {storage.DayCount} 天　·　" +
                $"周期归档 {storage.ArchiveCount} 份　·　备份 {storage.BackupCount} 个";
        }
        catch { StorageText.Text = ""; }

        DataPathText.Text = "数据目录：" + _app.DataDir;

        ChkMinimal.IsChecked = s.MinimalMode;
        IgnoredBox.Text = s.IgnoredProcesses ?? "";
        ApplyMinimal();

        bool elevated = Environment.IsPrivilegedProcess;
        RestartAdminBtn.Content = elevated ? "当前已是管理员权限" : "以管理员重启";
        RestartAdminBtn.IsEnabled = !elevated;
    }

    /// <summary>极简模式：折叠目标环与段位卡，并回收目标卡所占列宽，避免留空列。</summary>
    private void ApplyMinimal()
    {
        bool minimal = _engine.Settings.MinimalMode;
        GoalCard.Visibility = minimal ? Visibility.Collapsed : Visibility.Visible;
        GoalCol.Width = minimal
            ? new GridLength(0)
            : new GridLength(1.1, GridUnitType.Star);
        MoveCard.Margin = minimal
            ? new Thickness(0, 0, 8, 16)
            : new Thickness(8, 0, 8, 16);
        LevelCard.Visibility = minimal ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Minimal_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _engine.Settings.MinimalMode = ChkMinimal.IsChecked == true;
        ApplyMinimal();
        _engine.Save();
    }

    private void Ignored_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _engine.Settings.IgnoredProcesses = (IgnoredBox.Text ?? "").Trim();
        _engine.Save();
    }

    private void RestartAdmin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;

            // 先等当前实例完全退出、释放单实例 Mutex，再以 runas 拉起提权实例；
            // UAC 弹窗在旧进程退出后出现，避免两个实例抢 Mutex。
            int pid = Environment.ProcessId;
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments =
                    $"-NoProfile -WindowStyle Hidden -Command \"Wait-Process -Id {pid}; " +
                    $"Start-Process -FilePath '{exe}' -Verb RunAs\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(psi);
            Application.Current.Shutdown();
        }
        catch
        {
            // 用户取消 UAC 或启动失败时保留当前实例，不做打扰。
        }
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var s = _engine.Settings;
        s.CountKeyRepeat = ChkRepeat.IsChecked == true;
        s.TrackMouseDistance = ChkDistance.IsChecked == true;
        s.TrackApps = ChkApps.IsChecked == true;
        s.HudShowNetwork = ChkNet.IsChecked == true;
        s.HudShowActive = ChkHudActive.IsChecked == true;
        s.HudShowKpm = ChkHudKpm.IsChecked == true;
        s.HudShowApp = ChkHudApp.IsChecked == true;
        s.WindowLocked = ChkLockHud.IsChecked == true;
        s.HudAutoHide = ChkHudAutoHide.IsChecked == true;
        s.AutoCheckUpdates = ChkAutoUpdate.IsChecked == true;
        s.HudHideFullscreen = ChkHudFsHide.IsChecked == true;
        s.ReminderQuietFullscreen = ChkQuietFs.IsChecked == true;
        s.ReminderQuietHours = ChkQuietHours.IsChecked == true;
        _engine.Save();
        _app.RefreshHudAppearance();
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        bool on = ChkAutoStart.IsChecked == true;
        _engine.Settings.AutoStart = on;
        AutoStart.Set(on);
        _engine.Save();
    }

    private void Opacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        OpacityValue.Text = $"{e.NewValue * 100:0}%";
        _engine.Settings.WindowOpacity = e.NewValue;
        _app.RefreshHudAppearance();
        _settingsDirty = true;
    }

    private void Metric_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _engine.Settings.TrayMetric = MetricLife.IsChecked == true ? "lifetime" : "today";
        _engine.Save();
    }

    private void Theme_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _engine.Settings.HudTheme = ThemeLight.IsChecked == true ? "light" : "dark";
        _engine.Save();
        _app.RefreshHudAppearance();
    }

    private void Rest_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        bool on = ChkRest.IsChecked == true;
        _engine.Settings.RestReminderEnabled = on;
        _engine.Save();
        if (on) _app.ResetRestBaseline();
    }

    private void RestMinutes_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        int m = int.TryParse(RestMinutes.Text, out var v) ? Math.Clamp(v, 1, 240) : 45;
        RestMinutes.Text = m.ToString();
        _engine.Settings.RestReminderMinutes = m;
        _engine.Save();
        if (_engine.Settings.RestReminderEnabled) _app.ResetRestBaseline();
    }

    private void Water_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        bool on = ChkWater.IsChecked == true;
        _engine.Settings.WaterReminderEnabled = on;
        _engine.Save();
        if (on) _app.ResetWaterBaseline();
    }

    private void WaterMinutes_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        int m = int.TryParse(WaterMinutes.Text, out var v) ? Math.Clamp(v, 1, 240) : 60;
        WaterMinutes.Text = m.ToString();
        _engine.Settings.WaterReminderMinutes = m;
        _engine.Save();
        if (_engine.Settings.WaterReminderEnabled) _app.ResetWaterBaseline();
    }

    private void NumberOnly_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = !e.Text.All(char.IsDigit);
    }

    // ============ 健康提醒 v2.1 ============

    private void HealthMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _engine.Settings.ReminderTimeMode = ModeActive.IsChecked == true ? "active" : "natural";
        _engine.Save();
        _app.ResetAllHealthTimers();
    }

    private void Eye_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        bool on = ChkEye.IsChecked == true;
        _engine.Settings.EyeReminderEnabled = on;
        _engine.Save();
        if (on) _app.ResetEyeBaseline();
    }

    private void EyeMinutes_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        int m = int.TryParse(EyeMinutes.Text, out var v) ? Math.Clamp(v, 1, 240) : 20;
        EyeMinutes.Text = m.ToString();
        _engine.Settings.EyeReminderMinutes = m;
        _engine.Save();
        if (_engine.Settings.EyeReminderEnabled) _app.ResetEyeBaseline();
    }

    private void WaterGoal_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        int g = int.TryParse(WaterGoalBox.Text, out var v) ? Math.Max(0, v) : 8;
        WaterGoalBox.Text = g.ToString();
        _engine.Settings.WaterGoalCups = g;
        _engine.Save();
        RefreshHealthToday();
    }

    private void HealthOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var s = _engine.Settings;
        s.ReminderPopupEnabled = ChkPopup.IsChecked == true;
        s.ReminderSoundEnabled = ChkSound.IsChecked == true;
        s.PauseReminderOnLock = ChkLockPause.IsChecked == true;
        _engine.Save();
    }

    private void Snooze_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        int m = int.TryParse(SnoozeBox.Text, out var v) ? Math.Clamp(v, 1, 60) : 5;
        SnoozeBox.Text = m.ToString();
        _engine.Settings.ReminderSnoozeMinutes = m;
        _engine.Save();
    }

    private void Drink_Click(object sender, RoutedEventArgs e)
    {
        _app.AddWaterCup();
        RefreshHealthToday();
    }

    private void TestHealth_Click(object sender, RoutedEventArgs e)
    {
        // 喝水弹窗是按钮最全的一种（含“已喝一杯”），用它做预览。
        _app.TestReminder(KeyStep.Core.HealthKind.Water);
    }

    private void Goal_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _engine.Settings.DailyGoal = long.TryParse(GoalBox.Text, out var g) ? Math.Max(0, g) : 0;
        _engine.Save();
        RenderOverview();
    }

    private void ResetInterval_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;

        long d = ParseNum(ResetDays.Text);
        long h = ParseNum(ResetHours.Text);
        long m = ParseNum(ResetMinutes.Text);
        long total = d * 1440 + h * 60 + m;

        var s = _engine.Settings;
        bool wasOff = s.AutoResetMinutes <= 0;
        s.AutoResetMinutes = total;

        // 从关闭变为开启时，以当前时间作为计时起点，避免立刻触发。
        if (total > 0 && (wasOff || string.IsNullOrWhiteSpace(s.LastResetAt)))
            s.LastResetAt = DateTime.Now.ToString("o");

        _engine.Save();
    }

    private static long ParseNum(string? text) =>
        long.TryParse(text, out var v) ? Math.Max(0, v) : 0;

    private void ResetCycle_Click(object sender, RoutedEventArgs e)
    {
        var r = MessageBox.Show(this,
            "将把悬浮窗与当前周期计数清零并重新计时。\n清零前会自动归档一份快照，累计总量、每日目标、趋势与历史记录均保留（按自然日汇总）。\n确定开始新周期吗？",
            "开始新周期", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (r != MessageBoxResult.OK) return;

        _engine.ResetCycleNow();
        RefreshAll();
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateBtn.IsEnabled = false;
        CheckUpdateBtn.Content = "检查中…";
        UpdateStatus.Text = "正在连接更新服务器…";
        try
        {
            var info = await _updater.CheckLatestAsync();
            if (info == null)
            {
                UpdateStatus.Text = "暂未发现可下载的安装包，可稍后到 GitHub Releases 查看。";
                UpdatePanel.Visibility = Visibility.Collapsed;
                return;
            }

            if (!_updater.IsNewer(info))
            {
                UpdateStatus.Text = $"已是最新版本（v{GetVersion()}）。";
                UpdatePanel.Visibility = Visibility.Collapsed;
                return;
            }

            _updateInfo = info;
            _downloadedInstaller = null;
            UpdateStatus.Text = $"发现新版本 {info.Tag}";
            UpdateTitle.Text = $"新版本 {info.Tag}";
            UpdateNotes.Text = string.IsNullOrWhiteSpace(info.Notes) ? "暂无更新说明。" : info.Notes.Trim();
            DownloadBar.Value = 0;
            DownloadBar.Visibility = Visibility.Collapsed;
            DownloadHint.Visibility = Visibility.Collapsed;
            DownloadUpdateBtn.Visibility = Visibility.Visible;
            DownloadUpdateBtn.IsEnabled = true;
            DownloadUpdateBtn.Content = "下载新版本";
            InstallUpdateBtn.Visibility = Visibility.Collapsed;
            UpdatePanel.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = "检查更新失败：" + ex.Message;
            UpdatePanel.Visibility = Visibility.Collapsed;
        }
        finally
        {
            CheckUpdateBtn.IsEnabled = true;
            CheckUpdateBtn.Content = "检查更新";
        }
    }

    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateInfo == null || _downloading) return;

        _downloading = true;
        DownloadUpdateBtn.IsEnabled = false;
        DownloadUpdateBtn.Content = "下载中…";
        DownloadBar.Value = 0;
        DownloadBar.Visibility = Visibility.Visible;
        DownloadHint.Visibility = Visibility.Visible;
        DownloadHint.Text = "正在下载安装包…";

        try
        {
            string dest = UpdateService.GetDownloadPath(_updateInfo.Tag);
            var progress = new Progress<double>(p =>
            {
                DownloadBar.Value = p;
                DownloadHint.Text = $"已下载 {p * 100:0}%";
            });

            await _updater.DownloadAsync(_updateInfo, dest, progress);

            _downloadedInstaller = dest;
            DownloadHint.Text = "下载完成。点击「重启并安装」，KeyStep 将关闭并自动完成升级。";
            DownloadUpdateBtn.Visibility = Visibility.Collapsed;
            InstallUpdateBtn.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            DownloadHint.Text = "下载失败：" + ex.Message;
            DownloadUpdateBtn.IsEnabled = true;
            DownloadUpdateBtn.Content = "重试下载";
        }
        finally
        {
            _downloading = false;
        }
    }

    private void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_downloadedInstaller) || !File.Exists(_downloadedInstaller))
        {
            MessageBox.Show("安装包不存在或已被清理，请重新下载。", "KeyStep 更新",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var choice = MessageBox.Show(
            "将关闭 KeyStep 并启动安装，过程约十几秒，完成后会自动重新启动。是否继续？",
            "重启并安装新版本", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (choice != MessageBoxResult.OK) return;

        try
        {
            UpdateService.LaunchInstaller(_downloadedInstaller);
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法启动安装程序：" + ex.Message, "更新失败",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // 给安装器一点时间完成 UAC 提权与初始化，再优雅退出（落盘数据、释放钩子）。
        var delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        delay.Tick += (s, _) =>
        {
            ((DispatcherTimer)s!).Stop();
            _app.ExitApp();
        };
        delay.Start();
    }

    private void Backup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            FileName = $"KeyStep-备份-{DateTime.Now:yyyyMMdd-HHmm}.zip",
            Filter = "ZIP 备份|*.zip"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            BackupService.CreateZipTo(_app.DataDir, dlg.FileName);
            MessageBox.Show(this, "备份已保存：\n" + dlg.FileName, "KeyStep",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "备份失败：" + ex.Message, "KeyStep",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ClickThrough_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _app.SetClickThrough(ChkClickThrough.IsChecked == true);
    }

    private void QuietTime_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (!TryParseHourMinute(QuietStart.Text, out int sh, out int sm) ||
            !TryParseHourMinute(QuietEnd.Text, out int eh, out int em))
        {
            QuietStart.Text = _engine.Settings.ReminderQuietStart;
            QuietEnd.Text = _engine.Settings.ReminderQuietEnd;
            return;
        }

        var s = _engine.Settings;
        s.ReminderQuietStart = $"{sh:00}:{sm:00}";
        s.ReminderQuietEnd = $"{eh:00}:{em:00}";
        QuietStart.Text = s.ReminderQuietStart;
        QuietEnd.Text = s.ReminderQuietEnd;
        _engine.Save();
    }

    private static bool TryParseHourMinute(string? text, out int hour, out int minute)
    {
        hour = minute = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':');
        if (parts.Length != 2) return false;
        if (!int.TryParse(parts[0], out hour) || !int.TryParse(parts[1], out minute)) return false;
        return hour is >= 0 and <= 23 && minute is >= 0 and <= 59;
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择要恢复的 KeyStep 备份 ZIP",
            Filter = "KeyStep 备份 (*.zip)|*.zip",
            InitialDirectory = BackupService.GetBackupDir(_app.DataDir)
        };
        if (dlg.ShowDialog() != true) return;

        var confirm = MessageBox.Show(this,
            "恢复会用备份内容覆盖当前统计与设置。\n\n系统会先自动生成一份当前数据的安全备份，恢复完成后软件自动重启。\n\n确定继续吗？",
            "恢复备份", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK) return;

        // 先停掉定时落盘并保存最新内存，避免备份包/恢复过程中被后台写入打断。
        _app.PrepareForRestore();

        string safety;
        try
        {
            safety = BackupService.CreateSafetyZip(_app.DataDir);
            BackupService.RestoreZip(_app.DataDir, dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "恢复失败：\n" + ex.Message + "\n\n软件将重启，可使用恢复前自动生成的安全包再次恢复。",
                "KeyStep", MessageBoxButton.OK, MessageBoxImage.Warning);
            _app.RestartAfterRestore();
            return;
        }

        MessageBox.Show(this,
            "恢复完成，软件即将重启。\n恢复前的安全备份已保存到：\n" + safety,
            "KeyStep", MessageBoxButton.OK, MessageBoxImage.Information);
        _app.RestartAfterRestore();
    }

    private void ExportDaily_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            FileName = $"KeyStep-每日汇总-{DateTime.Now:yyyyMMdd}.csv",
            Filter = "CSV 文件|*.csv"
        };
        if (dlg.ShowDialog() != true) return;

        CsvExporter.Save(dlg.FileName, CsvExporter.BuildDaily(_engine.AllDays()));
        MessageBox.Show(this, "已导出：\n" + dlg.FileName, "KeyStep", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ExportKeys_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            FileName = $"KeyStep-按键明细-{DateTime.Now:yyyyMMdd}.csv",
            Filter = "CSV 文件|*.csv"
        };
        if (dlg.ShowDialog() != true) return;

        CsvExporter.Save(dlg.FileName, CsvExporter.BuildKeyDetails(_engine.AllDays()));
        MessageBox.Show(this, "已导出：\n" + dlg.FileName, "KeyStep", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ExportRange_Click(object sender, RoutedEventArgs e)
    {
        var range = ShowExportRangeDialog();
        if (range == null) return;

        var (start, end) = range.Value;
        var days = _engine.AllDays()
            .Where(d => DateTime.TryParse(d.Date, out var dt) &&
                        dt.Date >= start.Date && dt.Date <= end.Date)
            .ToList();

        var dlg = new SaveFileDialog
        {
            FileName = $"KeyStep-每日汇总-{start:yyyyMMdd}-{end:yyyyMMdd}.csv",
            Filter = "CSV 文件|*.csv"
        };
        if (dlg.ShowDialog() != true) return;

        CsvExporter.Save(dlg.FileName, CsvExporter.BuildDaily(days));
        MessageBox.Show(this,
            $"已导出 {start:yyyy-MM-dd} 至 {end:yyyy-MM-dd} 共 {days.Count} 天：\n" + dlg.FileName,
            "KeyStep", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>轻量区间选择弹窗：起止日期 + 近 7/30 天/本月快捷项；取消返回 null。</summary>
    private (DateTime Start, DateTime End)? ShowExportRangeDialog()
    {
        DateTime today = DateTime.Today;
        DateTime start = today.AddDays(-29);

        var win = new Window
        {
            Title = "按区间导出",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = Brush("#F5F5F7"),
            FontFamily = FontFamily
        };

        var startPicker = new DatePicker { SelectedDate = start, Width = 150 };
        var endPicker = new DatePicker { SelectedDate = today, Width = 150 };
        var hint = new TextBlock
        {
            Text = "选择需要导出的起止日期（含首尾），周期归档会自动合并。",
            FontSize = 11.5,
            Foreground = Brush("#8E8E93"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 14)
        };

        void SetRange(DateTime a, DateTime b)
        {
            startPicker.SelectedDate = a;
            endPicker.SelectedDate = b;
        }

        var quick = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
        foreach (var (label, qa, qbDate) in new[]
                 {
                     ("近 7 天", today.AddDays(-6), today),
                     ("近 30 天", today.AddDays(-29), today),
                     ("本月", new DateTime(today.Year, today.Month, 1), today)
                 })
        {
            var quickBtn = new Button
            {
                Content = label,
                Style = (Style)FindResource("GhostBtn"),
                Margin = new Thickness(0, 0, 8, 8),
                Padding = new Thickness(14, 6, 14, 6)
            };
            quickBtn.Click += (_, _) => SetRange(qa, qbDate);
            quick.Children.Add(quickBtn);
        }

        var dateRow = new Grid();
        dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var lbl1 = new TextBlock { Text = "起", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var lbl2 = new TextBlock { Text = "止", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 8, 0) };
        Grid.SetColumn(lbl1, 0); Grid.SetColumn(startPicker, 1);
        Grid.SetColumn(lbl2, 2); Grid.SetColumn(endPicker, 3);
        dateRow.Children.Add(lbl1); dateRow.Children.Add(startPicker);
        dateRow.Children.Add(lbl2); dateRow.Children.Add(endPicker);

        var error = new TextBlock
        {
            FontSize = 11.5,
            Foreground = Brush("#FF3B30"),
            Margin = new Thickness(0, 10, 0, 0),
            Visibility = Visibility.Collapsed
        };

        (DateTime, DateTime)? result = null;
        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        var cancel = new Button { Content = "取消", Style = (Style)FindResource("GhostBtn"), Margin = new Thickness(0, 0, 10, 0) };
        var ok = new Button { Content = "选择保存位置", Style = (Style)FindResource("PrimaryBtn") };
        cancel.Click += (_, _) => { win.DialogResult = false; win.Close(); };
        ok.Click += (_, _) =>
        {
            if (startPicker.SelectedDate is not DateTime a || endPicker.SelectedDate is not DateTime b)
            {
                error.Text = "请选择完整的起止日期。";
                error.Visibility = Visibility.Visible;
                return;
            }
            if (a.Date > b.Date)
            {
                error.Text = "开始日期不能晚于结束日期。";
                error.Visibility = Visibility.Visible;
                return;
            }
            result = (a.Date, b.Date);
            win.DialogResult = true;
            win.Close();
        };
        btnRow.Children.Add(cancel);
        btnRow.Children.Add(ok);

        var panel = new StackPanel { Margin = new Thickness(22, 20, 22, 20) };
        panel.Children.Add(new TextBlock
        {
            Text = "导出区间",
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            Foreground = Brush("#1D1D1F")
        });
        panel.Children.Add(hint);
        panel.Children.Add(dateRow);
        panel.Children.Add(quick);
        panel.Children.Add(error);
        panel.Children.Add(btnRow);
        win.Content = panel;

        return win.ShowDialog() == true ? result : null;
    }

    private void OpenDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _app.DataDir,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        var r = MessageBox.Show(this,
            "将删除全部日期统计、周期归档快照与累计值（设置保留），且不可恢复。\n确定清空吗？",
            "清空全部数据", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r != MessageBoxResult.Yes) return;

        _engine.ResetAll();
        RefreshAll();
    }

    // ============ 窗口控制 ============

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        if (_maximized) return; // 最大化时不拖动，避免位置跳动
        try { DragMove(); } catch { }
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Hide();

    private void MinBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxBtn_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        var work = SystemParameters.WorkArea;

        if (!_maximized)
        {
            _normLeft = Left;
            _normTop = Top;
            _normWidth = Width;
            _normHeight = Height;

            Left = work.Left;
            Top = work.Top;
            Width = work.Width;
            Height = work.Height;

            _maximized = true;
            MaxIcon.Visibility = Visibility.Collapsed;
            RestoreIcon.Visibility = Visibility.Visible;
        }
        else
        {
            Left = _normLeft;
            Top = _normTop;
            Width = _normWidth;
            Height = _normHeight;

            _maximized = false;
            MaxIcon.Visibility = Visibility.Visible;
            RestoreIcon.Visibility = Visibility.Collapsed;
        }
    }

    // ============ 工具 ============

    private static string FormatDuration(long sec)
    {
        if (sec <= 0) return "0m";
        long h = sec / 3600;
        long m = sec % 3600 / 60;
        if (h > 0) return $"{h}h {m}m";
        return m > 0 ? $"{m}m" : $"{sec}s";
    }

    private static SolidColorBrush Brush(string hex)
    {
        var b = new SolidColorBrush(ColorFrom(hex));
        b.Freeze();
        return b;
    }

    private static Color ColorFrom(string hex) =>
        (Color)ColorConverter.ConvertFromString(hex);

    private static Color Lerp(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
    }
}
