using System.Text;
using WindowsCleaner.Core.Win32;

namespace WindowsCleaner.Core.Wmi;

/// <summary>
/// 按 PID 找窗口。弹窗溯源正常走「用户点哪里就查哪个 hwnd」，
/// 这里用于自检与「已知 PID，帮我找出它的窗口」这种场景。
/// 选窗口的规则：可见、有标题、面积最大（弹窗通常比隐藏的辅助窗口有意义）。
/// </summary>
public static class WindowFinder
{
    public sealed record FoundWindow(long Hwnd, int Pid, string ClassName, string Title, int Width, int Height);

    public static List<FoundWindow> AllVisibleTopLevel()
    {
        var list = new List<FoundWindow>();
        try
        {
            WindowNative.EnumWindows((hwnd, lparam) =>
            {
                if (!WindowNative.IsWindowVisible(hwnd)) return true;
                var title = WindowNative.TitleOf(hwnd);
                if (string.IsNullOrWhiteSpace(title)) return true;
                // 注意：这里的 lambda 参数不能叫 _，否则下面的 `_ = ...` 会变成给它赋值。
                WindowNative.GetWindowRect(hwnd, out var rect);
                var pid = (int)WindowNative.PidOf(hwnd);
                if (pid <= 0) return true;
                list.Add(new FoundWindow(hwnd.ToInt64(), pid, WindowNative.ClassNameOf(hwnd), title,
                    rect.Width, rect.Height));
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception)
        {
            // 枚举失败就返回已收集到的。
        }
        return list;
    }

    public static FoundWindow? FindForPid(int pid)
    {
        var candidates = AllVisibleTopLevel().Where(w => w.Pid == pid).ToList();
        if (candidates.Count == 0) return null;
        return candidates.OrderByDescending(w => w.Width * (long)w.Height).First();
    }

    public static FoundWindow? Describe(long hwndValue)
    {
        var hwnd = new IntPtr(hwndValue);
        if (hwndValue == 0 || !WindowNative.IsWindow(hwnd)) return null;
        _ = WindowNative.GetWindowRect(hwnd, out var rect);
        return new FoundWindow(hwndValue, (int)WindowNative.PidOf(hwnd), WindowNative.ClassNameOf(hwnd),
            WindowNative.TitleOf(hwnd), rect.Width, rect.Height);
    }

    /// <summary>给自检用：把「有哪些进程有可见窗口」打出来。</summary>
    public static string Dump()
    {
        var sb = new StringBuilder();
        foreach (var window in AllVisibleTopLevel().OrderByDescending(w => w.Width * (long)w.Height).Take(40))
        {
            sb.AppendLine($"{window.Pid,7}  {window.Width}x{window.Height,-5}  {window.ClassName,-28}  {Truncate(window.Title, 50)}");
        }
        return sb.ToString();
    }

    private static string Truncate(string text, int max) =>
        string.IsNullOrEmpty(text) ? "" : (text.Length <= max ? text : text[..max] + "…");
}
