using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using WindowsCleaner.Core.Elevation;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Win32;
using WindowsCleaner.UI.Services;
using WindowsCleaner.UI.Views;
using System.IO;
using WindowsCleaner.Worker.Popup;

namespace WindowsCleaner.UI;

/// <summary>
/// 主窗口：左侧导航 + 七个视图。窗口本身不承担任何扫描/处置逻辑，
/// 只负责「把用户的操作交给 Worker，把 Worker 的结论如实显示出来」。
/// </summary>
public partial class MainWindow : Window
{
    private readonly Dictionary<string, UserControl> _views = new();
    private readonly MouseClickCapture _capture = new();

    /// <summary>
    /// 抓取模式下的置顶提示条。为什么需要它：
    /// 低层钩子里 SetCursor 设的十字光标会被鼠标所在程序的窗口重新覆盖（很多程序自己设光标），
    /// 表现出来就是「十字框消失了、完全不知道在抓取」。所以给一块自己画的提示条，
    /// 不依赖系统光标是否被覆盖。
    /// </summary>
    private readonly CaptureOverlay _captureOverlay = new();
    private readonly DispatcherTimer _statusTimer;
    private IntPtr _hwnd;
    private bool _trayHintShown;
    private bool _statusBusy;
    private string _currentKey = "";

    public static event Action<string, string>? StatusChanged;

    public MainWindow()
    {
        InitializeComponent();

        Nav.Items.Add(new ListBoxItem { Content = "弹窗溯源", Tag = "trace" });
        Nav.Items.Add(new ListBoxItem { Content = "持久化扫描", Tag = "scan" });
        Nav.Items.Add(new ListBoxItem { Content = "进程", Tag = "processes" });
        Nav.Items.Add(new ListBoxItem { Content = "进程关系", Tag = "relations" });
        Nav.Items.Add(new ListBoxItem { Content = "卸载引导", Tag = "uninstall" });
        Nav.Items.Add(new ListBoxItem { Content = "复活链检查", Tag = "revival" });
        Nav.Items.Add(new ListBoxItem { Content = "受控重置", Tag = "reset" });
        Nav.Items.Add(new ListBoxItem { Content = "默认应用", Tag = "apps" });
        Nav.Items.Add(new ListBoxItem { Content = "操作日志", Tag = "log" });
        Nav.Items.Add(new ListBoxItem { Content = "设置", Tag = "settings" });

        _captureOverlay.Clicked += OnCaptured;
        _captureOverlay.Cancelled += () =>
        {
            ShowFromTray();
            HeaderHint.Text = "已取消抓取。";
        };
        _capture.Cancelled += () =>
        {
            HideCaptureOverlay();
            ShowFromTray();
            HeaderHint.Text = "已取消抓取。";
        };

        // 主题：应用一次当前设置，并让按钮文字跟着走。
        ThemeManager.Apply(AppSettingsStore.Current.Theme);
        ThemeManager.Applied += UpdateThemeButton;
        ThemeManager.Applied += ThemeManager.RefreshWindowChrome;
        UpdateThemeButton();
        Loaded += (_, _) => UpdateThemeButton();

        // 设置变了（通俗语言 / 主题）：丢掉缓存的视图，下次切过去时按新设置重建，
        // 否则类别名、列头这些「构造时算好」的文字会停在旧设置上。
        AppSettingsStore.Changed += () => Dispatcher.BeginInvoke(new Action(DropCachedViews));

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        // DispatcherTimer 不防重入：RefreshStatusAsync 里有 await（最长可等 6 秒拉后台），
        // 一让出 UI 线程下一拍就会再进来，于是每 3 秒叠一层状态刷新、日志被刷屏。
        _statusTimer.Tick += async (_, _) =>
        {
            if (_statusBusy) return;
            _statusBusy = true;
            try { await RefreshStatusAsync(); }
            finally { _statusBusy = false; }
        };
        _statusTimer.Start();

        Loaded += async (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
            GlobalInput.RegisterCaptureHotkey(_hwnd, BeginCapture);
            Nav.SelectedIndex = 0;
            await RefreshStatusAsync();
            ThemeManager.RefreshWindowChrome();

            // 默认管理员模式被取消 / 失败时，把原因写在黄色横幅里，不让用户以为「提权成功了」。
            if (!string.IsNullOrWhiteSpace(App.PendingElevationNote))
            {
                ShowScopeWarning(App.PendingElevationNote);
                App.PendingElevationNote = "";
            }
        };
    }

    public string CurrentKey => _currentKey;

    /// <summary>丢掉缓存的视图：设置（通俗语言/主题）变了之后，按新设置重建当前视图。</summary>
    public void DropCachedViews()
    {
        var key = _currentKey;
        _views.Clear();
        if (key.Length == 0) return;

        // 立刻重建当前视图，否则用户会看到「设置改了但界面没变」。
        var view = CreateView(key);
        _views[key] = view;
        ContentHost.Content = view;
        if (view is ProcessesView processes) processes.OnActivated(null);
        if (view is AppsView appsInit) appsInit.OnActivated(null);
        if (view is SettingsView) { /* 设置页自己读当前值 */ }
    }

    /// <summary>顶栏的主题按钮：日间 ↔ 夜间。按钮上写的是「点了会变成什么」。</summary>
    private void OnThemeClick(object sender, RoutedEventArgs e)
    {
        var next = ThemeManager.IsDark ? ThemeMode.Light : ThemeMode.Dark;
        AppSettingsStore.SetTheme(next);
        UpdateThemeButton();
        SetHint(next == ThemeMode.Dark ? "已切到夜间模式。" : "已切到日间模式。");
    }

    private void UpdateThemeButton()
    {
        if (BtnThemeText is null) return;
        BtnThemeText.Text = ThemeManager.IsDark ? "日间" : "夜间";
        if (BtnTheme is not null)
        {
            BtnTheme.ToolTip = ThemeManager.IsDark ? "当前是夜间模式，点一下切到日间" : "当前是日间模式，点一下切到夜间";
        }
    }

    /// <summary>按当前提权状态刷新顶栏按钮、状态栏徽标与托盘图标。</summary>
    public void RefreshElevationUi()
    {
        var uiElevated = Token.IsElevated;
        var plan = ElevationDecider.Decide(uiElevated, WorkerClient.WorkerElevated);

        BtnElevateText.Text = plan.Title;
        BtnElevate.ToolTip = plan.Reason;
        BtnElevate.IsEnabled = plan.Action != ElevationAction.None;

        // 金盾 / 蓝盾：图标与文字一起变，色弱也能分辨
        ShieldPath.Fill = new System.Windows.Media.SolidColorBrush(uiElevated
            ? System.Windows.Media.Color.FromRgb(0xB0, 0x66, 0x08)
            : System.Windows.Media.Color.FromRgb(0x17, 0x69, 0xE0));

        ElevPillText.Text = uiElevated ? "管理员" : "标准用户";
        // 用资源引用而不是写死颜色：这样切主题时徽标也会跟着变。
        ElevPill.SetResourceReference(BackgroundProperty, uiElevated ? "GoldBg" : "HoverBg");
        ElevPillText.SetResourceReference(TextBlock.ForegroundProperty, uiElevated ? "GoldText" : "InkSoft");

        App.Tray?.SetElevated(uiElevated);
    }

    /// <summary>顶栏按钮：按计划执行（重启后台 / 提权重启 / 切回标准用户）。</summary>
    private async void OnElevateClick(object sender, RoutedEventArgs e) => await RunElevationAsync(showDialog: true);

    /// <summary>托盘菜单「提权状态」入口。</summary>
    public void ElevateMenuRequested() => _ = RunElevationAsync(showDialog: true);

    private async Task RunElevationAsync(bool showDialog)
    {
        var plan = ElevationDecider.Decide(Token.IsElevated, WorkerClient.WorkerElevated);

        if (plan.Action == ElevationAction.None)
        {
            if (showDialog) MessageBox.Show(plan.Reason, "提权状态", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (showDialog && !string.IsNullOrEmpty(plan.Reason))
        {
            var go = MessageBox.Show(plan.Reason + "\n\n继续吗？", "提权状态",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (go != MessageBoxResult.Yes) return;
        }

        BtnElevate.IsEnabled = false;
        try
        {
            switch (plan.Action)
            {
                case ElevationAction.RestartWorkerOnly:
                {
                    SetHint("正在以管理员身份重启后台…");
                    var ok = await ElevationService.RestartWorkerOnlyAsync();
                    SetHint(ok ? "后台已换成管理员权限。" : "后台重启失败，请看日志。");
                    await RefreshStatusAsync();
            ThemeManager.RefreshWindowChrome();

            // 默认管理员模式被取消 / 失败时，把原因写在黄色横幅里，不让用户以为「提权成功了」。
            if (!string.IsNullOrWhiteSpace(App.PendingElevationNote))
            {
                ShowScopeWarning(App.PendingElevationNote);
                App.PendingElevationNote = "";
            }
                    break;
                }

                case ElevationAction.RelaunchElevated:
                {
                    SetHint("正在请求管理员权限…");
                    var (started, message) = await ElevationService.RelaunchElevatedAsync(_hwnd);
                    if (!started)
                    {
                        MessageBox.Show(message, "提权", MessageBoxButton.OK, MessageBoxImage.Information);
                        SetHint(message);
                        RefreshElevationUi();
                        return;
                    }

                    // 新实例带 --wait-for-pid，会等我们退出后接管单实例锁。
                    ExitApplication();
                    break;
                }

                case ElevationAction.RelaunchStandard:
                {
                    SetHint("正在切回标准用户…");
                    var (started, message) = await ElevationService.RelaunchStandardAsync();
                    if (!started)
                    {
                        MessageBox.Show(message, "提权", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    ExitApplication();
                    break;
                }
            }
        }
        finally
        {
            BtnElevate.IsEnabled = true;
        }
    }

    /// <summary>切换视图（供各视图之间跳转用）。</summary>
    public void Navigate(string key, object? arg = null)
    {
        foreach (ListBoxItem item in Nav.Items)
        {
            if ((string?)item.Tag == key)
            {
                Nav.SelectedItem = item;
                break;
            }
        }

        if (_views.TryGetValue(key, out var view))
        {
            switch (view)
            {
                case ScanView scan: scan.OnActivated(arg); break;
                case TraceView trace: trace.OnActivated(arg); break;
                case RelationsView relations: relations.OnActivated(arg); break;
                case UninstallView uninstall: uninstall.OnActivated(arg); break;
                case RevivalView revival: revival.OnActivated(arg); break;
                case ResetView reset: reset.OnActivated(arg); break;
                case ProcessesView processes: processes.OnActivated(arg); break;
                case AppsView apps: apps.OnActivated(arg); break;
            }
        }
    }

    private UserControl CreateView(string key) => key switch
    {
        "trace" => new TraceView(this),
        "scan" => new ScanView(this),
        "processes" => new ProcessesView(this),
        "relations" => new RelationsView(this),
        "uninstall" => new UninstallView(this),
        "revival" => new RevivalView(this),
        "reset" => new ResetView(this),
        "apps" => new AppsView(this),
        "settings" => new SettingsView(this),
        "log" => new LogView(this),
        _ => new TraceView(this),
    };

    private void OnNavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is not ListBoxItem item) return;
        var key = (string?)item.Tag ?? "trace";
        if (!_views.TryGetValue(key, out var view))
        {
            view = CreateView(key);
            _views[key] = view;
        }

        _currentKey = key;
        ContentHost.Content = view;
        if (view is ScanView scan) scan.OnActivated(null);
        if (view is ResetView reset) reset.OnActivated(null);
        if (view is LogView log) log.OnActivated(null);
        // 进程页每次切过来都刷新：进程是活的，缓存一份列表没意义。
        if (view is ProcessesView processes) processes.OnActivated(null);
        if (view is AppsView appsInit) appsInit.OnActivated(null);
    }

    // ── 顶栏动作
    private void OnCaptureClick(object sender, RoutedEventArgs e) => BeginCapture();

    private async void OnQuickScanClick(object sender, RoutedEventArgs e) => await RunScanAsync("quick");

    private async void OnDeepScanClick(object sender, RoutedEventArgs e) => await RunScanAsync("deep");

    public void RunQuickScan() => _ = RunScanAsync("quick");

    public async Task RunScanAsync(string kind)
    {
        BtnQuickScan.IsEnabled = false;
        BtnDeepScan.IsEnabled = false;
        try
        {
            HeaderHint.Text = kind == "deep" ? "正在深度扫描（WMI、任务、服务、互拉关系）…" : "正在快速扫描…";
            var report = await WorkerClient.CallTypedAsync<ScanReport>(Core.Ipc.WorkerMethods.Scan, new { kind = kind }, 300_000);
            if (report is null)
            {
                HeaderHint.Text = "扫描没有拿到结果，请看状态栏与日志。";
                return;
            }

            HeaderHint.Text = "扫描完成：" + report.SummaryText;
            Navigate("scan", report);
            ShowScopeWarning(report.ScopeWarning);
        }
        finally
        {
            BtnQuickScan.IsEnabled = true;
            BtnDeepScan.IsEnabled = true;
        }
    }

    public void ShowScopeWarning(string warning)
    {
        if (string.IsNullOrWhiteSpace(warning))
        {
            BannerBar.Visibility = Visibility.Collapsed;
            return;
        }
        BannerText.Text = "注意：" + warning;
        BannerBar.Visibility = Visibility.Visible;
    }

    public void SetHint(string text) => HeaderHint.Text = text;

    /// <summary>进入抓取模式：装鼠标钩子，等用户点一下。</summary>
    public void BeginCapture()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        HeaderHint.Text = "抓取模式：点那个弹窗即可（右键或 Esc 取消）。这一下点击不会传给弹窗。";

        // 不再依赖低层鼠标钩子：钩子在有的机器上「装得上但不回调」，
        // 轮询又会漏掉短促点击。改成一块全屏覆盖层自己接点击，
        // 收到点击后先藏起来，再取下面那个真实窗口 —— 这条路是确定的。
        _captureOverlay.Show();

        // 主窗口让开，否则它常压着要被点的弹窗
        App.Tray?.ShowBalloon("抓取模式已就绪", "现在用鼠标点那个弹窗（右键或 Esc 取消）。");
        WindowState = WindowState.Minimized;
    }
    private void ShowCaptureOverlay() => _captureOverlay.Show();

    private void HideCaptureOverlay() => _captureOverlay.Hide();
    private async void OnCaptured(Point point)
    {
        // 关键顺序：必须在主窗口回到原位之前取句柄。窗口一恢复就会盖住鼠标位置，
        // WindowFromPoint 便返回自己 —— 这正是「怎么点都只抓到自己」的原因。
        var hwnd = WindowNative.WindowFromPoint(new WindowNative.POINT { X = (int)point.X, Y = (int)point.Y });

        HideCaptureOverlay();
        ShowFromTray();
        HeaderHint.Text = "正在查这个窗口属于哪个进程…";

        // 点到的还是自己：说清楚，并且重新进入抓取，别把「查自己」当成结果。
        if (hwnd == IntPtr.Zero || WindowNative.IsOwnWindow(hwnd))
        {
            HeaderHint.Text = "点到的是本工具自己的窗口或桌面——请再点一次那个弹窗（右键取消）。";
            _capture.Start();
            _captureOverlay.Show();
            WindowState = WindowState.Minimized;
            return;
        }

        var result = await WorkerClient.CallTypedAsync<WindowsCleanerResult>(
            Core.Ipc.WorkerMethods.TracePopup, new { hwnd = hwnd.ToInt64() }, 20_000);

        Navigate("trace", result);
        if (result is not null && result.Ok)
        {
            HeaderHint.Text = result.Message;
            if (result.LimitedByElevation) ShowScopeWarning(result.ElevationNote ?? "");
        }
        else
        {
            HeaderHint.Text = result?.Message ?? "抓取失败：Worker 没有回应。";
        }
    }

    // ── 托盘/生命周期
    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public async Task OpenLogsAsync()
    {
        await WorkerClient.CallAsync(Core.Ipc.WorkerMethods.LogOpen);
        Navigate("log");
    }

    public void ExitApplication()
    {
        _captureOverlay.Dispose();
        GlobalInput.UnregisterCaptureHotkey(_hwnd);
        _capture.Dispose();
        _statusTimer.Stop();

        // 先把后台停掉再退：过去是即发即忘，Worker（往往还是管理员）经常变成孤儿进程，
        // 下次启动时又被复用成「权限不对的旧后台」。这里同步等应答（最多 3 秒）。
        try { WorkerClient.ShutdownWorkerAsync(3000).GetAwaiter().GetResult(); } catch { }

        App.Tray?.Dispose();
        Application.Current.Shutdown();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // 用户要求：关窗口就直接退出，不再隐藏到托盘。
        // 托盘图标仍然保留（想常驻的人可以最小化），但「×」= 退出。
        if (_exitRequested)
        {
            base.OnClosing(e);
            return;
        }

        _exitRequested = true;
        try { App.Tray?.Dispose(); } catch (Exception) { /* 托盘图标删不掉不影响退出 */ }

        // 先把后台停掉再退，避免留下孤儿 Worker 进程（最多等 3 秒）
        try { WorkerClient.ShutdownWorkerAsync(3000).GetAwaiter().GetResult(); } catch { }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);

        // 关键：App.xaml 是 ShutdownMode="OnExplicitShutdown"，不显式 Shutdown 的话，
        // 点 × 之后窗口没了、托盘没了，进程却还活着（占着单实例锁，再双击会提示「已经在托盘里」，
        // 而托盘里根本没有它）。如果是管理员实例，这就是一个看不见的提权常驻进程。
        Application.Current.Shutdown();
    }
    private bool _exitRequested;

    public void CloseForReal()
    {
        _exitRequested = true;
        Close();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (GlobalInput.IsHotkeyMessage(msg, wParam))
        {
            BeginCapture();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private async Task RefreshStatusAsync()
    {
        var alive = await Core.Ipc.PipeClient.IsAliveAsync(WorkerClient.PipeName, 400);
        if (!alive)
        {
            StatusText.Text = "后台 Worker 没有响应，正在重试…";
            StatusRight.Text = DateTime.Now.ToString("HH:mm:ss");
            RefreshElevationUi();
            await WorkerClient.EnsureStartedAsync();
            return;
        }

        // 每次重新握手：换过权限的后台、刚重启的后台都能第一时间反映到状态栏。
        await WorkerClient.RefreshHelloAsync();

        var parts = new List<string>
        {
            "后台：" + (WorkerClient.Version.Length > 0 ? "Worker " + WorkerClient.Version : "已连接") +
            (WorkerClient.WorkerElevated ? "（管理员）" : "（标准用户）"),
            "当前用户：" + Token.UserName,
            "提权：" + ElevationDecider.DescribeState(Token.IsElevated, WorkerClient.WorkerElevated),
        };
        if (!WorkerClient.CommandLineAvailable) parts.Add("命令行读取不可用（WMI 被限制）");
        StatusText.Text = string.Join("　|　", parts);
        StatusRight.Text = DateTime.Now.ToString("HH:mm:ss");
        RefreshElevationUi();
    }
}
