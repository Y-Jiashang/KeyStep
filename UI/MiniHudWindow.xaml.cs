using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using KeyStep.Core;

namespace KeyStep.UI;

public partial class MiniHudWindow : Window
{
    private readonly App _app;
    private readonly StatsEngine _engine;
    private readonly NetSpeedSampler _net = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _hideTimer;

    private const double ExpandedWidth = 112;
    private static readonly Thickness ExpandedPadding = new(10, 8, 10, 8);
    private static readonly Thickness PeekPadding = new(0);

    // 收起后舌片尺寸（含 1px 边框）：左右贴边为竖胶囊，上下贴边为横胶囊。
    private const double PeekVerticalW = 22;
    private const double PeekVerticalH = 46;
    private const double PeekHorizontalW = 52;
    private const double PeekHorizontalH = 22;

    private const double EdgeGap = 2;
    private const double SnapThreshold = 88;
    private const double DockThreshold = 12;

    private enum DockEdge { None, Left, Right, Top, Bottom }

    private DockEdge _edge = DockEdge.None;
    private bool _docked => _edge != DockEdge.None;
    private bool _mouseOver;
    private bool _collapsed;
    private bool _animating;
    private bool _fullscreenHidden;
    private IntPtr _hwnd;
    public bool AllowClose { get; set; }

    private const int GwlExStyle = -20;
    private const long WsExLayered = 0x00080000;
    private const long WsExTransparent = 0x00000020;

    public MiniHudWindow(App app)
    {
        _app = app;
        _engine = app.Engine;

        InitializeComponent();
        ApplyTheme();
        BuildMenu();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            ApplyClickThrough();
        };
        Loaded += OnLoaded;
        LocationChanged += (_, _) => SavePosition();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _refreshTimer.Tick += (_, _) => RefreshNumbers();
        _refreshTimer.Start();

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (_docked && !_mouseOver && AutoHideEnabled)
                CollapseToEdge();
        };

        RefreshNumbers();
    }

    private double BaseOpacity() => Math.Clamp(_engine.Settings.WindowOpacity, 0.3, 1.0);

    private bool AutoHideEnabled => _engine.Settings.HudAutoHide;

    /// <summary>设置面板调整透明度/网速/主题后立即应用。</summary>
    public void RefreshAppearance()
    {
        _hideTimer.Stop();
        Opacity = BaseOpacity();
        ApplyNetworkVisibility();
        UpdateExtras();
        ApplyTheme();
        ApplyClickThrough();
        UpdateFullscreenVisibility();

        if (!AutoHideEnabled && _collapsed)
            ExpandFromEdge();
    }

    /// <summary>按设置切换鼠标点击穿透（WS_EX_TRANSPARENT）；分层样式保留，避免破坏 WPF 透明玻璃。</summary>
    public void ApplyClickThrough()
    {
        if (_hwnd == IntPtr.Zero) return;
        try
        {
            long ex = GetWindowLongPtr(_hwnd, GwlExStyle).ToInt64();
            if (_engine.Settings.HudClickThrough)
                ex |= WsExTransparent | WsExLayered;
            else
                ex &= ~WsExTransparent;
            SetWindowLongPtr(_hwnd, GwlExStyle, new IntPtr(ex));
        }
        catch { }
    }

    /// <summary>全屏应用时临时隐藏悬浮窗，退出全屏且用户仍期望显示时恢复；不改写用户的显隐设置。</summary>
    private void UpdateFullscreenVisibility()
    {
        bool hide = _engine.Settings.HudHideFullscreen && FullScreenDetector.IsFullscreen();
        if (hide)
        {
            if (IsVisible)
            {
                Hide();
                _fullscreenHidden = true;
            }
        }
        else if (_fullscreenHidden)
        {
            _fullscreenHidden = false;
            if (_engine.Settings.FloatingVisible && !IsVisible)
                Show();
        }
    }

    /// <summary>按设置切换深/浅玻璃配色（替换 DynamicResource 资源）。</summary>
    private void ApplyTheme()
    {
        bool light = _engine.Settings.HudTheme == "light";

        Resources["HudBg"] = Gradient(light
            ? ("#F4FFFFFF", "#E9EEF4F8")
            : ("#E623252C", "#D614161C"));
        Resources["HudBorder"] = Gradient(light
            ? ("#33000000", "#14000000")
            : ("#38FFFFFF", "#16FFFFFF"));

        SetBrush("KeyTextBrush", light ? "#1D1D1F" : "#F6F7FA");
        SetBrush("MouseTextBrush", light ? "#3A3A3C" : "#D6DDE8");
        SetBrush("KeyIconBrush", light ? "#2C2C2E" : "#DCE7FF");
        SetBrush("MouseIconBrush", light ? "#5A5A60" : "#C0CCDD");
        SetBrush("DividerBrush", light ? "#16000000" : "#22FFFFFF");
        SetBrush("SubTextBrush", light ? "#6E6E73" : "#9AA4B2");
        SetBrush("DownArrowBrush", light ? "#0A84FF" : "#5AC8FA");
        SetBrush("DownTextBrush", light ? "#0A84FF" : "#BFE6FF");
        SetBrush("UpArrowBrush", light ? "#1F9D44" : "#30D158");
        SetBrush("UpTextBrush", light ? "#1F9D44" : "#C4EFD0");
        SetBrush("AccentBrush", light ? "#0A84FF" : "#5AC8FA");

        HudShadow.Opacity = light ? 0.16 : 0.38;
        HudShadow.Color = Colors.Black;
    }

    private void SetBrush(string key, string hex) =>
        Resources[key] = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(hex));

    private static LinearGradientBrush Gradient((string a, string b) colors)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1)
        };
        brush.GradientStops.Add(new GradientStop(
            (Color)ColorConverter.ConvertFromString(colors.a), 0));
        brush.GradientStops.Add(new GradientStop(
            (Color)ColorConverter.ConvertFromString(colors.b), 1));
        return brush;
    }

    private void ApplyNetworkVisibility()
    {
        bool show = _engine.Settings.HudShowNetwork;
        NetPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        NetDivider.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Opacity = BaseOpacity();

        var s = _engine.Settings;
        if (s.WindowLeft.HasValue && s.WindowTop.HasValue && IsOnScreen(s.WindowLeft.Value, s.WindowTop.Value))
        {
            Left = s.WindowLeft.Value;
            Top = s.WindowTop.Value;
            UpdateDockState();
        }
        else
        {
            var work = CurrentWorkArea();
            double h = ActualHeight > 0 ? ActualHeight : 140;
            Left = work.Right - ExpandedWidth - 20;
            Top = work.Bottom - h - 120;
        }
    }

    private void RefreshNumbers()
    {
        UpdateFullscreenVisibility();

        var d = _engine.Today;
        KeyText.Text = UiFormat.Compact(d.KeyTotal);
        MouseText.Text = UiFormat.Compact(d.MouseTotal);

        ApplyNetworkVisibility();
        if (_engine.Settings.HudShowNetwork)
        {
            var (down, up) = _net.Sample();
            DownText.Text = NetSpeedSampler.Format(down);
            UpText.Text = NetSpeedSampler.Format(up);
        }

        UpdateExtras();
    }

    /// <summary>按设置刷新可选指标：活跃时长 / 实时键速 / 当前应用。</summary>
    private void UpdateExtras()
    {
        var s = _engine.Settings;
        var d = _engine.Today;

        bool showActive = s.HudShowActive;
        bool showKpm = s.HudShowKpm;
        bool showApp = s.HudShowApp;

        if (showActive)
            ActiveText.Text = "活跃 " + FormatHudDuration(d.ActiveSec);
        if (showKpm)
            KpmText.Text = "键速 " + _engine.GetKeyPerMinute() + "/分";

        string? app = null;
        if (showApp)
        {
            var raw = _engine.CurrentAppName;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                if (raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    raw = raw[..^4];
                // 仅使用应用页已解析好的中文名缓存，HUD 高频刷新不主动做磁盘/图标 IO。
                app = AppDisplay.GetCachedName(raw) ?? raw;
            }
        }

        ActiveText.Visibility = showActive ? Visibility.Visible : Visibility.Collapsed;
        KpmText.Visibility = showKpm ? Visibility.Visible : Visibility.Collapsed;
        AppText.Visibility = showApp && app != null ? Visibility.Visible : Visibility.Collapsed;
        if (app != null) AppText.Text = app;

        bool any = showActive || showKpm || (showApp && app != null);
        ExtraPanel.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FormatHudDuration(long sec)
    {
        if (sec < 60) return "<1m";
        long m = sec / 60;
        return m < 60 ? $"{m}m" : $"{m / 60}h {m % 60}m";
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_engine.Settings.WindowLocked) return;

        // 收起的小舌片：第一次按下/悬停先展开，不直接拖（小尺寸下拖动会让贴边判定失真）。
        if (_collapsed)
        {
            ExpandFromEdge();
            return;
        }

        // 拖动前清掉可能残留的尺寸动画锁定，保证按完整展开尺寸吸附。
        PrepareExpandedForDrag();
        try
        {
            DragMove();
            SnapToEdge();
        }
        catch { }
    }

    private void PrepareExpandedForDrag()
    {
        CancelBoundsAnimations();
        SizeToContent = SizeToContent.Height;
        Width = ExpandedWidth;
        MainPanel.Visibility = Visibility.Visible;
        MainPanel.Opacity = 1;
        CollapsedBar.Visibility = Visibility.Collapsed;
        Glass.Padding = ExpandedPadding;
        ApplyDockChrome();
    }

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        => _app.OpenDashboard();

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        _mouseOver = true;
        _hideTimer.Stop();
        Opacity = BaseOpacity();
        if (_collapsed)
            ExpandFromEdge();
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        _mouseOver = false;
        ScheduleCollapse();
    }

    private void ScheduleCollapse()
    {
        if (_docked && !_collapsed && AutoHideEnabled && !_mouseOver)
        {
            _hideTimer.Stop();
            _hideTimer.Start();
        }
    }

    /// <summary>拖动结束后，取距离最近且在阈值内的一条边吸附（上下左右均可）。</summary>
    private void SnapToEdge()
    {
        var work = CurrentWorkArea();
        double w = ActualWidth > 0 ? ActualWidth : ExpandedWidth;
        double h = ActualHeight > 0 ? ActualHeight : 120;

        double dl = Math.Abs(Left - work.Left);
        double dr = Math.Abs(work.Right - (Left + w));
        double dt = Math.Abs(Top - work.Top);
        double db = Math.Abs(work.Bottom - (Top + h));

        var edge = DockEdge.None;
        double best = SnapThreshold;
        if (dl < best) { best = dl; edge = DockEdge.Left; }
        if (dr < best) { best = dr; edge = DockEdge.Right; }
        if (dt < best) { best = dt; edge = DockEdge.Top; }
        if (db < best) { best = db; edge = DockEdge.Bottom; }

        _edge = edge;

        if (edge == DockEdge.None)
        {
            // 不吸附时也把窗口夹回工作区，避免拖到屏幕外丢失。
            Left = Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - w));
            Top = Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - h));
            ApplyDockChrome();
            SavePosition();
            return;
        }

        PlaceExpanded(work, w, h);
        ApplyDockChrome();
        SavePosition();
        ScheduleCollapse();
    }

    /// <summary>按停靠边把展开态窗口放到贴边位置，并把另一轴夹在工作区内。</summary>
    private void PlaceExpanded(Rect work, double w, double h)
    {
        switch (_edge)
        {
            case DockEdge.Left:
                Left = work.Left + EdgeGap;
                Top = Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - h));
                break;
            case DockEdge.Right:
                Left = work.Right - w - EdgeGap;
                Top = Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - h));
                break;
            case DockEdge.Top:
                Top = work.Top + EdgeGap;
                Left = Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - w));
                break;
            case DockEdge.Bottom:
                Top = work.Bottom - h - EdgeGap;
                Left = Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - w));
                break;
        }
    }

    /// <summary>启动恢复位置时，按小阈值判断当前是否贴在某条边上。</summary>
    private void UpdateDockState()
    {
        var work = CurrentWorkArea();
        double w = ActualWidth > 0 ? ActualWidth : ExpandedWidth;
        double h = ActualHeight > 0 ? ActualHeight : 120;

        double dl = Math.Abs(Left - work.Left);
        double dr = Math.Abs(work.Right - (Left + w));
        double dt = Math.Abs(Top - work.Top);
        double db = Math.Abs(work.Bottom - (Top + h));

        var edge = DockEdge.None;
        double best = DockThreshold;
        if (dl <= best) { best = dl; edge = DockEdge.Left; }
        if (dr <= best) { best = dr; edge = DockEdge.Right; }
        if (dt <= best) { best = dt; edge = DockEdge.Top; }
        if (db <= best) { best = db; edge = DockEdge.Bottom; }

        _edge = edge;
        ApplyDockChrome();
    }

    /// <summary>根据停靠边设置玻璃圆角（贴边侧直角）、把手方向与横竖形态。</summary>
    private void ApplyDockChrome()
    {
        double r = _collapsed ? 13 : 14;
        Glass.CornerRadius = _edge switch
        {
            DockEdge.Left => new CornerRadius(0, r, r, 0),
            DockEdge.Right => new CornerRadius(r, 0, 0, r),
            DockEdge.Top => new CornerRadius(0, 0, r, r),
            DockEdge.Bottom => new CornerRadius(r, r, 0, 0),
            _ => new CornerRadius(r)
        };

        // chevron 默认尖朝左；按边旋转到“向外拉出”的方向。
        PeekChevronRotate.Angle = _edge switch
        {
            DockEdge.Left => 180,
            DockEdge.Right => 0,
            DockEdge.Top => -90,
            DockEdge.Bottom => 90,
            _ => 0
        };

        bool horizontal = _edge is DockEdge.Top or DockEdge.Bottom;
        CollapsedBar.Width = horizontal ? PeekHorizontalW - 2 : PeekVerticalW - 2;
        CollapsedBar.Height = horizontal ? PeekHorizontalH - 2 : PeekVerticalH - 2;
    }

    /// <summary>贴边且鼠标离开后，把悬浮窗沿停靠边收成小胶囊。</summary>
    private void CollapseToEdge()
    {
        if (_collapsed || _edge == DockEdge.None) return;

        CancelBoundsAnimations();
        _collapsed = true;
        _animating = true;
        _hideTimer.Stop();

        var work = CurrentWorkArea();
        bool horizontal = _edge is DockEdge.Top or DockEdge.Bottom;
        double toW = horizontal ? PeekHorizontalW : PeekVerticalW;
        double toH = horizontal ? PeekHorizontalH : PeekVerticalH;

        double toL = Left, toT = Top;
        switch (_edge)
        {
            case DockEdge.Left:
                toL = work.Left;
                toT = Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - toH));
                break;
            case DockEdge.Right:
                toL = work.Right - toW;
                toT = Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - toH));
                break;
            case DockEdge.Top:
                toT = work.Top;
                toL = Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - toW));
                break;
            case DockEdge.Bottom:
                toT = work.Bottom - toH;
                toL = Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - toW));
                break;
        }

        // 固定窗口尺寸，避免 SizeToContent 在尺寸补间中抢高度。
        SizeToContent = SizeToContent.Manual;
        Width = ActualWidth;
        Height = ActualHeight;
        Glass.Padding = PeekPadding;
        ApplyDockChrome();

        CollapsedBar.Opacity = 0;
        CollapsedBar.Visibility = Visibility.Visible;
        CollapsedBar.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(90));
        fade.Completed += (_, _) =>
        {
            // 若淡出途中已被悬停展开打断，不能再把内容折叠。
            if (_collapsed) MainPanel.Visibility = Visibility.Collapsed;
        };
        MainPanel.BeginAnimation(OpacityProperty, fade);

        AnimateBounds(toW, toH, toL, toT, 180, () =>
        {
            // 收起态不持久化位置，设置里保留的是展开停靠位置。
        });
    }

    /// <summary>鼠标悬停小胶囊时滑回完整悬浮窗。</summary>
    private void ExpandFromEdge()
    {
        if (!_collapsed) return;

        CancelBoundsAnimations();
        _collapsed = false;
        _animating = true;
        _hideTimer.Stop();
        SizeToContent = SizeToContent.Manual;

        var work = CurrentWorkArea();

        Glass.Padding = ExpandedPadding;
        CollapsedBar.Visibility = Visibility.Collapsed;
        CollapsedBar.BeginAnimation(OpacityProperty, null);

        // 先在不改变窗口尺寸的前提下测量展开内容高度，作为补间目标。
        MainPanel.Opacity = 0;
        MainPanel.Visibility = Visibility.Visible;
        MainPanel.Measure(new Size(
            ExpandedWidth - ExpandedPadding.Left - ExpandedPadding.Right - 2,
            double.PositiveInfinity));
        double toH = MainPanel.DesiredSize.Height +
                     ExpandedPadding.Top + ExpandedPadding.Bottom + 2;
        if (toH < PeekVerticalH) toH = PeekVerticalH;

        double toW = ExpandedWidth;
        double toL = Left, toT = Top;
        switch (_edge)
        {
            case DockEdge.Left:
                toL = work.Left + EdgeGap;
                toT = Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - toH));
                break;
            case DockEdge.Right:
                toL = work.Right - toW - EdgeGap;
                toT = Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - toH));
                break;
            case DockEdge.Top:
                toT = work.Top + EdgeGap;
                toL = Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - toW));
                break;
            case DockEdge.Bottom:
                toT = work.Bottom - toH - EdgeGap;
                toL = Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - toW));
                break;
        }

        ApplyDockChrome();
        MainPanel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170)));

        AnimateBounds(toW, toH, toL, toT, 200, () =>
        {
            // 动画结束恢复高度自适应，并把最终值固化为本地值，避免 HoldEnd 锁住后续内容变化。
            SizeToContent = SizeToContent.Height;
            Width = ExpandedWidth;
            Height = double.NaN;
            Left = toL;
            Top = toT;
            SavePosition();
        });
    }

    /// <summary>同时补间窗口宽高与位置；结束后清除动画并写入终值，避免动画锁定属性。</summary>
    private void AnimateBounds(double toW, double toH, double toL, double toT, int ms, Action? done)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(ms);

        var wAnim = new DoubleAnimation(toW, dur) { EasingFunction = ease };
        var hAnim = new DoubleAnimation(toH, dur) { EasingFunction = ease };
        var lAnim = new DoubleAnimation(toL, dur) { EasingFunction = ease };
        var tAnim = new DoubleAnimation(toT, dur) { EasingFunction = ease };

        wAnim.Completed += (_, _) =>
        {
            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);
            BeginAnimation(TopProperty, null);

            Width = toW;
            Height = toH;
            Left = toL;
            Top = toT;

            _animating = false;
            done?.Invoke();
        };

        BeginAnimation(WidthProperty, wAnim);
        BeginAnimation(HeightProperty, hAnim);
        BeginAnimation(LeftProperty, lAnim);
        BeginAnimation(TopProperty, tAnim);
    }

    /// <summary>立即终止尺寸/位置/淡入淡出动画（用于打断收起/展开反转或开始拖动）。</summary>
    private void CancelBoundsAnimations()
    {
        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);
        MainPanel.BeginAnimation(OpacityProperty, null);
        CollapsedBar.BeginAnimation(OpacityProperty, null);
        _animating = false;
    }

    private void SavePosition()
    {
        if (!IsLoaded || _collapsed || _animating) return;
        _engine.Settings.WindowLeft = Left;
        _engine.Settings.WindowTop = Top;
    }

    /// <summary>保存的位置是否仍落在虚拟桌面（含副屏负坐标）附近，避免换显示器后丢失。</summary>
    private static bool IsOnScreen(double left, double top)
    {
        double vx = SystemParameters.VirtualScreenLeft;
        double vy = SystemParameters.VirtualScreenTop;
        double vRight = vx + SystemParameters.VirtualScreenWidth;
        double vBottom = vy + SystemParameters.VirtualScreenHeight;

        return left >= vx - 160 && left <= vRight - 40 &&
               top >= vy - 40 && top <= vBottom - 40;
    }

    // ---- 多显示器工作区：贴边/收起/展开都以窗口当前所在屏幕为准 ----

    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int CbSize;
        public NativeRect RcMonitor;
        public NativeRect RcWork;
        public uint DwFlags;
    }

    /// <summary>取窗口当前所在显示器的工作区（WPF 设备无关单位）；失败回退主屏。</summary>
    private Rect CurrentWorkArea()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                var hMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
                var mi = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
                if (hMonitor != IntPtr.Zero && GetMonitorInfo(hMonitor, ref mi))
                {
                    var dpi = VisualTreeHelper.GetDpi(this);
                    double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                    double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                    return new Rect(
                        mi.RcWork.Left / sx,
                        mi.RcWork.Top / sy,
                        (mi.RcWork.Right - mi.RcWork.Left) / sx,
                        (mi.RcWork.Bottom - mi.RcWork.Top) / sy);
                }
            }
        }
        catch { }

        return SystemParameters.WorkArea;
    }

    private void BuildMenu()
    {
        var menu = new ContextMenu();

        var miOpen = new MenuItem { Header = "打开 KeyStep 面板" };
        var miPause = new MenuItem { Header = "暂停计数" };
        var miLock = new MenuItem { Header = "锁定悬浮窗位置", IsCheckable = true };
        var miAutoHide = new MenuItem { Header = "贴边自动隐藏", IsCheckable = true };
        var miLight = new MenuItem { Header = "浅色外观", IsCheckable = true };
        var miHide = new MenuItem { Header = "隐藏悬浮窗" };
        var miExit = new MenuItem { Header = "退出" };

        miOpen.Click += (_, _) => _app.OpenDashboard();
        miPause.Click += (_, _) => { _app.TogglePause(); Sync(); };
        miLock.Click += (_, _) =>
        {
            _engine.Settings.WindowLocked = miLock.IsChecked;
            _engine.Save();
        };
        miAutoHide.Click += (_, _) =>
        {
            _engine.Settings.HudAutoHide = miAutoHide.IsChecked;
            _engine.Save();
            if (!miAutoHide.IsChecked && _collapsed)
                ExpandFromEdge();
        };
        miLight.Click += (_, _) =>
        {
            _engine.Settings.HudTheme = miLight.IsChecked ? "light" : "dark";
            _engine.Save();
            ApplyTheme();
        };
        miHide.Click += (_, _) => _app.ToggleFloating();
        miExit.Click += (_, _) => _app.ExitApp();

        menu.Items.Add(miOpen);
        menu.Items.Add(miPause);
        menu.Items.Add(new Separator());
        menu.Items.Add(miLock);
        menu.Items.Add(miAutoHide);
        menu.Items.Add(miLight);
        menu.Items.Add(miHide);
        menu.Items.Add(new Separator());
        menu.Items.Add(miExit);

        menu.Opened += (_, _) => Sync();
        ContextMenu = menu;

        void Sync()
        {
            miPause.Header = _engine.Settings.Paused ? "继续计数" : "暂停计数";
            miLock.IsChecked = _engine.Settings.WindowLocked;
            miAutoHide.IsChecked = _engine.Settings.HudAutoHide;
            miLight.IsChecked = _engine.Settings.HudTheme == "light";
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        SavePosition();
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
            _app.OnFloatingHidden();
        }
        base.OnClosing(e);
    }
}
