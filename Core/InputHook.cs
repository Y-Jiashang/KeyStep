using System.Runtime.InteropServices;

namespace KeyStep.Core;

public enum MouseKind
{
    LeftDown,
    RightDown,
    MiddleDown,
    X1Down,
    X2Down,
    Wheel,
    Move
}

/// <summary>一次鼠标低级钩子事件的精简数据（值类型，避免高频移动产生堆分配）。</summary>
public struct InputMouseData
{
    public MouseKind Kind;
    public int X;
    public int Y;
    public int WheelDelta;
}

/// <summary>
/// Windows 低级键盘/鼠标钩子。只做事件读取与计数通知，
/// 不拦截、不修改、不注入任何输入。回调必须快速返回。
/// </summary>
public sealed class InputHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYUP = 0x0105;

    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;

    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public int VkCode;
        public int ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    private IntPtr _keyboardHook = IntPtr.Zero;
    private IntPtr _mouseHook = IntPtr.Zero;

    // 委托必须作为字段保活，防止 GC 回收导致回调崩溃。
    private readonly LowLevelProc _keyboardProc;
    private readonly LowLevelProc _mouseProc;

    // 当前处于按下状态的键，用于过滤长按自动重复。
    private readonly HashSet<int> _pressedKeys = new();

    /// <summary>参数：VK 键码、是否为长按重复。</summary>
    public event Action<int, bool>? KeyDown;

    public event Action<InputMouseData>? MouseEvent;

    public InputHook()
    {
        _keyboardProc = KeyboardCallback;
        _mouseProc = MouseCallback;
    }

    public void Start()
    {
        var module = GetModuleHandle(null);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
    }

    private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var vk = data.VkCode;

            if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                bool isRepeat = !_pressedKeys.Add(vk);
                KeyDown?.Invoke(vk, isRepeat);
            }
            else if (msg is WM_KEYUP or WM_SYSKEYUP)
            {
                _pressedKeys.Remove(vk);
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);

            var ev = new InputMouseData
            {
                X = data.Pt.X,
                Y = data.Pt.Y
            };

            bool handled = true;
            switch (msg)
            {
                case WM_LBUTTONDOWN:
                    ev.Kind = MouseKind.LeftDown;
                    break;
                case WM_RBUTTONDOWN:
                    ev.Kind = MouseKind.RightDown;
                    break;
                case WM_MBUTTONDOWN:
                    ev.Kind = MouseKind.MiddleDown;
                    break;
                case WM_XBUTTONDOWN:
                    // 高字：1 = X1，2 = X2
                    int xButton = (short)((data.MouseData >> 16) & 0xFFFF);
                    ev.Kind = xButton == 2 ? MouseKind.X2Down : MouseKind.X1Down;
                    break;
                case WM_MOUSEWHEEL:
                    ev.Kind = MouseKind.Wheel;
                    ev.WheelDelta = (short)((data.MouseData >> 16) & 0xFFFF);
                    break;
                case WM_MOUSEMOVE:
                    ev.Kind = MouseKind.Move;
                    break;
                default:
                    handled = false;
                    break;
            }

            if (handled)
                MouseEvent?.Invoke(ev);
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
    }
}
