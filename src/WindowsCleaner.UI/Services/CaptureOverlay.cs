using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using WindowsCleaner.Core.Logging;

namespace WindowsCleaner.UI.Services;

/// <summary>
/// 抓取模式的覆盖层（多显示器 / 高 DPI 版）。
///
/// 旧实现的两个毛病，都是同一个根因：**单位混用**。
///   · 光标坐标（GetCursorPos / WindowFromPoint）是**物理像素**；
///   · WPF 的 Left/Top/Line.X 是**设备无关单位（DIP）**，150% 缩放下 1 DIP = 1.5 像素。
/// 于是准星越远离屏幕原点偏得越多；多显示器时 VirtualScreen 的偏移也是 DIP，整块会错位。
///
/// 现在：
///   · **每个显示器一块覆盖层**，用 SetWindowPos 按该显示器的物理矩形精确铺满；
///   · 准星坐标一律「物理像素 − 该显示器物理左上角，再除以该显示器的缩放比例」；
///   · 点击位置直接取 GetCursorPos（物理像素），不经过 WPF 坐标换算；
///   · 右键 / Esc 取消；点到本工具自己的窗口由上层判断。
///
/// 覆盖层自己接点击（不用低层钩子）：钩子在有些机器上装得上却不回调，
/// 这条路是确定的 —— 收到点击先把自己藏起来，再取下面的真实窗口。
/// </summary>
public sealed class CaptureOverlay : IDisposable
{
    private const int MonitorDefaultToNull = 0;
    private const uint MonitorInfofPrimary = 0x00000001;
    private const int MdttEffectiveDpi = 0;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int Size;
        public RECT Monitor;
        public RECT Work;
        public uint Flags;
    }

    /// <summary>一块覆盖层 = 一个显示器。</summary>
    private sealed class Screen
    {
        public Window Window = null!;
        public Canvas Canvas = null!;
        public Line Vertical = null!;
        public Line Horizontal = null!;
        public Ellipse Ring = null!;
        public int Left;
        public int Top;
        public int Width;
        public int Height;
        public double ScaleX = 1;
        public double ScaleY = 1;

        public bool Contains(int x, int y) => x >= Left && x < Left + Width && y >= Top && y < Top + Height;
    }

    private readonly List<Screen> _screens = new();
    private DispatcherTimer? _timer;
    private bool _closing;

    public event Action<Point>? Clicked;

    public event Action? Cancelled;

    public bool IsVisible => _screens.Count > 0;

    public void Show()
    {
        if (_screens.Count > 0) return;
        _closing = false;

        try
        {
            var monitors = Enumerate();
            if (monitors.Count == 0)
            {
                ActivityLog.Warn("ui", "没枚举到显示器，抓取覆盖层无法显示");
                return;
            }

            foreach (var (left, top, width, height, primary) in monitors)
            {
                _screens.Add(CreateScreen(left, top, width, height, primary));
            }

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            _timer.Tick += (_, _) => UpdateCrosshair();
            _timer.Start();
            UpdateCrosshair();

            ActivityLog.Info("ui", "抓取覆盖层已显示：" + _screens.Count + " 个显示器");
        }
        catch (Exception ex)
        {
            ActivityLog.Warn("ui", "抓取覆盖层显示失败：" + ex.Message);
            Hide();
        }
    }

    public void Hide()
    {
        _closing = true;

        try
        {
            _timer?.Stop();
        }
        catch (Exception)
        {
            // 停不掉无所谓，窗口一关就没人看了。
        }
        _timer = null;

        foreach (var screen in _screens)
        {
            try
            {
                screen.Window.Close();
            }
            catch (Exception)
            {
                // 关不掉不能影响抓取结果。
            }
        }
        _screens.Clear();
    }

    public void Dispose() => Hide();

    // ── 建一块覆盖层
    private Screen CreateScreen(int left, int top, int width, int height, bool primary)
    {
        var stroke = new SolidColorBrush(Color.FromArgb(0xE6, 0x2F, 0x80, 0xFF));
        stroke.Freeze();

        var canvas = new Canvas { Background = new SolidColorBrush(Color.FromArgb(0x01, 0x00, 0x00, 0x00)) };

        var vertical = new Line { Stroke = stroke, StrokeThickness = 1, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        var horizontal = new Line { Stroke = stroke, StrokeThickness = 1, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        var ring = new Ellipse
        {
            Stroke = stroke,
            StrokeThickness = 1.6,
            Width = 26,
            Height = 26,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        canvas.Children.Add(vertical);
        canvas.Children.Add(horizontal);
        canvas.Children.Add(ring);

        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = primary,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 0,
            Top = 0,
            Width = 200,
            Height = 200,
            Cursor = Cursors.Cross,
            Content = canvas,
        };

        // 提示条只放在主屏（每块屏都放会显得吵）
        if (primary)
        {
            var hint = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x14, 0x16, 0x1A)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 8, 16, 8),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = "抓取模式：点要查的那个窗口　·　右键 / Esc 取消",
                    Foreground = Brushes.White,
                    FontSize = 13.5,
                    FontFamily = new FontFamily("Microsoft YaHei UI"),
                },
            };
            canvas.Children.Add(hint);
            hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            window.SizeChanged += (_, _) =>
            {
                Canvas.SetLeft(hint, Math.Max(8, (canvas.ActualWidth - hint.DesiredSize.Width) / 2));
                Canvas.SetTop(hint, 18);
            };
        }

        var screen = new Screen
        {
            Window = window,
            Canvas = canvas,
            Vertical = vertical,
            Horizontal = horizontal,
            Ring = ring,
            Left = left,
            Top = top,
            Width = width,
            Height = height,
        };

        // 点击 / 右键：位置一律用 GetCursorPos（物理像素），不做 WPF 坐标换算
        window.MouseLeftButtonDown += (_, _) => OnLeftClick();
        window.MouseRightButtonDown += (_, _) => OnCancel();
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) OnCancel();
        };
        window.MouseWheel += (_, e) =>
        {
            // 抓取时滚轮通常是误触，直接吃掉，避免滚到下面的页面
            e.Handled = true;
        };

        window.Show();

        // 用物理像素精确铺满这块显示器（WPF 的 Left/Top 是 DIP，混合 DPI 时不可靠）
        var handle = new WindowInteropHelper(window).Handle;
        SetWindowPos(handle, HwndTopmost, left, top, width, height, SwpNoActivate | SwpShowWindow);

        // 该显示器的缩放比例：把「物理像素」换算成这块屏上的 DIP
        var dpi = 96u;
        try
        {
            if (GetDpiForMonitor(FindMonitorHandle(left, top), MdttEffectiveDpi, out var dpiX, out _) == 0 && dpiX > 0)
                dpi = dpiX;
        }
        catch (Exception)
        {
            // shcore 不可用（很老的系统）就按 96 处理
        }

        screen.ScaleX = dpi / 96.0;
        screen.ScaleY = screen.ScaleX;

        if (primary) window.Activate();
        return screen;
    }

    // ── 点击 / 取消
    private void OnLeftClick()
    {
        if (_closing) return;

        if (!GetCursorPos(out var cursor))
        {
            Hide();
            return;
        }

        // 先藏起来：接下来要取「鼠标下面那个窗口」，留着覆盖层只会取到自己
        Hide();
        ActivityLog.Info("ui", "覆盖层收到点击 (" + cursor.X + "," + cursor.Y + ")");
        Clicked?.Invoke(new Point(cursor.X, cursor.Y));
    }

    private void OnCancel()
    {
        if (_closing) return;
        Hide();
        ActivityLog.Info("ui", "覆盖层收到取消（右键 / Esc）");
        Cancelled?.Invoke();
    }

    // ── 准星
    private void UpdateCrosshair()
    {
        if (_screens.Count == 0) return;

        try
        {
            if (!GetCursorPos(out var cursor)) return;

            foreach (var screen in _screens)
            {
                var onThisScreen = screen.Contains(cursor.X, cursor.Y);
                if (!onThisScreen)
                {
                    screen.Vertical.Visibility = Visibility.Collapsed;
                    screen.Horizontal.Visibility = Visibility.Collapsed;
                    screen.Ring.Visibility = Visibility.Collapsed;
                    continue;
                }

                // 物理 → 这块屏的 DIP：先减去该屏物理左上角，再除缩放
                var x = (cursor.X - screen.Left) / screen.ScaleX;
                var y = (cursor.Y - screen.Top) / screen.ScaleY;

                var w = screen.Canvas.ActualWidth > 0 ? screen.Canvas.ActualWidth : screen.Width / screen.ScaleX;
                var h = screen.Canvas.ActualHeight > 0 ? screen.Canvas.ActualHeight : screen.Height / screen.ScaleY;

                screen.Vertical.X1 = x;
                screen.Vertical.X2 = x;
                screen.Vertical.Y1 = 0;
                screen.Vertical.Y2 = h;
                screen.Vertical.Visibility = Visibility.Visible;

                screen.Horizontal.X1 = 0;
                screen.Horizontal.X2 = w;
                screen.Horizontal.Y1 = y;
                screen.Horizontal.Y2 = y;
                screen.Horizontal.Visibility = Visibility.Visible;

                Canvas.SetLeft(screen.Ring, x - screen.Ring.Width / 2);
                Canvas.SetTop(screen.Ring, y - screen.Ring.Height / 2);
                screen.Ring.Visibility = Visibility.Visible;
            }
        }
        catch (Exception)
        {
            // 每秒 30 次，偶尔读不到光标位置不影响功能。
        }
    }

    // ── 显示器枚举
    private static List<(int Left, int Top, int Width, int Height, bool Primary)> Enumerate()
    {
        var list = new List<(int, int, int, int, bool)>();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMonitor, _, _, _) =>
        {
            var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMonitor, ref info))
            {
                var r = info.Monitor;
                var primary = (info.Flags & MonitorInfofPrimary) != 0;
                var w = r.Right - r.Left;
                var h = r.Bottom - r.Top;
                if (w > 0 && h > 0) list.Add((r.Left, r.Top, w, h, primary));
            }
            return true;
        }, IntPtr.Zero);

        // 主屏排在最前面，保证提示条先建立在主屏上
        list.Sort((a, b) => b.Item5.CompareTo(a.Item5));
        return list;
    }

    private static IntPtr FindMonitorHandle(int left, int top)
    {
        var found = IntPtr.Zero;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMonitor, _, _, _) =>
        {
            var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMonitor, ref info) && info.Monitor.Left == left && info.Monitor.Top == top)
            {
                found = hMonitor;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
