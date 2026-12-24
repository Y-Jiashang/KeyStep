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
    private DispatcherTimer? _periodicTimer;
    private double _restBaseActiveSec;
    private bool _restArmed;
    private double _waterBaseActiveSec;
    private bool _waterArmed;
    private string? _goalCycleKey;
    private bool _goalNotified;
    private bool _backupRunning;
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

        // 开机自启以注册表实际状态为准：安装包勾选写入后，首次启动不会被设置默认值覆盖；
        // 若设置里是开启但注册表项丢失（如被外部清理），则补写修复。
        bool osAutoStart = AutoStart.IsEnabled();
        if (osAutoStart != settings.AutoStart)
        {
            if (osAutoStart)
            {
                settings.AutoStart = true;
                _store.SaveSettings(settings);
            }
            else if (settings.AutoStart)
            {
                AutoStart.Set(true);
            }
        }

        _hud = new MiniHudWindow(this);
        if (settings.FloatingVisible)
            _hud.Show();

        _tray = new TrayService(this);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _saveTimer.Tick += (_, _) => _engine.Save();
        _saveTimer.Start();

        // 周期任务：久坐 / 喝水提醒、目标达成通知、每日自动备份检查。
        _periodicTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _periodicTimer.Tick += (_, _) => RunPeriodicTasks();
        _periodicTimer.Start();

        PrimeGoalState();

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

    /// <summary>设置页切换喝水提醒或调整时长后，以当前活跃时长重新起算。</summary>
    public void ResetWaterBaseline()
    {
        _waterBaseActiveSec = Engine.Today.ActiveSec;
        _waterArmed = true;
    }

    private void RunPeriodicTasks()
    {
        // 面板是否打开都不影响后台提醒与备份。
        CheckRestReminder();
        CheckWaterReminder();
        CheckGoalNotify();
        CheckAutoBackup();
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

    /// <summary>启动时若已经达成目标，不补弹通知，只把当前周期标记为已通知。</summary>
    private void PrimeGoalState()
    {
        var s = Engine.Settings;
        _goalCycleKey = GoalCycleKey(s.LastResetAt);
        _goalNotified = s.GoalNotifyEnabled && s.DailyGoal > 0 &&
                        Engine.Today.KeyTotal >= s.DailyGoal;
    }

    private void CheckGoalNotify()
    {
        var s = Engine.Settings;
        if (!s.GoalNotifyEnabled || s.DailyGoal <= 0 || s.Paused) return;

        string key = GoalCycleKey(s.LastResetAt);
        if (key != _goalCycleKey)
        {
            // 跨天或周期重置开启了新周期，重新获得一次通知机会。
            _goalCycleKey = key;
            _goalNotified = false;
        }

        if (_goalNotified) return;

        if (Engine.Today.KeyTotal >= s.DailyGoal)
        {
            _goalNotified = true;
            _tray?.Notify("今日目标已达成",
                $"今天已敲击 {Engine.Today.KeyTotal:N0} 次，完成 {s.DailyGoal:N0} 的目标，稳！");
        }
    }

    private static string GoalCycleKey(string? lastResetAt) =>
        DateTime.Now.ToString("yyyy-MM-dd") + "|" + (lastResetAt ?? "");

    private void CheckAutoBackup()
    {
        var s = Engine.Settings;
        if (!s.AutoBackupEnabled || _backupRunning || string.IsNullOrEmpty(DataDir)) return;

        string today = DateTime.Now.ToString("yyyy-MM-dd");
        if (s.LastAutoBackupDate == today) return;

        string dir = DataDir;
        int keep = Math.Clamp(s.AutoBackupKeep, 1, 50);

        // 先同步落盘，再后台压缩，避免压缩到一半的内存数据。
        try { Engine.Save(); } catch { }

        _backupRunning = true;
        s.LastAutoBackupDate = today;
        try { Engine.Save(); } catch { }

        Task.Run(() =>
        {
            try
            {
                BackupService.CreateAutoBackup(dir);
                BackupService.PurgeOldAutoBackups(dir, keep);
            }
            catch (Exception ex)
            {
                LogError("AutoBackup", ex);
            }
            finally
            {
                _backupRunning = false;
            }
        });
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
