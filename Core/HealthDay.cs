namespace KeyStep.Core;

/// <summary>某一自然日的健康提醒完成 / 确认记录，序列化为 health.json（按天覆盖）。</summary>
public sealed class HealthDay
{
    /// <summary>日期 yyyy-MM-dd。</summary>
    public string Date { get; set; } = "";

    /// <summary>用户在弹窗或面板手动确认的喝水杯数。</summary>
    public int WaterCups { get; set; }

    /// <summary>久坐 / 起身提醒到点的轮次。</summary>
    public int RestCount { get; set; }

    /// <summary>护眼提醒到点的轮次。</summary>
    public int EyeCount { get; set; }
}
