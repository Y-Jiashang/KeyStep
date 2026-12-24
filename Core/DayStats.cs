namespace KeyStep.Core;

/// <summary>某一个自然日的全部聚合数据。</summary>
public sealed class DayStats
{
    /// <summary>日期 yyyy-MM-dd。</summary>
    public string Date { get; set; } = "";

    public long KeyTotal { get; set; }
    public long MouseTotal { get; set; }

    public long LeftClicks { get; set; }
    public long RightClicks { get; set; }
    public long MiddleClicks { get; set; }
    public long X1Clicks { get; set; }
    public long X2Clicks { get; set; }

    /// <summary>滚轮滚动格数。</summary>
    public long Wheel { get; set; }

    /// <summary>鼠标移动像素（仅在开启移动统计时累加）。</summary>
    public long MovePx { get; set; }

    /// <summary>活跃秒数（持续操作区间累计，忽略长时间离开）。</summary>
    public long ActiveSec { get; set; }

    /// <summary>24 小时键盘分布（索引=小时）。</summary>
    public long[] HourKeys { get; set; } = new long[24];

    /// <summary>24 小时鼠标点击分布（索引=小时）。</summary>
    public long[] HourClicks { get; set; } = new long[24];

    /// <summary>键码(VK) -> 次数。</summary>
    public Dictionary<int, long> KeyCounts { get; set; } = new();

    /// <summary>组合快捷键显示名 -> 次数（如 Ctrl+C）。</summary>
    public Dictionary<string, long> Shortcuts { get; set; } = new();

    /// <summary>前台进程名 -> 该应用内计数（仅在开启应用统计时填充）。</summary>
    public Dictionary<string, AppCount> Apps { get; set; } = new();
}

/// <summary>单个应用维度的计数。</summary>
public sealed class AppCount
{
    public long Key { get; set; }
    public long Click { get; set; }

    /// <summary>在该应用前台且用户处于活跃状态的累计秒数（心跳估算）。</summary>
    public long ActiveSec { get; set; }
}

/// <summary>跨天累计总量（单独文件，避免每次汇总全部日期）。</summary>
public sealed class LifetimeStats
{
    public long KeyTotal { get; set; }
    public long MouseTotal { get; set; }
    public long LeftClicks { get; set; }
    public long RightClicks { get; set; }
    public long MiddleClicks { get; set; }
}
