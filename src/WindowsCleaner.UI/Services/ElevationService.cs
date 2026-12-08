using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using WindowsCleaner.Core.Elevation;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Util;

namespace WindowsCleaner.UI.Services;

/// <summary>
/// 提权的「执行」部分（判定在 Core 的 <see cref="ElevationDecider"/>，那部分是纯逻辑、可单测）。
///
/// 这里只负责三件有副作用的事：
///   1）以管理员身份重启自己（ShellExecute + runas，先退掉旧后台）；
///   2）只重启后台（界面已是管理员、后台不是）；
///   3）切回标准用户（必须借 explorer.exe，直接 Start 会继承管理员令牌）。
/// </summary>
public static class ElevationService
{
    /// <summary>界面进程自己的 exe 路径（重启时用）。</summary>
    public static string SelfExe
    {
        get
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
            return Path.Combine(AppContext.BaseDirectory, "WindowsCleaner.exe");
        }
    }

    /// <summary>
    /// 以管理员身份重启：先让后台 Worker 退出（否则会留下一个标准用户权限的旧后台），
    /// 再带 <c>--wait-for-pid</c> 拉起新的自己，最后退出。
    /// </summary>
    public static async Task<(bool Started, string Message)> RelaunchElevatedAsync(IntPtr ownerHwnd, string extraArgs = "")
    {
        _ = ownerHwnd;
        try
        {
            await WorkerClient.ShutdownWorkerAsync().ConfigureAwait(false);
            ActivityLog.Audit("elevation", "用户要求以管理员身份重启");

            var psi = new ProcessStartInfo
            {
                FileName = SelfExe,
                Arguments = ("--elevated --wait-for-pid " + Environment.ProcessId + (string.IsNullOrEmpty(extraArgs) ? "" : " " + extraArgs)),
                UseShellExecute = true,
                Verb = "runas",
            };
            Process.Start(psi);
            return (true, "已发起提权，请在弹出的 UAC 窗口里确认。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            ActivityLog.Info("elevation", "用户取消了 UAC");
            return (false, "你取消了管理员授权。工具会继续以标准用户运行，功能照用，只是深度检查会少查一部分。");
        }
        catch (Exception ex)
        {
            ActivityLog.Error("elevation", "提权重启失败：" + ex);
            return (false, "提权重启失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 切回标准用户。注意不能直接 Process.Start —— 从管理员进程拉起的子进程**还是管理员**。
    /// 正确做法是让 explorer.exe（运行在中等完整性级别）替我们启动。
    /// </summary>
    public static async Task<(bool Started, string Message)> RelaunchStandardAsync()
    {
        try
        {
            await WorkerClient.ShutdownWorkerAsync().ConfigureAwait(false);
            ActivityLog.Audit("elevation", "用户要求切回标准用户");

            // explorer.exe 只接受一个路径参数：第二个参数（--wait-for-pid N）会被丢掉，
            // 新实例抢不到单实例锁 → 弹「已经在运行」然后退出 → 用户点了「切回标准用户」就彻底没界面了。
            // 改成交接文件：旧进程写 pid，新实例读它并等待。
            try
            {
                AppPaths.EnsureAll();
                File.WriteAllText(AppPaths.HandoffFile, Environment.ProcessId.ToString());
            }
            catch (Exception ex)
            {
                ActivityLog.Warn("elevation", "写交接文件失败（新实例可能等不到旧进程退出）：" + ex.Message);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + SelfExe + "\"",
                UseShellExecute = true,
            });
            return (true, "已请求资源管理器以标准用户重新启动。");
        }
        catch (Exception ex)
        {
            ActivityLog.Error("elevation", "切回标准用户失败：" + ex);
            return (false, "切回标准用户失败：" + ex.Message);
        }
    }

    /// <summary>界面已是管理员、后台不是：只重启后台（新后台会继承管理员令牌）。</summary>
    public static async Task<bool> RestartWorkerOnlyAsync()
    {
        try
        {
            ActivityLog.Audit("elevation", "重启后台以继承管理员权限");
            return await WorkerClient.RestartWorkerAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ActivityLog.Error("elevation", "重启后台失败：" + ex);
            return false;
        }
    }
}
