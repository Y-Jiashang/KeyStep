using System.Runtime.InteropServices;
using System.Text;

namespace KeyStep.Core;

/// <summary>
/// 判断当前前台窗口是否处于全屏 / 演示状态。
/// 优先用系统通知状态（能识别 Direct3D 独占全屏与演示模式），
/// 再用“前台窗口矩形完整覆盖所在显示器物理分辨率”兜底浏览器/播放器的无边框全屏。
/// </summary>
public static class FullScreenDetector
{
    private const uint MonitorDefaultToNearest = 2;
    private const int MONITORINFOF_PRIMARY = 1;

    public static bool IsFullscreen()
    {
        try
        {
            if (SHQueryUserNotificationState(out var q) == 0 &&
                (q == QueryUserNotificationState.RunningD3DFullScreen ||
                 q == QueryUserNotificationState.PresentationMode))
            {
                return true;
            }
        }
        catch { }

        return IsForegroundCoveringMonitor();
    }

    private static bool IsForegroundCoveringMonitor()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;

            // 桌面、任务栏本身也可能铺满屏幕，排除掉。
            var className = new StringBuilder(64);
            GetClassName(hwnd, className, className.Capacity);
            if (className.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd")
                return false;

            if (!GetWindowRect(hwnd, out var rect)) return false;
            if (rect.Right - rect.Left <= 0 || rect.Bottom - rect.Top <= 0) return false;

            var hMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (hMonitor == IntPtr.Zero) return false;

            var mi = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(hMonitor, ref mi)) return false;

            var m = mi.RcMonitor;
            // 物理像素比较，容差 2px，兼容个别全屏窗口边缘微调；最大化但留任务栏的窗口不会命中。
            const int tol = 2;
            return Math.Abs(rect.Left - m.Left) <= tol &&
                   Math.Abs(rect.Top - m.Top) <= tol &&
                   Math.Abs(rect.Right - m.Right) <= tol &&
                   Math.Abs(rect.Bottom - m.Bottom) <= tol;
        }
        catch
        {
            return false;
        }
    }

    private enum QueryUserNotificationState
    {
        NotPresent = 1,
        Busy = 2,
        RunningD3DFullScreen = 3,
        PresentationMode = 4,
        AcceptsNotifications = 5,
        QuietTime = 6,
        App = 7
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out QueryUserNotificationState state);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int CbSize;
        public NativeRect RcMonitor;
        public NativeRect RcWork;
        public uint DwFlags;
    }
}
