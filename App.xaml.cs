using System.Diagnostics;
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
    private HealthTracker? _health;
    private ReminderPopupWindow? _reminderPopup;
    private HealthKind? _currentPopupKind;
    private readonly Queue<(HealthKind Kind, string Title, string Message)> _reminderQueue = new();
    private bool _sessionLocked;
    private bool _suspended;
    private bool _exiting;
    // 恢复备份场景：文件已被备份内容覆盖，退出时绝不能再用内存数据落盘。
    private bool _skipPersistOnExit;

    public StatsEngine Engine =>
        _engine ?? throw new InvalidOperationException("引擎尚未初始化");

    public HealthTracker Health =>
        _health ?? throw new InvalidOperationException("健康提醒尚未初始化");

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

        _health = new HealthTracker(settings, _store);
        _health.Due += OnHealthDue;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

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

        // 周期任务：健康提醒调度（5 秒粒度，支持真实时间 / 活跃时长两种口径）。
        _periodicTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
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

    /// <summary>设置页切换休息提醒或调整时长后，按当前间隔重新起算。</summary>
    public void ResetRestBaseline() => _health?.ResetTimer(HealthKind.Rest);

    /// <summary>设置页切换喝水提醒或调整时长后，按当前间隔重新起算。</summary>
    public void ResetWaterBaseline() => _health?.ResetTimer(HealthKind.Water);

    /// <summary>设置页切换护眼提醒或调整时长后重新起算。</summary>
    public void ResetEyeBaseline() => _health?.ResetTimer(HealthKind.Eye);

    /// <summary>切换计时模式后，所有提醒按新模式与间隔重新起算。</summary>
    public void ResetAllHealthTimers() => _health?.ResetAllTimers();

    /// <summary>喝水弹窗 / 面板确认一杯。</summary>
    public void AddWaterCup() => _health?.AddWaterCup();

    /// <summary>设置页“发送测试提醒”：走一次与真实到点相同的通知通道。</summary>
    public void TestReminder(HealthKind kind)
    {
        var (title, message) = kind switch
        {
            HealthKind.Water => ("该喝水啦", "这是喝水提醒预览，正式提醒会按设定间隔出现。"),
            HealthKind.Eye => ("让眼睛休息 20 秒", "这是护眼提醒预览：看约 6 米外 20 秒，并多眨眼。"),
            _ => ("该起身活动啦", "这是久坐提醒预览：起身走动、伸展肩颈、看看远处。")
        };
        EnqueueReminder(kind, title, message, priority: true, force: true);
    }

    private void RunPeriodicTasks()
    {
        var s = Engine.Settings;
        bool systemAway = _suspended || (s.PauseReminderOnLock && _sessionLocked);
        bool blocked = s.Paused || RemindersMuted(s) || systemAway;
        _health?.Tick(Engine.Today.ActiveSec, blocked);
    }

    /// <summary>全屏应用或固定免打扰时段内静默健康提醒。</summary>
    private static bool RemindersMuted(Settings s)
    {
        if (s.ReminderQuietFullscreen && FullScreenDetector.IsFullscreen())
            return true;
        if (s.ReminderQuietHours && InQuietHours(s.ReminderQuietStart, s.ReminderQuietEnd))
            return true;
        return false;
    }

    /// <summary>判断当前是否在 HH:mm 区间内；start&gt;end 时按跨夜处理，两端相等视为未设置。</summary>
    private static bool InQuietHours(string? start, string? end)
    {
        if (!TryParseHourMinute(start, out int sh) || !TryParseHourMinute(end, out int eh) || sh == eh)
            return false;

        var now = DateTime.Now;
        int cur = now.Hour * 60 + now.Minute;
        return sh < eh
            ? cur >= sh && cur < eh
            : cur >= sh || cur < eh;
    }

    private static bool TryParseHourMinute(string? text, out int minutes)
    {
        minutes = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split(':');
        if (parts.Length < 2 ||
            !int.TryParse(parts[0], out int h) ||
            !int.TryParse(parts[1], out int m)) return false;
        if (h is < 0 or > 23 || m is < 0 or > 59) return false;
        minutes = h * 60 + m;
        return true;
    }

    private void OnHealthDue(HealthKind kind, string title, string message)
    {
        Dispatcher.Invoke(() => EnqueueReminder(kind, title, message));
    }

    /// <summary>
    /// 健康提醒统一走应用内卡片：已有卡片时排队串行展示，同类不重复堆叠；
    /// 不再使用系统托盘气泡，避免卡片与系统通知同时出现。
    /// </summary>
    private void EnqueueReminder(HealthKind kind, string title, string message,
        bool priority = false, bool force = false)
    {
        var s = Engine.Settings;

        if (s.ReminderSoundEnabled)
        {
            try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
        }

        // 非强制（真实到点）且关闭了卡片：不弹卡片，也不发系统通知；提示音是独立开关。
        if (!force && !s.ReminderPopupEnabled) return;

        if (priority)
        {
            _reminderQueue.Clear();
            if (_reminderPopup != null)
            {
                try { _reminderPopup.Close(); } catch { }
                _reminderPopup = null;
                _currentPopupKind = null;
            }
            PresentReminder(kind, title, message);
            return;
        }

        // 同一类提醒正在展示或已在队列中，不重复排队。
        if (_currentPopupKind == kind) return;
        if (_reminderQueue.Any(n => n.Kind == kind)) return;

        if (_reminderPopup == null || !_reminderPopup.IsVisible)
            PresentReminder(kind, title, message);
        else
            _reminderQueue.Enqueue((kind, title, message));
    }

    private void PresentReminder(HealthKind kind, string title, string message)
    {
        if (_exiting) return;

        var s = Engine.Settings;
        var popup = new ReminderPopupWindow(kind, title, message, s.ReminderSnoozeMinutes);
        popup.OnSnooze = () => _health?.Snooze(kind);
        popup.OnDrink = () => _health?.AddWaterCup();
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_reminderPopup, popup))
            {
                _reminderPopup = null;
                _currentPopupKind = null;
            }

            if (_exiting) return;
            // 在 Close 事件内同步弹出下一个窗口可能引发重入，放到 Dispatcher 空闲时处理。
            Dispatcher.BeginInvoke(new Action(DrainReminderQueue));
        };

        _currentPopupKind = kind;
        _reminderPopup = popup;
        popup.Show();
    }

    private void DrainReminderQueue()
    {
        if (_exiting) return;
        if (_reminderPopup != null && _reminderPopup.IsVisible) return;

        while (_reminderQueue.Count > 0)
        {
            var next = _reminderQueue.Dequeue();

            // 排队期间用户关闭了卡片开关：丢弃剩余视觉提醒（提示音已在入队时响过）。
            if (!Engine.Settings.ReminderPopupEnabled)
            {
                _reminderQueue.Clear();
                return;
            }
            if (_currentPopupKind == next.Kind) continue;

            PresentReminder(next.Kind, next.Title, next.Message);
            return;
        }
    }

    private void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock)
            _sessionLocked = true;
        else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock)
            _sessionLocked = false;
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
            _suspended = true;
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            _suspended = false;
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

    /// <summary>托盘菜单切换悬浮窗点击穿透；开启时提示唯一的恢复入口。</summary>
    public void ToggleClickThrough()
    {
        bool on = !Engine.Settings.HudClickThrough;
        SetClickThrough(on);
        if (on)
            _tray?.Notify("悬浮窗已开启点击穿透",
                "鼠标会直接操作下方窗口；要拖动或展开悬浮窗时，右键托盘图标取消“点击穿透”。");
    }

    /// <summary>设置页/托盘统一写入穿透开关并立即应用到悬浮窗。</summary>
    public void SetClickThrough(bool on)
    {
        Engine.Settings.HudClickThrough = on;
        Engine.Save();
        _hud?.ApplyClickThrough();
    }

    /// <summary>恢复备份后重启：先拉起新进程，再优雅落盘退出当前实例。</summary>
    public void Restart()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    UseShellExecute = true
                });
            }
        }
        catch { }
        ExitApp();
    }

    /// <summary>
    /// 恢复备份前调用：停掉周期落盘定时器并把当前内存数据最后保存一次，
    /// 让随后生成的安全包与磁盘数据保持静止、最新。
    /// </summary>
    public void PrepareForRestore()
    {
        _skipPersistOnExit = true;
        _saveTimer?.Stop();
        _periodicTimer?.Stop();
        try { Engine.Save(); } catch { }
    }

    /// <summary>恢复完成后重启：延迟到本进程退出、单实例 Mutex 释放后再拉起，且退出不再落盘。</summary>
    public void RestartAfterRestore()
    {
        ScheduleRelaunchAfterExit();
        ExitApp();
    }

    private void ScheduleRelaunchAfterExit()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;

            // 用系统自带 PowerShell 等待当前进程真正结束后再启动，避免单实例互斥导致新实例自杀。
            string escaped = exe.Replace("'", "''");
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments =
                    $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command " +
                    $"\"Wait-Process -Id {Environment.ProcessId} -Timeout 20 -ErrorAction SilentlyContinue; " +
                    $"Start-Process -FilePath '{escaped}'\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
        }
        catch { }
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
            if (!_skipPersistOnExit) Engine.Save();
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
            try { _reminderPopup?.Close(); } catch { }

            // 恢复备份时磁盘已是备份内容，Engine.Dispose 内部还会 Save，必须整体跳过。
            if (!_skipPersistOnExit) _engine?.Dispose();
        }
        finally
        {
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        _reminderQueue.Clear();
        try { _reminderPopup?.Close(); } catch { }
        try
        {
            _saveTimer?.Stop();
            _periodicTimer?.Stop();
            Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            try { _health?.Save(); } catch { }
            _hook?.Dispose();
            _tray?.Dispose();
            if (!_skipPersistOnExit) _engine?.Dispose();
            _mutex?.ReleaseMutex();
            _mutex?.Dispose();
        }
        catch { }

        base.OnExit(e);
    }
}
