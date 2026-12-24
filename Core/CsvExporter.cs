using System.IO;
using System.Text;

namespace KeyStep.Core;

/// <summary>把统计数据导出为带 BOM 的 CSV（Excel 打开中文不乱码）。</summary>
public static class CsvExporter
{
    public static string BuildDaily(IEnumerable<DayStats> days)
    {
        var sb = new StringBuilder();
        sb.AppendLine("日期,键盘次数,鼠标点击,左键,右键,中键,侧键X1,侧键X2,滚轮格数,移动像素");
        foreach (var d in days.OrderBy(x => x.Date))
        {
            sb.AppendLine(string.Join(",",
                d.Date, d.KeyTotal, d.MouseTotal,
                d.LeftClicks, d.RightClicks, d.MiddleClicks,
                d.X1Clicks, d.X2Clicks, d.Wheel, d.MovePx));
        }
        return sb.ToString();
    }

    public static string BuildKeyDetails(IEnumerable<DayStats> days)
    {
        var sb = new StringBuilder();
        sb.AppendLine("日期,键码,键名,次数");
        foreach (var d in days.OrderBy(x => x.Date))
        {
            foreach (var kv in d.KeyCounts.OrderByDescending(k => k.Value))
            {
                sb.AppendLine(string.Join(",",
                    Csv(d.Date), kv.Key, Csv(KeyNames.Friendly(kv.Key)), kv.Value));
            }
        }
        return sb.ToString();
    }

    public static void Save(string path, string csv)
    {
        File.WriteAllText(path, csv, new UTF8Encoding(true));
    }

    private static string Csv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }
}
