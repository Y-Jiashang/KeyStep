using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KeyStep.Core;

/// <summary>当前前台应用信息：进程名与可执行文件路径（不读窗口标题、不读内容）。</summary>
public sealed record ForegroundAppInfo(string Name, string? ExePath);

/// <summary>读取当前前台窗口对应的进程名 / exe 路径。</summary>
public static class ForegroundApp
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    /// <summary>只取进程名（兼容旧调用）。</summary>
    public static string? GetProcessName() => GetForegroundApp()?.Name;

    /// <summary>获取前台进程名及其主模块路径；权限不足或进程退出时路径为 null。</summary>
    public static ForegroundAppInfo? GetForegroundApp()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return null;

            using var p = Process.GetProcessById((int)pid);
            var name = p.ProcessName;
            if (string.IsNullOrWhiteSpace(name)) return null;

            string? path = null;
            try
            {
                // 目标为管理员/系统进程而本程序未提权时会抛异常，忽略即可。
                path = p.MainModule?.FileName;
            }
            catch
            {
                path = null;
            }

            return new ForegroundAppInfo(name, path);
        }
        catch
        {
            return null;
        }
    }
}
