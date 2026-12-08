using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Win32;
using WindowsCleaner.UI.Services;

namespace WindowsCleaner.UI;

/// <summary>
/// WindowsCleaner —— 标准用户常驻的界面进程。它不直接扫盘、不直接提权：
/// 所有扫描与动作都通过命名管道交给 Worker，提权动作由 Worker 再转给 Elevator。
///
/// 关于自身提权：默认以标准用户运行（manifest 是 asInvoker），
/// 用户点顶栏的「以管理员身份重启」才用 ShellExecute(runas) 拉起一个管理员实例，
/// 后台 Worker 会跟着继承管理员令牌。切换流程见 ElevationService。
/// </summary>
public partial class App : Application
{
    public static MainWindow? Shell { get; private set; }

    public static TrayIcon? Tray { get; private set; }

    private Mutex? _singleInstance;
    private DateTime _lastDialogAt = DateTime.MinValue;

    /// <summary>自动提权被取消 / 失败时留给界面的提示（显示在黄色横幅里）。</summary>
    public static string PendingElevationNote { get; set; } = "";

    protected override async void OnStartup(StartupEventArgs e)
    {
        // 异常处理必须最先注册：提权判断、等待旧实例这些早期步骤里抛出的异常，
        // 过去会因为注册得太晚而直接变成未处理异常（WER 崩、日志里一个字都没有）。
        DispatcherUnhandledException += OnUnhandled;

        try
        {
            await StartupCoreAsync(e).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ActivityLog.Error("ui", "启动失败：" + ex);
            try
            {
                MessageBox.Show("WindowsCleaner 启动失败：\n" + ex.Message, "WindowsCleaner",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch (Exception)
            {
                // 连弹框都失败就只留日志
            }
            Shutdown();
        }
    }

    private async Task StartupCoreAsync(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 提权重启时用：等旧实例真正退出再继续，否则两个实例会抢单实例锁。
        var waitForPid = ReadIntArg(e.Args, "--wait-for-pid");
        if (waitForPid is > 0 and var pid)
        {
            await WaitForExitAsync(pid, TimeSpan.FromSeconds(20)).ConfigureAwait(true);
        }
        else
        {
            // 「切回标准用户」靠 explorer.exe 启动，它只接受一个路径参数（--wait-for-pid 会被丢掉），
            // 所以旧进程把 pid 写进交接文件。没有这一步，新实例会抢不到锁然后自己退出。
            var handoffPid = ReadHandoffPid();
            if (handoffPid > 0)
            {
                await WaitForExitAsync(handoffPid, TimeSpan.FromSeconds(20)).ConfigureAwait(true);
                TryDeleteHandoff();
            }
        }

        // 默认管理员模式：能提权就当场提权（这一步必须在建窗口之前，
        // 而且要在抢单实例锁之前 —— 新实例会等我们退场）。
        if (await TryAutoElevateAsync(e.Args).ConfigureAwait(true)) return;

        // 单实例：托盘工具开两个会互相抢热键、抢日志。
        _singleInstance = new Mutex(true, @"Local\WindowsCleaner.UI." + PipeNames.UserTag, out var isFirst);
        if (!isFirst)
        {
            MessageBox.Show("WindowsCleaner 已经在运行了（在屏幕右下角的托盘里）。", "WindowsCleaner",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        AppPaths.EnsureAll();
        ActivityLog.Info("ui", "界面启动（" + Token.DescribeElevation() + "）");

        Shell = new MainWindow();
        // 标题栏/任务栏图标按当前提权状态选：蓝盾 vs 金盾。
        Shell.Icon = IconAssets.LoadImage(Token.IsElevated);

        Tray = new TrayIcon(Shell);
        Tray.Install(Token.IsElevated);

        _ = Task.Run(async () =>
        {
            var ok = await WorkerClient.EnsureStartedAsync().ConfigureAwait(false);
            ActivityLog.Info("ui", ok ? "Worker 已就绪" : "Worker 启动失败，界面会在需要时重试");
            if (!ok) return;

            // 界面是管理员而后台不是：自动把后台换成管理员版本，
            // 否则「深度扫描」会悄悄少查 TaskCache / WMI 订阅。
            if (Token.IsElevated && !WorkerClient.WorkerElevated)
            {
                ActivityLog.Warn("ui", "后台不是管理员，自动重启后台");
                await WorkerClient.RestartWorkerAsync().ConfigureAwait(false);
                await Dispatcher.InvokeAsync(() => Shell?.RefreshElevationUi());
            }
        });

        Shell.Show();
        Shell.Activate();

        // 首次启动弹一次「加入群聊」：群二维码 / 群号（可复制） / 一键跳转链接。
        // 直接同步弹：丢到 ApplicationIdle 时，主窗口若被别的程序挡住会连带把弹窗一起压住。
        if (e.Args.Any(a => a.Equals("--show-group", StringComparison.OrdinalIgnoreCase)))
            ShowGroupInviteNow();
        else
            ShowGroupInviteIfNeeded();
    }

    private void ShowGroupInviteIfNeeded()
    {
        try
        {
            var settings = AppSettingsStore.Current;
            if (settings.GroupInviteShown || settings.GroupInviteSuppressed) return;

            var window = new Views.GroupInviteWindow();
            window.ShowDialog();
            AppSettingsStore.SetGroupInviteShown(true, window.SuppressNextTime);
        }
        catch (Exception ex)
        {
            // 弹窗本身出问题绝不能影响主功能。
            ActivityLog.Warn("ui", "群聊弹窗打开失败：" + ex.Message);
        }
    }

    /// <summary>设置页的「现在打开群聊弹窗」：忽略「已弹过/不再弹」两个标记。</summary>
    public static void ShowGroupInviteNow()
    {
        try
        {
            var window = new Views.GroupInviteWindow();
            window.ShowDialog();
            AppSettingsStore.SetGroupInviteShown(true, window.SuppressNextTime);
        }
        catch (Exception ex)
        {
            ActivityLog.Warn("ui", "群聊弹窗打开失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 默认管理员模式：账户能提权、又还没提权、用户也没关掉这个选项时，重新拉一个管理员实例。
    /// 返回 true 表示「已经把这个实例交出去了」，调用方应当直接退出。
    ///
    /// 三个刻意的约束：
    ///  · 标准用户账户直接跳过（否则会卡在凭据框上，等于打不开软件）；
    ///  · 取消 UAC 后继续以标准权限运行，并留一行提示，绝不死循环；
    ///  · 用 --elevated-attempted 标记，保证同一个进程链只尝试一次。
    /// </summary>
    private static async Task<bool> TryAutoElevateAsync(string[] args)
    {
        if (Token.IsElevated) return false;
        if (args.Any(a => a.Equals("--elevated-attempted", StringComparison.OrdinalIgnoreCase))) return false;
        if (!AppSettingsStore.Current.AutoElevate) return false;
        if (!Token.CanElevate) return false;

        AppPaths.EnsureAll();
        ActivityLog.Info("ui", "默认管理员模式：请求管理员权限");
        await WorkerClient.ShutdownWorkerAsync().ConfigureAwait(false);

        var (started, message) = await ElevationService
            .RelaunchElevatedAsync(IntPtr.Zero, "--elevated-attempted")
            .ConfigureAwait(false);

        if (started)
        {
            // 新实例（带 --elevated-attempted）会等我们退出后接管单实例锁。
            Current.Shutdown();
            return true;
        }

        PendingElevationNote = message + "（这次以标准用户运行，深度检查会少查一部分）";
        ActivityLog.Warn("ui", "自动提权未完成：" + message);
        return false;
    }

    private static int? ReadIntArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out var value))
                return value;
        }
        return null;
    }

    /// <summary>读「切回标准用户」时旧进程留下的 pid（读不到或已经退出都返回 0）。</summary>
    private static int ReadHandoffPid()
    {
        try
        {
            if (!File.Exists(AppPaths.HandoffFile)) return 0;
            var text = File.ReadAllText(AppPaths.HandoffFile).Trim();
            return int.TryParse(text, out var pid) && pid > 0 && pid != Environment.ProcessId ? pid : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static void TryDeleteHandoff()
    {
        try { if (File.Exists(AppPaths.HandoffFile)) File.Delete(AppPaths.HandoffFile); }
        catch (Exception) { /* 删不掉不影响启动，下次读到的 pid 已经不存在了 */ }
    }

    private static async Task WaitForExitAsync(int pid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) return;
            }
            catch (ArgumentException)
            {
                return; // 已经没了
            }
            catch (Exception)
            {
                return;
            }
            await Task.Delay(200).ConfigureAwait(true);
        }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ActivityLog.Error("ui", "未处理异常：" + e.Exception);

        // 弹窗要节流：WPF 的布局异常可能每秒抛几十次，届时光弹窗就能把程序卡死。
        var silent = (DateTime.UtcNow - _lastDialogAt).TotalSeconds < 20;
        e.Handled = true;
        if (silent) return;

        _lastDialogAt = DateTime.UtcNow;
        MessageBox.Show("界面遇到一个未预期的问题：\n" + e.Exception.Message +
                        "\n\n程序会继续运行，详细信息已写入日志（同类问题 20 秒内不再弹窗）。", "WindowsCleaner",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Tray?.Dispose();
        try
        {
            _singleInstance?.ReleaseMutex();
            _singleInstance?.Dispose();
        }
        catch (Exception)
        {
            // 退出路径不抛。
        }
        ActivityLog.Info("ui", "界面退出");
        base.OnExit(e);
    }
}
