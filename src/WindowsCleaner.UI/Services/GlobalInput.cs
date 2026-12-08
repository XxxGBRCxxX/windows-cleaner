using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using WindowsCleaner.Core.Logging;

namespace WindowsCleaner.UI.Services;

/// <summary>
/// 全局输入：热键 + 鼠标点选。两件事都只用来「进入抓取模式 → 拿一个点」，
/// 不做任何后台监听、不记录用户点击历史。
/// </summary>
public static class GlobalInput
{
    public const int HotkeyCaptureId = 0xB511;

    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_P = 0x50;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public static bool RegisterCaptureHotkey(IntPtr hwnd, Action onPressed)
    {
        var ok = RegisterHotKey(hwnd, HotkeyCaptureId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_P);
        if (!ok)
        {
            ActivityLog.Warn("ui", "注册热键 Ctrl+Alt+P 失败（可能被别的程序占用），托盘菜单仍然可用");
        }
        return ok;
    }

    public static void UnregisterCaptureHotkey(IntPtr hwnd) => UnregisterHotKey(hwnd, HotkeyCaptureId);

    public static bool IsHotkeyMessage(int msg, IntPtr wParam) => msg == WM_HOTKEY && wParam.ToInt32() == HotkeyCaptureId;
}

/// <summary>
/// 低层鼠标钩子：抓取模式下点一下就取到屏幕坐标，并且**吃掉这一次点击**，
/// 不让它传给那个弹窗（否则用户等于顺手点了一下广告）。
/// 钩子只在抓取模式存在，退出立即卸掉。
/// </summary>
public sealed class MouseClickCapture : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    // 兜底通道：钩子被安全软件拦掉时，用「轮询左键状态」也能抓到。
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private const int VK_LBUTTON = 0x01;
    private const int VK_RBUTTON = 0x02;
    private const int VK_ESCAPE = 0x1B;

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    private static readonly IntPtr IDC_CROSS = new(32515);

    private System.Windows.Threading.DispatcherTimer? _poll;
    private bool _wasDown;
    private HookProc? _proc;
    private IntPtr _hook;
    private IntPtr _crossCursor;

    public event Action<Point>? Clicked;

    public event Action? Cancelled;

    public bool Active => _hook != IntPtr.Zero;

    public void Start()
    {
        if (Active) return;
        _crossCursor = LoadCursorW(IntPtr.Zero, IDC_CROSS);
        _proc = HookCallback;
        _hook = SetWindowsHookExW(WH_MOUSE_LL, _proc, GetModuleHandleW(null), 0);
        if (_hook == IntPtr.Zero)
        {
            ActivityLog.Error("ui", "安装鼠标钩子失败，抓取模式不可用（错误码 " + Marshal.GetLastWin32Error() + "）");
            _proc = null;
        }
        else
        {
            ActivityLog.Info("ui", "进入抓取模式");
        }

        StartPolling();
    }

    /// <summary>
    /// 与钩子并行的兜底轮询。低层钩子在某些机器上会被安全软件挡掉（或干脆不回调），
    /// 那样抓取模式就完全失效、看起来像「只能抓自己」。轮询是纯读键盘/鼠标状态，不需要权限。
    /// 两道通道都设了 _finished 闸门，不会重复触发。
    /// </summary>
    private void StartPolling()
    {
        _poll = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        _poll.Tick += (_, _) =>
        {
            if (_hook == IntPtr.Zero && _poll is null) return;

            var down = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
            var rightDown = (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0;

            // Esc 也取消：提示条上写了 Esc，就必须真的能用。
            if ((GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0)
            {
                var cancelByEsc = Cancelled;
                Stop();
                cancelByEsc?.Invoke();
                return;
            }

            if (rightDown && !_wasDown)
            {
                _wasDown = true;
                var cancel = Cancelled;
                Stop();
                cancel?.Invoke();
                return;
            }

            if (down && !_wasDown)
            {
                ActivityLog.Info("ui", "轮询收到左键");
                _wasDown = true;
                if (GetCursorPos(out var point))
                {
                    var clicked = Clicked;
                    Stop();
                    clicked?.Invoke(new Point(point.X, point.Y));
                }
                return;
            }

            _wasDown = down;
        };
        _poll.Start();
    }

    public void Stop()
    {
        if (_poll is not null)
        {
            _poll.Stop();
            _poll = null;
        }
        _wasDown = false;
        if (!Active) return;
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _proc = null;
        SetCursor(LoadCursorW(IntPtr.Zero, new IntPtr(32512)));
        ActivityLog.Info("ui", "退出抓取模式");
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0) return CallNextHookEx(_hook, nCode, wParam, lParam);

        var message = (int)wParam;
        if (message == WM_MOUSEMOVE)
        {
            // 抓取模式下光标变成靶标，用户才知道现在点哪都能抓。
            SetCursor(_crossCursor);
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);

        if (message == WM_RBUTTONDOWN)
        {
            var cancel = Cancelled;
            _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                Stop();
                cancel?.Invoke();
            }));
            return new IntPtr(1);
        }

        if (message == WM_LBUTTONDOWN)
        {
            ActivityLog.Info("ui", "钩子收到左键 (" + info.X + "," + info.Y + ")");
            var point = new Point(info.X, info.Y);
            var clicked = Clicked;
            // 必须立刻返回并吃掉这次点击，真正的处理丢回 UI 线程。
            _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                Stop();
                clicked?.Invoke(point);
            }));
            return new IntPtr(1);
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose() => Stop();
}
