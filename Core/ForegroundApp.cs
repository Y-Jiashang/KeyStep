using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KeyStep.Core;

/// <summary>读取当前前台窗口对应的进程名（仅进程名，不读窗口标题）。</summary>
public static class ForegroundApp
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    public static string? GetProcessName()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return null;

            using var p = Process.GetProcessById((int)pid);
            return string.IsNullOrWhiteSpace(p.ProcessName) ? null : p.ProcessName;
        }
        catch
        {
            return null;
        }
    }
}
