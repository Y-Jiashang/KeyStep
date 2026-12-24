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

    /// <summary>是否开启久坐/休息提醒（按实际活跃时长计时）。</summary>
    public bool RestReminderEnabled { get; set; } = false;

    /// <summary>连续活跃多少分钟后提醒休息。</summary>
    public int RestReminderMinutes { get; set; } = 45;

    /// <summary>是否开启喝水提醒（按实际活跃时长计时）。</summary>
    public bool WaterReminderEnabled { get; set; } = false;

    /// <summary>连续活跃多少分钟后提醒喝水。</summary>
    public int WaterReminderMinutes { get; set; } = 60;

    /// <summary>达成每日目标时是否弹出托盘通知（每个统计周期最多一次）。</summary>
    public bool GoalNotifyEnabled { get; set; } = true;

    /// <summary>是否开启每日自动备份（每天最多生成一份 ZIP）。</summary>
    public bool AutoBackupEnabled { get; set; } = false;

    /// <summary>自动备份保留份数，超出后删除最旧的。</summary>
    public int AutoBackupKeep { get; set; } = 7;

    /// <summary>最近一次自动备份日期 yyyy-MM-dd，用于每天最多备份一次。</summary>
    public string? LastAutoBackupDate { get; set; }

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
}
