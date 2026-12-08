using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Win32;

namespace WindowsCleaner.Core.Elevation;

/// <summary>
/// 提权器调用方（Worker 用它，UI 不直接碰提权）。
/// 流程：写请求文件 → ShellExecute(runas) 拉起 WindowsCleanerElevator → 等结果文件 → 清理。
/// 请求文件里带一次性口令，Elevator 读完立刻删除，所以同一个请求不能重放。
/// </summary>
public static class ElevatorLauncher
{
    /// <summary>
    /// 提权器可执行文件的路径。两种形态：
    /// - 三进程布局：同目录的 WindowsCleanerElevator.exe；
    /// - 单文件发布：就是自己这个 exe（用 --elevator 角色再拉起一次）。
    /// </summary>
    public static string ElevatorPath { get; } = ResolveElevatorPath();

    /// <summary>true 表示靠「自身 exe + --elevator」运行（单文件形态）。</summary>
    public static bool SelfHosted { get; } = Path.GetFileName(ElevatorPath)
        .Equals(Path.GetFileName(Environment.ProcessPath), StringComparison.OrdinalIgnoreCase);

    public static bool Available => File.Exists(ElevatorPath);

    private static string ResolveElevatorPath()
    {
        var over = Environment.GetEnvironmentVariable("WINDOWSCLEANER_ELEVATOR");
        if (!string.IsNullOrWhiteSpace(over) && File.Exists(over)) return Path.GetFullPath(over);

        var sibling = Path.Combine(AppContext.BaseDirectory, "WindowsCleanerElevator.exe");
        if (File.Exists(sibling)) return sibling;

        // 单文件形态：自己就是提权器。
        var self = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(self) && File.Exists(self)) return self;

        return sibling;
    }

    /// <summary>拼提权器的命令行（单文件形态要带 --elevator 角色开关）。</summary>
    public static string BuildArguments(string requestFile) =>
        SelfHosted ? "--elevator \"" + requestFile + "\"" : "\"" + requestFile + "\"";

    public static async Task<ElevatorResult> RunAsync(ElevatorRequest request, CancellationToken ct = default, int timeoutMs = 150_000)
    {
        if (!Available)
        {
            return ElevatorResult.Fail(request.RequestId, request.Op,
                "找不到提权器 WindowsCleanerElevator.exe（应该和 Worker 放在同一个目录里）：" + ElevatorPath);
        }

        AppPaths.EnsureAll();
        request.Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        var requestFile = Path.Combine(AppPaths.ElevDir, "req-" + request.RequestId + ".json");
        var resultFile = Path.Combine(AppPaths.ElevDir, "res-" + request.RequestId + ".json");

        try
        {
            JsonUtil.WriteAtomic(requestFile, request);
            ActivityLog.Audit("elevation", $"准备提权执行 {request.Op}（{ElevatorOps.Describe(request.Op)}）");

            Process? process;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = ElevatorPath,
                    Arguments = BuildArguments(requestFile),
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                if (!Token.IsElevated) psi.Verb = "runas";
                process = Process.Start(psi);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return ElevatorResult.Fail(request.RequestId, request.Op, "你取消了管理员授权（UAC），这次操作没有执行。");
            }
            catch (Exception ex)
            {
                return ElevatorResult.Fail(request.RequestId, request.Op, "拉起提权器失败：" + ex.Message);
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(resultFile))
                {
                    await Task.Delay(80, ct).ConfigureAwait(false);
                    var result = JsonUtil.ReadFile<ElevatorResult>(resultFile);
                    SafeDelete(resultFile);
                    if (result is null)
                        return ElevatorResult.Fail(request.RequestId, request.Op, "提权器写回的结果文件读不出来");
                    return result;
                }
                if (process is { HasExited: true } && !File.Exists(resultFile))
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    if (!File.Exists(resultFile))
                    {
                        return ElevatorResult.Fail(request.RequestId, request.Op,
                            $"提权器退出了（退出码 {SafeExitCode(process)}），但没有写回结果。请看日志：{ActivityLog.CurrentFile}");
                    }
                }
                await Task.Delay(150, ct).ConfigureAwait(false);
            }

            return ElevatorResult.Fail(request.RequestId, request.Op, "等提权器结果超时（" + timeoutMs / 1000 + " 秒）");
        }
        finally
        {
            SafeDelete(requestFile);
        }
    }

    private static int SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception)
        {
            // 删不掉就留着，不影响结果。
        }
    }

    /// <summary>便捷封装：给一大票参数调一个操作。</summary>
    public static Task<ElevatorResult> RunAsync(string op, Dictionary<string, string> args, string note = "", CancellationToken ct = default)
    {
        var request = new ElevatorRequest { Op = op, Args = args, Note = note };
        return RunAsync(request, ct);
    }
}
