using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using KeyStep.Core;
using KeyStep.UI;

namespace KeyStep;

public partial class App : Application
{
    private Mutex? _mutex;
    private DataStore? _store;
    private StatsEngine? _engine;
    private InputHook? _hook;
    private TrayService? _tray;
    private MiniHudWindow? _hud;
    private DashboardWindow? _dashboard;
    private DispatcherTimer? _saveTimer;
    private DispatcherTimer? _periodicTimer;
    private double _restBaseActiveSec;
    private bool _restArmed;
    private double _waterBaseActiveSec;
    private bool _waterArmed;
    private bool _exiting;

    public StatsEngine Engine =>
        _engine ?? throw new InvalidOperationException("引擎尚未初始化");

    public string DataDir => _store?.RootDir ?? "";

    public bool IsFloatingVisible => _hud?.IsVisible == true;

    private static readonly string ErrorLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "KeyStep", "error.log");

    private static void LogError(string source, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ErrorLogPath)!);
            File.AppendAllText(ErrorLogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}\n{ex}\n\n");
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // 苹果风不使用 WPF 默认的点状键盘焦点框；窗口缩放/重新显示后它还可能错位残留在边缘。
        // 输入框聚焦已有蓝色描边、按钮有按压态，这里统一移除焦点装饰虚线。
        EventManager.RegisterClassHandler(typeof(FrameworkElement),
            UIElement.PreviewGotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler((sender, _) =>
            {
                if (sender is FrameworkElement fe && fe.FocusVisualStyle != null)
                    fe.FocusVisualStyle = null;
            }));

        DispatcherUnhandledException += (_, args) =>
            LogError("DispatcherUnhandledException", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogError("AppDomainUnhandledException",
                args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString()));

        _mutex = new Mutex(true, "Local\\KeyStep_SingleInstance_v1", out bool createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);

        _store = new DataStore();
        var settings = _store.LoadSettings();

        _engine = new StatsEngine(_store, settings);

        _hook = new InputHook();
        _hook.KeyDown += (vk, repeat) => _engine.OnKey(vk, repeat);
        _hook.MouseEvent += data => _engine.OnMouse(data);
        _hook.Start();

        // 开机自启以注册表实际状态为准：安装包勾选写入后，首次启动不会被设置默认值覆盖；
        // 若设置里是开启但注册表项丢失（如被外部清理），则补写修复。
        bool osAutoStart = AutoStart.IsEnabled();
        if (osAutoStart != settings.AutoStart)
        {
            if (osAutoStart)
            {
                // 安装包勾选写入或外部补写：尊重该选择并回写设置。
                settings.AutoStart = true;
                _store.SaveSettings(settings);
            }
            else if (settings.AutoStart)
            {
                AutoStart.Set(true);
            }
        }

        // 期望开启时，把 Run 值校正为当前 exe 路径：覆盖安装目录迁移或旧版本残留路径。
        if (settings.AutoStart)
        {
            var currentPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(currentPath) &&
                !string.Equals(AutoStart.GetExePath(), currentPath, StringComparison.OrdinalIgnoreCase))
            {
                AutoStart.Set(true);
            }
        }

        _hud = new MiniHudWindow(this);
        if (settings.FloatingVisible)
            _hud.Show();

        _tray = new TrayService(this);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        // 后台保存，避免周期性磁盘写入占用 UI/鼠标钩子线程造成顿挫。
        _saveTimer.Tick += (_, _) => _engine.RequestSave();
        _saveTimer.Start();

        // 周期任务：久坐 / 喝水提醒。
        _periodicTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _periodicTimer.Tick += (_, _) => RunPeriodicTasks();
        _periodicTimer.Start();

        // 调试/深链：KeyStep.exe --dashboard 启动时直接打开面板。
        if (e.Args.Any(a => string.Equals(a, "--dashboard", StringComparison.OrdinalIgnoreCase)))
            OpenDashboard();

        ScheduleSilentUpdateCheck();
    }

    /// <summary>启动后延迟静默检查一次更新；同一版本只托盘提醒一次，离线或失败均不打扰。</summary>
    private void ScheduleSilentUpdateCheck()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(12));

                var settings = Engine.Settings;
                if (!settings.AutoCheckUpdates) return;

                var av = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                var current = av != null
                    ? new Version(av.Major, av.Minor, av.Build)
                    : new Version(0, 0, 0);

                var info = await new UpdateService(current).CheckLatestAsync();
                if (info == null || info.LatestVersion <= current) return;
                if (string.Equals(settings.LastUpdateNotifiedTag, info.Tag, StringComparison.OrdinalIgnoreCase))
                    return;

                settings.LastUpdateNotifiedTag = info.Tag;
                Engine.Save();

                Dispatcher.Invoke(() => _tray?.Notify(
                    "发现 KeyStep 新版本",
                    $"{info.Tag} 已发布，可在「设置 → 软件更新」中下载并安装。"));
            }
            catch { /* 静默检查失败不影响使用 */ }
        });
    }

    public void OpenDashboard()
    {
        if (_dashboard == null)
        {
            _dashboard = new DashboardWindow(this);
            _dashboard.Closed += (_, _) => _dashboard = null;
        }

        if (!_dashboard.IsVisible)
            _dashboard.Show();

        if (_dashboard.WindowState == WindowState.Minimized)
            _dashboard.WindowState = WindowState.Normal;

        _dashboard.Activate();
        _dashboard.RefreshAll();
    }

    public void RefreshHudAppearance() => _hud?.RefreshAppearance();

    /// <summary>设置页切换休息提醒或调整时长后，以当前活跃时长重新起算。</summary>
    public void ResetRestBaseline()
    {
        _restBaseActiveSec = Engine.Today.ActiveSec;
        _restArmed = true;
    }

    /// <summary>设置页切换喝水提醒或调整时长后，以当前活跃时长重新起算。</summary>
    public void ResetWaterBaseline()
    {
        _waterBaseActiveSec = Engine.Today.ActiveSec;
        _waterArmed = true;
    }

    private void RunPeriodicTasks()
    {
        // 面板是否打开都不影响后台提醒。
        CheckRestReminder();
        CheckWaterReminder();
    }

    private void CheckRestReminder()
    {
        var s = Engine.Settings;
        if (!s.RestReminderEnabled || s.Paused)
        {
            _restArmed = false;
            return;
        }

        double active = Engine.Today.ActiveSec;

        // 刚开启 / 从暂停恢复 / 周期重置导致计数回退时，重新锚定。
        if (!_restArmed || active < _restBaseActiveSec)
        {
            _restBaseActiveSec = active;
            _restArmed = true;
            return;
        }

        int minutes = Math.Clamp(s.RestReminderMinutes, 1, 240);
        if (active - _restBaseActiveSec >= minutes * 60)
        {
            _tray?.Notify("该休息一下了",
                $"已连续操作约 {minutes} 分钟，起身活动一下、看看远处吧。");
            _restBaseActiveSec = active;
        }
    }

    private void CheckWaterReminder()
    {
        var s = Engine.Settings;
        if (!s.WaterReminderEnabled || s.Paused)
        {
            _waterArmed = false;
            return;
        }

        double active = Engine.Today.ActiveSec;
        if (!_waterArmed || active < _waterBaseActiveSec)
        {
            _waterBaseActiveSec = active;
            _waterArmed = true;
            return;
        }

        int minutes = Math.Clamp(s.WaterReminderMinutes, 1, 240);
        if (active - _waterBaseActiveSec >= minutes * 60)
        {
            _tray?.Notify("该喝水啦",
                $"已连续操作约 {minutes} 分钟，起身接杯水，顺便活动一下吧。");
            _waterBaseActiveSec = active;
        }
    }

    public void TogglePause()
    {
        Engine.Settings.Paused = !Engine.Settings.Paused;
        Engine.Save();
    }

    public void ToggleDistance()
    {
        Engine.Settings.TrackMouseDistance = !Engine.Settings.TrackMouseDistance;
        Engine.Save();
    }

    public void ToggleApps()
    {
        Engine.Settings.TrackApps = !Engine.Settings.TrackApps;
        Engine.Save();
    }

    public void ToggleAutoStart()
    {
        var s = Engine.Settings;
        s.AutoStart = !s.AutoStart;
        AutoStart.Set(s.AutoStart);
        Engine.Save();
    }

    public void SetMetric(string metric)
    {
        Engine.Settings.TrayMetric = metric;
        Engine.Save();
    }

    public void ToggleFloating()
    {
        if (_hud == null) return;

        if (_hud.IsVisible)
        {
            _hud.Hide();
            Engine.Settings.FloatingVisible = false;
        }
        else
        {
            _hud.Show();
            _hud.Activate();
            Engine.Settings.FloatingVisible = true;
        }

        Engine.Save();
    }

    public void OnFloatingHidden()
    {
        Engine.Settings.FloatingVisible = false;
        Engine.Save();
    }

    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;

        _saveTimer?.Stop();
        _periodicTimer?.Stop();

        try
        {
            Engine.Save();
            _hook?.Dispose();
            _tray?.Dispose();

            if (_hud != null)
            {
                _hud.AllowClose = true;
                _hud.Close();
            }
            if (_dashboard != null)
            {
                _dashboard.AllowClose = true;
                _dashboard.Close();
            }

            _engine?.Dispose();
        }
        finally
        {
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _saveTimer?.Stop();
            _periodicTimer?.Stop();
            _hook?.Dispose();
            _tray?.Dispose();
            _engine?.Dispose();
            _mutex?.ReleaseMutex();
            _mutex?.Dispose();
        }
        catch { }

        base.OnExit(e);
    }
}
