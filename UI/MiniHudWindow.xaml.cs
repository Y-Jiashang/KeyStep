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
    private const double PeekWidth = 20;
    private static readonly Thickness ExpandedPadding = new(10, 8, 10, 8);
    private static readonly Thickness PeekPadding = new(3, 6, 3, 6);

    private bool _docked;
    private string? _dockSide; // "left" / "right" / null
    private bool _mouseOver;
    private bool _collapsed;
    private bool _animating;
    public bool AllowClose { get; set; }

    public MiniHudWindow(App app)
    {
        _app = app;
        _engine = app.Engine;

        InitializeComponent();
        ApplyTheme();
        BuildMenu();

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

        if (!AutoHideEnabled && _collapsed)
            ExpandFromEdge();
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
            Left = work.Right - Width - 20;
            Top = work.Bottom - Height - 120;
        }
    }

    private void RefreshNumbers()
    {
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
        // 展开/收起动画进行中不进入拖动，避免位置动画与 DragMove 抢占 Left。
        if (_animating) return;
        try
        {
            DragMove();
            SnapToEdge();
        }
        catch { }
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

    /// <summary>拖动结束后，若靠近左右边缘则吸附。</summary>
    private void SnapToEdge()
    {
        var work = CurrentWorkArea();
        const double threshold = 96;

        if (Left - work.Left <= threshold)
        {
            _dockSide = "left";
            Left = work.Left + 2;
            _docked = true;
        }
        else if (work.Right - (Left + Width) <= threshold)
        {
            _dockSide = "right";
            Left = work.Right - ExpandedWidth - 2;
            _docked = true;
        }
        else
        {
            _docked = false;
            _dockSide = null;
        }

        Top = Math.Clamp(Top, work.Top, work.Bottom - ActualHeight);
        SavePosition();
        ScheduleCollapse();
    }

    private void UpdateDockState()
    {
        var work = CurrentWorkArea();
        if (Left <= work.Left + 6)
        {
            _docked = true;
            _dockSide = "left";
        }
        else if (Left + Width >= work.Right - 6)
        {
            _docked = true;
            _dockSide = "right";
        }
        else
        {
            _docked = false;
            _dockSide = null;
        }
    }

    /// <summary>贴边且鼠标离开后，把悬浮窗缩成边缘小条。</summary>
    private void CollapseToEdge()
    {
        if (_collapsed || !_docked || _dockSide == null) return;

        _collapsed = true;
        _animating = true;
        _hideTimer.Stop();

        var work = CurrentWorkArea();
        double targetLeft = _dockSide == "left"
            ? work.Left + 2
            : work.Right - PeekWidth - 2;

        Glass.Padding = PeekPadding;
        ChevronFlip.ScaleX = _dockSide == "left" ? -1 : 1;

        CollapsedBar.Visibility = Visibility.Visible;
        CollapsedBar.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));

        var contentFade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(90));
        contentFade.Completed += (_, _) => MainPanel.Visibility = Visibility.Collapsed;
        MainPanel.BeginAnimation(OpacityProperty, contentFade);

        AnimateWindow(PeekWidth, targetLeft, 180);
    }

    /// <summary>鼠标悬停小条时滑回完整悬浮窗。</summary>
    private void ExpandFromEdge()
    {
        if (!_collapsed) return;

        _collapsed = false;
        _animating = true;
        _hideTimer.Stop();

        var work = CurrentWorkArea();
        double targetLeft = _dockSide == "left"
            ? work.Left + 2
            : work.Right - ExpandedWidth - 2;

        Glass.Padding = ExpandedPadding;
        CollapsedBar.Visibility = Visibility.Collapsed;
        CollapsedBar.BeginAnimation(OpacityProperty, null);

        MainPanel.Visibility = Visibility.Visible;
        MainPanel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));

        AnimateWindow(ExpandedWidth, targetLeft, 200);
    }

    private void AnimateWindow(double toWidth, double toLeft, int ms)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var widthAnim = new DoubleAnimation(toWidth, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(toLeft, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease };

        widthAnim.Completed += (_, _) =>
        {
            _animating = false;
            if (!_collapsed) SavePosition();
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(LeftProperty, leftAnim);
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
