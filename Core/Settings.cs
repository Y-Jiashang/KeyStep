namespace KeyStep.Core;

/// <summary>用户设置，序列化为 settings.json。</summary>
public sealed class Settings
{
    /// <summary>是否把长按自动重复也计入。默认 false（只计真实敲击）。</summary>
    public bool CountKeyRepeat { get; set; } = false;

    /// <summary>是否统计鼠标移动距离。默认关，降低功耗。</summary>
    public bool TrackMouseDistance { get; set; } = false;

    /// <summary>是否按前台应用归集计数。默认关。</summary>
    public bool TrackApps { get; set; } = false;

    /// <summary>
    /// 忽略进程名单（exe 名，逗号/分号/换行分隔，大小写不敏感，可带或不带 .exe）。
    /// 命中的前台程序（游戏、连点脚本、远程桌面等）不产生任何键鼠/里程/活跃/应用统计。
    /// </summary>
    public string IgnoredProcesses { get; set; } = "";

    /// <summary>极简模式：隐藏每日目标环与段位卡等激励模块，只保留核心数据。</summary>
    public bool MinimalMode { get; set; } = false;

    /// <summary>是否开机自启。</summary>
    public bool AutoStart { get; set; } = false;

    /// <summary>是否暂停统计。</summary>
    public bool Paused { get; set; } = false;

    /// <summary>托盘主指标：today=今日键盘，lifetime=累计键盘。</summary>
    public string TrayMetric { get; set; } = "today";

    /// <summary>悬浮窗是否显示实时网速。</summary>
    public bool HudShowNetwork { get; set; } = true;

    /// <summary>悬浮窗外观：dark=深色玻璃，light=浅色玻璃。</summary>
    public string HudTheme { get; set; } = "dark";

    /// <summary>悬浮窗是否显示今日活跃时长。</summary>
    public bool HudShowActive { get; set; } = false;

    /// <summary>悬浮窗是否显示实时键速 KPM。</summary>
    public bool HudShowKpm { get; set; } = false;

    /// <summary>悬浮窗是否显示当前前台应用名。</summary>
    public bool HudShowApp { get; set; } = false;

    /// <summary>悬浮窗贴边后是否自动缩进隐藏为边缘小条。</summary>
    public bool HudAutoHide { get; set; } = true;

    /// <summary>悬浮窗是否点击穿透（鼠标操作直接落到下层窗口）。开启后无法拖动/悬停，需从托盘菜单关闭。</summary>
    public bool HudClickThrough { get; set; } = false;

    /// <summary>前台为全屏应用（游戏/视频/演示）时自动隐藏悬浮窗。</summary>
    public bool HudHideFullscreen { get; set; } = true;

    /// <summary>是否开启久坐/休息提醒（按实际活跃时长计时）。</summary>
    public bool RestReminderEnabled { get; set; } = false;

    /// <summary>连续活跃多少分钟后提醒休息。</summary>
    public int RestReminderMinutes { get; set; } = 45;

    /// <summary>是否开启喝水提醒（按实际活跃时长计时）。</summary>
    public bool WaterReminderEnabled { get; set; } = false;

    /// <summary>连续活跃多少分钟后提醒喝水。</summary>
    public int WaterReminderMinutes { get; set; } = 60;

    /// <summary>全屏应用（游戏/视频/演示）时静默久坐与喝水提醒。</summary>
    public bool ReminderQuietFullscreen { get; set; } = true;

    /// <summary>是否启用固定免打扰时段。</summary>
    public bool ReminderQuietHours { get; set; } = false;

    /// <summary>免打扰开始时间（HH:mm，支持跨夜）。</summary>
    public string ReminderQuietStart { get; set; } = "22:00";

    /// <summary>免打扰结束时间（HH:mm）。</summary>
    public string ReminderQuietEnd { get; set; } = "08:00";

    // ===== 健康提醒 v2.1 =====

    /// <summary>提醒计时模式：natural=按真实时间（不操作也提醒，默认）；active=仅按实际操作时长。</summary>
    public string ReminderTimeMode { get; set; } = "natural";

    /// <summary>是否开启护眼（20-20-20）提醒。</summary>
    public bool EyeReminderEnabled { get; set; } = true;

    /// <summary>护眼提醒间隔（分钟），默认 20。</summary>
    public int EyeReminderMinutes { get; set; } = 20;

    /// <summary>每日喝水目标杯数（0 表示不显示目标）。</summary>
    public int WaterGoalCups { get; set; } = 8;

    /// <summary>是否使用应用内提醒卡片；关闭后健康提醒不弹卡片也不发系统通知，提示音仍由独立开关控制。</summary>
    public bool ReminderPopupEnabled { get; set; } = true;

    /// <summary>提醒时播放系统提示音。</summary>
    public bool ReminderSoundEnabled { get; set; } = false;

    /// <summary>锁屏 / 系统睡眠期间暂停提醒计时，解锁恢复后继续，不堆积提醒。</summary>
    public bool PauseReminderOnLock { get; set; } = true;

    /// <summary>弹窗“延后”分钟数。</summary>
    public int ReminderSnoozeMinutes { get; set; } = 5;

    /// <summary>每日按键目标（0 表示不启用目标环）。</summary>
    public long DailyGoal { get; set; } = 3000;

    /// <summary>自动重置当前统计的间隔（分钟，0=关闭）。由天/时/分换算。</summary>
    public long AutoResetMinutes { get; set; } = 0;

    /// <summary>上次（自动/手动）周期重置时间 ISO 字符串，作为自动重置计时基准。</summary>
    public string? LastResetAt { get; set; }

    /// <summary>悬浮窗是否可见。</summary>
    public bool FloatingVisible { get; set; } = true;

    /// <summary>悬浮窗是否锁定位置。</summary>
    public bool WindowLocked { get; set; } = false;

    /// <summary>悬浮窗不透明度 0.3~1。</summary>
    public double WindowOpacity { get; set; } = 1.0;

    /// <summary>悬浮窗位置（DIP），为空时使用默认右下角。</summary>
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }

    /// <summary>是否在启动后静默检查新版本。</summary>
    public bool AutoCheckUpdates { get; set; } = true;

    /// <summary>已弹过更新提醒的版本标签，避免同一版本重复打扰。</summary>
    public string LastUpdateNotifiedTag { get; set; } = "";
}
