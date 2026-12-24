using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using KeyStep.Core;

namespace KeyStep.UI;

public partial class MiniHudWindow : Window
{
    private readonly App _app;
    private readonly StatsEngine _engine;
    private readonly NetSpeedSampler _net = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _fadeTimer;

    private bool _docked;
    private bool _mouseOver;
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

        _fadeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _fadeTimer.Tick += (_, _) =>
        {
            _fadeTimer.Stop();
            if (_docked && !_mouseOver)
                Opacity = BaseOpacity() * 0.3;
        };

        RefreshNumbers();
    }

    private double BaseOpacity() => Math.Clamp(_engine.Settings.WindowOpacity, 0.3, 1.0);

    /// <summary>设置面板调整透明度/网速/主题后立即应用。</summary>
    public void RefreshAppearance()
    {
        _fadeTimer.Stop();
        Opacity = BaseOpacity();
        ApplyNetworkVisibility();
        UpdateExtras();
        ApplyTheme();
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
            var work = SystemParameters.WorkArea;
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
            app = _engine.CurrentAppName;
            if (!string.IsNullOrWhiteSpace(app))
            {
                if (app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    app = app[..^4];
            }
            else
            {
                app = null;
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
        _fadeTimer.Stop();
        Opacity = BaseOpacity();
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        _mouseOver = false;
        if (_docked)
        {
            _fadeTimer.Stop();
            _fadeTimer.Start();
        }
    }

    /// <summary>拖动结束后，若靠近左右边缘则吸附。</summary>
    private void SnapToEdge()
    {
        var work = SystemParameters.WorkArea;
        const double threshold = 72;

        if (Left - work.Left <= threshold)
        {
            Left = work.Left + 2;
            _docked = true;
        }
        else if (work.Right - (Left + Width) <= threshold)
        {
            Left = work.Right - Width - 2;
            _docked = true;
        }
        else
        {
            _docked = false;
        }

        Top = Math.Clamp(Top, work.Top, work.Bottom - ActualHeight);
        SavePosition();

        if (!_mouseOver && _docked)
        {
            _fadeTimer.Stop();
            _fadeTimer.Start();
        }
        else
        {
            Opacity = BaseOpacity();
        }
    }

    private void UpdateDockState()
    {
        var work = SystemParameters.WorkArea;
        _docked = Left <= work.Left + 6 || Left + Width >= work.Right - 6;
    }

    private void SavePosition()
    {
        if (!IsLoaded) return;
        _engine.Settings.WindowLeft = Left;
        _engine.Settings.WindowTop = Top;
    }

    private static bool IsOnScreen(double left, double top)
    {
        var work = SystemParameters.WorkArea;
        return left >= work.Left - 120 && left <= work.Right - 40 &&
               top >= work.Top - 40 && top <= work.Bottom - 40;
    }

    private void BuildMenu()
    {
        var menu = new ContextMenu();

        var miOpen = new MenuItem { Header = "打开 KeyStep 面板" };
        var miPause = new MenuItem { Header = "暂停计数" };
        var miLock = new MenuItem { Header = "锁定悬浮窗位置", IsCheckable = true };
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
