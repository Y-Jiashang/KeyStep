using System.IO;
using System.Windows;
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
    private DispatcherTimer? _restTimer;
    private double _restBaseActiveSec;
    private bool _restArmed;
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

        AutoStart.Set(settings.AutoStart);

        _hud = new MiniHudWindow(this);
        if (settings.FloatingVisible)
            _hud.Show();

        _tray = new TrayService(this);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _saveTimer.Tick += (_, _) => _engine.Save();
        _saveTimer.Start();

        // 久坐休息提醒：按“实际活跃秒数”计时，离开/暂停不累计。
        _restTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _restTimer.Tick += (_, _) => CheckRestReminder();
        _restTimer.Start();

        // 调试/深链：KeyStep.exe --dashboard 启动时直接打开面板。
        if (e.Args.Any(a => string.Equals(a, "--dashboard", StringComparison.OrdinalIgnoreCase)))
            OpenDashboard();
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

        int minutes = Math.Clamp(s.RestReminderMinutes, 5, 240);
        if (active - _restBaseActiveSec >= minutes * 60)
        {
            _tray?.Notify("该休息一下了",
                $"已连续操作约 {minutes} 分钟，起身活动一下、喝口水吧。");
            _restBaseActiveSec = active;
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
