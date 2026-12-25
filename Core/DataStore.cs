using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace KeyStep.Core;

/// <summary>JSON 文件持久化：设置、每日数据、累计数据。</summary>
public sealed class DataStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string RootDir { get; }
    public string StatsDir { get; }
    public string ArchiveDir { get; }
    public string SettingsPath => Path.Combine(RootDir, "settings.json");
    public string LifetimePath => Path.Combine(RootDir, "lifetime.json");
    public string HealthPath => Path.Combine(RootDir, "health.json");

    public DataStore()
    {
        RootDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "KeyStep");
        StatsDir = Path.Combine(RootDir, "stats");
        ArchiveDir = Path.Combine(RootDir, "archive");
        Directory.CreateDirectory(StatsDir);
        Directory.CreateDirectory(ArchiveDir);
    }

    /// <summary>重置周期前，把当前日数据带时间戳归档到 archive，避免误清零丢失。</summary>
    public void ArchiveDay(DayStats day)
    {
        try
        {
            Directory.CreateDirectory(ArchiveDir);
            // 带毫秒，避免同一秒内连续重置时归档文件互相覆盖。
            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff");
            var path = Path.Combine(ArchiveDir, $"{day.Date}_{stamp}.json");
            AtomicWrite(path, JsonSerializer.Serialize(day, JsonOptions));
        }
        catch { }
    }

    public Settings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath, Encoding.UTF8);
                var s = JsonSerializer.Deserialize<Settings>(json);
                if (s != null) return s;
            }
        }
        catch { /* 损坏时使用默认设置 */ }
        return new Settings();
    }

    public void SaveSettings(Settings settings)
    {
        try
        {
            AtomicWrite(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch { /* 磁盘异常不应影响计数 */ }
    }

    public DayStats LoadDay(string date)
    {
        var path = DayPath(date);
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var d = JsonSerializer.Deserialize<DayStats>(json);
                if (d != null)
                {
                    d.Date = date;
                    return d;
                }
            }
        }
        catch { /* 损坏则从空开始 */ }
        return new DayStats { Date = date };
    }

    public void SaveDay(DayStats day)
    {
        try
        {
            var path = DayPath(day.Date);
            AtomicWrite(path, JsonSerializer.Serialize(day, JsonOptions));
        }
        catch { }
    }

    public LifetimeStats LoadLifetime()
    {
        try
        {
            if (File.Exists(LifetimePath))
            {
                var json = File.ReadAllText(LifetimePath, Encoding.UTF8);
                var l = JsonSerializer.Deserialize<LifetimeStats>(json);
                if (l != null) return l;
            }
        }
        catch { }
        return new LifetimeStats();
    }

    public void SaveLifetime(LifetimeStats lifetime)
    {
        try
        {
            AtomicWrite(LifetimePath, JsonSerializer.Serialize(lifetime, JsonOptions));
        }
        catch { }
    }

    public HealthDay LoadHealth()
    {
        try
        {
            if (File.Exists(HealthPath))
            {
                var json = File.ReadAllText(HealthPath, Encoding.UTF8);
                var h = JsonSerializer.Deserialize<HealthDay>(json);
                if (h != null) return h;
            }
        }
        catch { }
        return new HealthDay { Date = DateTime.Today.ToString("yyyy-MM-dd") };
    }

    public void SaveHealth(HealthDay health)
    {
        try
        {
            AtomicWrite(HealthPath, JsonSerializer.Serialize(health, JsonOptions));
        }
        catch { }
    }

    /// <summary>读取最近 N 天（含今天）；缺失的日期补零值对象，便于画图。</summary>
    public List<DayStats> LoadRecent(int days)
    {
        var result = new List<DayStats>();
        var today = DateTime.Today;
        for (int i = days - 1; i >= 0; i--)
        {
            var date = today.AddDays(-i).ToString("yyyy-MM-dd");
            result.Add(File.Exists(DayPath(date)) ? LoadDay(date) : new DayStats { Date = date });
        }
        return result;
    }

    /// <summary>读取全部日期数据（导出用），按日期升序。</summary>
    public List<DayStats> LoadAll()
    {
        var list = new List<DayStats>();
        try
        {
            if (!Directory.Exists(StatsDir)) return list;
            foreach (var file in Directory.GetFiles(StatsDir, "*.json").OrderBy(f => f))
            {
                var date = Path.GetFileNameWithoutExtension(file);
                list.Add(LoadDay(date));
            }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// 枚举所有存在数据的自然日（stats 主文件与 archive 归档片段的日期并集），升序。
    /// </summary>
    public List<string> GetKnownDates()
    {
        var dates = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (Directory.Exists(StatsDir))
            {
                foreach (var f in Directory.GetFiles(StatsDir, "*.json"))
                {
                    var name = Path.GetFileNameWithoutExtension(f);
                    if (LooksLikeDate(name)) dates.Add(name);
                }
            }
            if (Directory.Exists(ArchiveDir))
            {
                foreach (var f in Directory.GetFiles(ArchiveDir, "*.json"))
                {
                    var name = Path.GetFileNameWithoutExtension(f);
                    var prefix = name.Split('_')[0];
                    if (LooksLikeDate(prefix)) dates.Add(prefix);
                }
            }
        }
        catch { }
        return dates.OrderBy(d => d).ToList();
    }

    private static bool LooksLikeDate(string s) =>
        s.Length == 10 && s[4] == '-' && s[7] == '-' &&
        DateOnly.TryParseExact(s, "yyyy-MM-dd", out _);

    /// <summary>清空全部统计数据，包括每日数据、周期归档与累计值（设置保留）。</summary>
    public void ResetStats()
    {
        try
        {
            if (Directory.Exists(StatsDir))
            {
                foreach (var f in Directory.GetFiles(StatsDir, "*.json"))
                    File.Delete(f);
            }
            if (Directory.Exists(ArchiveDir))
            {
                foreach (var f in Directory.GetFiles(ArchiveDir, "*.json"))
                    File.Delete(f);
            }
            var lifetime = Path.Combine(RootDir, "lifetime.json");
            if (File.Exists(lifetime)) File.Delete(lifetime);
        }
        catch { }
    }

    public string DayPath(string date) => Path.Combine(StatsDir, date + ".json");

    /// <summary>
    /// 读取某一天的全部“周期归档片段”（手动/自动重置前的快照），不含当日主文件。
    /// 归档文件名形如 <c>yyyy-MM-dd_yyyy-MM-dd_HH-mm-ss-fff.json</c>。
    /// </summary>
    public List<DayStats> LoadArchiveParts(string date)
    {
        var parts = new List<DayStats>();
        try
        {
            if (!Directory.Exists(ArchiveDir)) return parts;
            foreach (var file in Directory.GetFiles(ArchiveDir, date + "_*.json").OrderBy(f => f))
            {
                try
                {
                    var json = File.ReadAllText(file, Encoding.UTF8);
                    var d = JsonSerializer.Deserialize<DayStats>(json);
                    if (d != null)
                    {
                        d.Date = date;
                        EnsureArrays(d);
                        parts.Add(d);
                    }
                }
                catch { /* 单个归档损坏不影响其余片段 */ }
            }
        }
        catch { }
        return parts;
    }

    /// <summary>
    /// 读取一个自然日的完整数据：当日主文件（最近一个统计周期）+ 此前各周期归档片段。
    /// 周期重置会先把当前快照归档、再用空对象覆盖主文件，因此二者不重叠，可直接相加。
    /// </summary>
    public DayStats LoadDayAggregated(string date)
    {
        var main = LoadDay(date);
        EnsureArrays(main);
        foreach (var part in LoadArchiveParts(date))
            MergeInto(main, part);
        main.Date = date;
        return main;
    }

    private static void EnsureArrays(DayStats d)
    {
        d.HourKeys ??= new long[24];
        d.HourClicks ??= new long[24];
        if (d.HourKeys.Length != 24) d.HourKeys = Resize(d.HourKeys, 24);
        if (d.HourClicks.Length != 24) d.HourClicks = Resize(d.HourClicks, 24);
        d.KeyCounts ??= new Dictionary<int, long>();
        d.Shortcuts ??= new Dictionary<string, long>();
        d.Apps ??= new Dictionary<string, AppCount>();
    }

    private static long[] Resize(long[] src, int n)
    {
        var dst = new long[n];
        Array.Copy(src, dst, Math.Min(src.Length, n));
        return dst;
    }

    /// <summary>把来源日的全部计数累加进目标日（数组按位、字典按键合并）。</summary>
    public static void MergeInto(DayStats target, DayStats src)
    {
        target.KeyTotal += src.KeyTotal;
        target.MouseTotal += src.MouseTotal;
        target.LeftClicks += src.LeftClicks;
        target.RightClicks += src.RightClicks;
        target.MiddleClicks += src.MiddleClicks;
        target.X1Clicks += src.X1Clicks;
        target.X2Clicks += src.X2Clicks;
        target.Wheel += src.Wheel;
        target.MovePx += src.MovePx;
        target.ActiveSec += src.ActiveSec;

        EnsureArrays(target);
        EnsureArrays(src);
        for (int i = 0; i < 24; i++)
        {
            target.HourKeys[i] += src.HourKeys[i];
            target.HourClicks[i] += src.HourClicks[i];
        }

        foreach (var kv in src.KeyCounts)
            target.KeyCounts[kv.Key] = target.KeyCounts.GetValueOrDefault(kv.Key) + kv.Value;

        foreach (var kv in src.Shortcuts)
            target.Shortcuts[kv.Key] = target.Shortcuts.GetValueOrDefault(kv.Key) + kv.Value;

        foreach (var kv in src.Apps)
        {
            if (!target.Apps.TryGetValue(kv.Key, out var app))
            {
                app = new AppCount();
                target.Apps[kv.Key] = app;
            }
            app.Key += kv.Value.Key;
            app.Click += kv.Value.Click;
            app.ActiveSec += kv.Value.ActiveSec;
        }
    }

    /// <summary>在统计锁内把对象序列化为字符串，保证落盘快照一致。</summary>
    public string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    /// <summary>锁外写已序列化的内容，磁盘抖动/杀软扫描不占用计数锁。</summary>
    public void WriteRaw(string path, string json) => AtomicWrite(path, json);

    /// <summary>
    /// 原子落盘：先写同目录 .tmp 再替换目标，避免进程被强杀或断电时目标 JSON 只写一半而损坏。
    /// 替换失败时尽量保留上一份完整文件；残留 .tmp 会在下次写入同名临时文件时覆盖，不会累积。
    /// </summary>
    private static void AtomicWrite(string path, string content)
    {
        try
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, content, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        catch { /* 磁盘异常不应影响计数；旧文件仍在时优先保留旧文件 */ }
    }
}
