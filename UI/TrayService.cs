using System.IO;
using System.Windows.Threading;
using KeyStep.Core;
using SD = System.Drawing;
using SWF = System.Windows.Forms;

namespace KeyStep.UI;

/// <summary>托盘：单个静态品牌图标，悬停看明细，右键菜单，单击打开面板。</summary>
public sealed class TrayService : IDisposable
{
    private readonly App _app;
    private readonly StatsEngine _engine;
    private readonly SWF.NotifyIcon _notify;
    private readonly DispatcherTimer _timer;
    private SD.Icon? _icon;
    private string _lastTip = "";

    private readonly SWF.ToolStripMenuItem _miWindow;
    private readonly SWF.ToolStripMenuItem _miPause;
    private readonly SWF.ToolStripMenuItem _miDistance;
    private readonly SWF.ToolStripMenuItem _miApps;
    private readonly SWF.ToolStripMenuItem _miClickThrough;
    private readonly SWF.ToolStripMenuItem _miAutoStart;

    public TrayService(App app)
    {
        _app = app;
        _engine = app.Engine;

        _icon = LoadTrayIcon();

        _notify = new SWF.NotifyIcon
        {
            Visible = true,
            Icon = _icon,
            Text = "KeyStep 键步"
        };

        _notify.MouseClick += (_, e) =>
        {
            if (e.Button == SWF.MouseButtons.Left)
                _app.OpenDashboard();
        };

        var menu = new SWF.ContextMenuStrip();

        var miOpen = new SWF.ToolStripMenuItem("打开 KeyStep 面板");
        _miWindow = new SWF.ToolStripMenuItem("显示悬浮窗");
        _miPause = new SWF.ToolStripMenuItem("暂停计数");
        _miDistance = new SWF.ToolStripMenuItem("统计鼠标移动距离（默认关）");
        _miApps = new SWF.ToolStripMenuItem("按应用统计（默认关）");
        _miClickThrough = new SWF.ToolStripMenuItem("悬浮窗点击穿透");
        _miAutoStart = new SWF.ToolStripMenuItem("开机自启");
        var exit = new SWF.ToolStripMenuItem("退出 KeyStep");

        var boldFont = new SD.Font("Segoe UI", 9f, SD.FontStyle.Bold);
        miOpen.Font = boldFont;

        miOpen.Click += (_, _) => _app.OpenDashboard();
        _miWindow.Click += (_, _) => { _app.ToggleFloating(); SyncMenu(); };
        _miPause.Click += (_, _) => { _app.TogglePause(); SyncMenu(); };
        _miDistance.Click += (_, _) => { _app.ToggleDistance(); SyncMenu(); };
        _miApps.Click += (_, _) => { _app.ToggleApps(); SyncMenu(); };
        _miClickThrough.Click += (_, _) => { _app.ToggleClickThrough(); SyncMenu(); };
        _miAutoStart.Click += (_, _) => { _app.ToggleAutoStart(); SyncMenu(); };
        exit.Click += (_, _) => _app.ExitApp();

        menu.Items.Add(miOpen);
        menu.Items.Add(_miWindow);
        menu.Items.Add(_miPause);
        menu.Items.Add(new SWF.ToolStripSeparator());
        menu.Items.Add(_miDistance);
        menu.Items.Add(_miApps);
        menu.Items.Add(_miClickThrough);
        menu.Items.Add(_miAutoStart);
        menu.Items.Add(new SWF.ToolStripSeparator());
        menu.Items.Add(exit);

        menu.Opening += (_, _) => SyncMenu();
        _notify.ContextMenuStrip = menu;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshTooltip();
        _timer.Start();

        RefreshTooltip();
    }

    private static SD.Icon? LoadTrayIcon()
    {
        try
        {
            var info = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app.ico"));
            if (info == null) return null;
            using Stream src = info.Stream;
            // 托盘按 32px 取帧，系统再缩放到 DPI 尺寸。
            return new SD.Icon(src, new SD.Size(32, 32));
        }
        catch
        {
            return null;
        }
    }

    private void RefreshTooltip()
    {
        var d = _engine.Today;
        var life = _engine.Lifetime;

        string tip;
        if (_engine.Settings.Paused)
        {
            tip = $"KeyStep 已暂停｜今日键 {d.KeyTotal:N0} 鼠 {d.MouseTotal:N0}";
        }
        else
        {
            tip = $"今日键 {d.KeyTotal:N0} 鼠 {d.MouseTotal:N0}" +
                  $"｜左 {d.LeftClicks:N0} 右 {d.RightClicks:N0}" +
                  $"｜累计键 {life.KeyTotal:N0}";
        }

        // NotifyIcon.Text 上限约 63 字符，超出会抛异常。
        if (tip.Length > 63) tip = tip[..63];

        if (tip != _lastTip)
        {
            _notify.Text = tip;
            _lastTip = tip;
        }
    }

    /// <summary>弹出系统气泡/Toast 通知（休息提醒等）。</summary>
    public void Notify(string title, string message)
    {
        try
        {
            _notify.ShowBalloonTip(4000, title, message, SWF.ToolTipIcon.Info);
        }
        catch { }
    }

    private void SyncMenu()
    {
        var s = _engine.Settings;
        _miWindow.Checked = _app.IsFloatingVisible;
        _miWindow.Text = _app.IsFloatingVisible ? "隐藏悬浮窗" : "显示悬浮窗";
        _miPause.Text = s.Paused ? "继续计数" : "暂停计数";
        _miDistance.Checked = s.TrackMouseDistance;
        _miApps.Checked = s.TrackApps;
        _miClickThrough.Checked = s.HudClickThrough;
        _miAutoStart.Checked = s.AutoStart;
    }

    public void Dispose()
    {
        _timer.Stop();
        _notify.Visible = false;
        _notify.Dispose();
        _icon?.Dispose();
    }
}
