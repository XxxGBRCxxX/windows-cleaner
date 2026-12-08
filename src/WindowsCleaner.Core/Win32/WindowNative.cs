using System.Runtime.InteropServices;
using System.Text;

namespace WindowsCleaner.Core.Win32;

/// <summary>窗口相关 P/Invoke：弹窗溯源靠这里拿「用户点到的是哪个窗口、属于哪个进程」。</summary>
public static class WindowNative
{
    public const int WM_MOUSEMOVE = 0x0200;
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_LBUTTONUP = 0x0202;
    public const int WM_RBUTTONDOWN = 0x0204;

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    public const uint GA_ROOT = 2;
    public const uint GA_ROOTOWNER = 3;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    public static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    public static extern IntPtr GetClassLongPtrW(IntPtr hWnd, int nIndex);

    public static readonly IntPtr IDC_CROSS = new(32515);
    public static readonly IntPtr IDC_ARROW = new(32512);

    public static IntPtr LoadSystemCursor(IntPtr id) => LoadCursorW(IntPtr.Zero, id);

    public static string ClassNameOf(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        var n = GetClassNameW(hWnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString() : "";
    }

    public static string TitleOf(IntPtr hWnd)
    {
        var len = GetWindowTextLengthW(hWnd);
        var sb = new StringBuilder(Math.Max(8, len + 2));
        var n = GetWindowTextW(hWnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString() : "";
    }

    public static uint PidOf(IntPtr hWnd)
    {
        _ = GetWindowThreadProcessId(hWnd, out var pid);
        return pid;
    }

    /// <summary>从点击点拿到「真正属于那个弹窗」的顶层窗口：从命中窗口往上找到 root owner。</summary>
    public static IntPtr RootOwnerOf(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return IntPtr.Zero;
        var root = GetAncestor(hWnd, GA_ROOTOWNER);
        if (root == IntPtr.Zero) root = GetAncestor(hWnd, GA_ROOT);
        return root == IntPtr.Zero ? hWnd : root;
    }

    public static POINT CursorPosition()
    {
        _ = GetCursorPos(out var pt);
        return pt;
    }



    /// <summary>
    /// 这个窗口是不是本工具自己的（含子窗口/弹出层）。
    /// 抓取时点到自己身上必须识别出来，否则会「抓到自己」当成结果。
    /// </summary>
    public static bool IsOwnWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            // GA_ROOT = 2：先归到顶层窗口，再比进程，避免点到自己的子控件时漏判。
            var root = GetAncestor(hwnd, 2);
            if (root != IntPtr.Zero) hwnd = root;

            GetWindowThreadProcessId(hwnd, out var pid);
            return pid == (uint)Environment.ProcessId;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
