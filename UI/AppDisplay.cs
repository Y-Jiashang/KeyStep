using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KeyStep.UI;

/// <summary>应用排行的展示信息：友好名称（多为中文官方名）与可执行文件图标。</summary>
public sealed class AppDisplayInfo
{
    public required string Name { get; init; }
    public ImageSource? Icon { get; init; }
    public bool Resolved { get; init; }
}

/// <summary>
/// 进程名 → 官方文件描述 / exe 图标的缓存解析。
/// 文件版本信息与 Shell 图标提取放到后台线程，避免在 UI 线程（也是低级鼠标钩子线程）做 IO。
/// 缓存只在 UI 线程读写；图标创建后 Freeze，可跨窗口使用。
/// </summary>
public static class AppDisplay
{
    private sealed class Entry
    {
        public string Name = "";
        public ImageSource? Icon;
        public bool Done;
        public bool Queued;
    }

    private readonly record struct RawInfo(string ProcessName, string DisplayName, string? ExePath, IntPtr IconHandle);

    private static readonly Dictionary<string, Entry> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiSmallIcon = 0x000000001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes,
        ref ShFileInfo psfi, uint cbSizeFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>同步取当前缓存；未解析时先回退为进程名且无图标（不触发 IO）。</summary>
    public static AppDisplayInfo GetImmediate(string processName)
    {
        if (!string.IsNullOrWhiteSpace(processName) &&
            _cache.TryGetValue(processName, out var e) && e.Done)
        {
            return new AppDisplayInfo { Name = e.Name, Icon = e.Icon, Resolved = true };
        }

        return new AppDisplayInfo { Name = processName, Icon = null, Resolved = false };
    }

    /// <summary>只取已缓存的友好名（供高频 HUD 使用，绝不触发 IO）；无缓存返回 null。</summary>
    public static string? GetCachedName(string processName)
    {
        if (!string.IsNullOrWhiteSpace(processName) &&
            _cache.TryGetValue(processName, out var e) && e.Done)
        {
            return e.Name;
        }
        return null;
    }

    /// <summary>
    /// 后台批量解析缺失项；全部完成后在 UI 线程回调一次。没有需要解析的项时不调用回调。
    /// </summary>
    public static async void RequestResolveMany(
        IEnumerable<(string ProcessName, string? ExePath)> items, Action onUpdated)
    {
        var todo = new List<(string, string?)>();

        foreach (var (proc, path) in items)
        {
            if (string.IsNullOrWhiteSpace(proc)) continue;
            if (!_cache.TryGetValue(proc, out var e))
            {
                e = new Entry { Name = proc };
                _cache[proc] = e;
            }
            if (e.Done || e.Queued) continue;

            e.Queued = true;
            todo.Add((proc, path));
        }

        if (todo.Count == 0) return;

        RawInfo[] raws;
        try
        {
            raws = await Task.Run(() =>
            {
                var result = new List<RawInfo>(todo.Count);
                foreach (var (proc, path) in todo)
                    result.Add(ResolveOne(proc, path));
                return result.ToArray();
            });
        }
        catch
        {
            // 整体失败也要把 Queued 复位为 Done，避免反复排队；下次启动再试。
            foreach (var (proc, _) in todo)
                if (_cache.TryGetValue(proc, out var e)) { e.Queued = false; e.Done = true; }
            return;
        }

        foreach (var raw in raws)
        {
            if (!_cache.TryGetValue(raw.ProcessName, out var e)) continue;

            e.Name = string.IsNullOrWhiteSpace(raw.DisplayName) ? raw.ProcessName : raw.DisplayName;

            if (raw.IconHandle != IntPtr.Zero)
            {
                try
                {
                    var bmp = Imaging.CreateBitmapSourceFromHIcon(
                        raw.IconHandle, Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    bmp.Freeze();
                    e.Icon = bmp;
                }
                catch
                {
                    e.Icon = null;
                }
                finally
                {
                    DestroyIcon(raw.IconHandle);
                }
            }

            e.Queued = false;
            e.Done = true;
        }

        try { onUpdated(); } catch { /* 界面已关闭等情况忽略 */ }
    }

    private static RawInfo ResolveOne(string processName, string? preferredPath)
    {
        string? path = !string.IsNullOrWhiteSpace(preferredPath) && File.Exists(preferredPath)
            ? preferredPath
            : TryFindExePath(processName);

        string display = processName;
        IntPtr hIcon = IntPtr.Zero;

        if (!string.IsNullOrEmpty(path))
        {
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(path);
                var desc = FirstMeaningful(vi.FileDescription, vi.ProductName);
                if (!string.IsNullOrWhiteSpace(desc))
                    display = desc!.Trim();
            }
            catch { /* 版本信息读取失败用进程名 */ }

            try
            {
                var shfi = new ShFileInfo();
                SHGetFileInfo(path, 0, ref shfi, (uint)Marshal.SizeOf<ShFileInfo>(),
                    ShgfiIcon | ShgfiSmallIcon);
                hIcon = shfi.hIcon;
            }
            catch { hIcon = IntPtr.Zero; }
        }

        return new RawInfo(processName, display, path, hIcon);
    }

    /// <summary>文件描述偶尔是占位符或与进程名重复，按“非空且不像版本号”挑选。</summary>
    private static string? FirstMeaningful(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            var v = c!.Trim();
            if (v.Length < 2) continue;
            if (v.All(ch => char.IsDigit(ch) || ch == '.' || ch == ',')) continue;
            return v;
        }
        return null;
    }

    private static string? TryFindExePath(string processName)
    {
        Process[] ps;
        try { ps = Process.GetProcessesByName(processName); }
        catch { return null; }

        foreach (var p in ps)
        {
            try
            {
                var path = p.MainModule?.FileName;
                p.Dispose();
                if (!string.IsNullOrWhiteSpace(path)) return path;
            }
            catch
            {
                p.Dispose();
            }
        }
        return null;
    }
}
