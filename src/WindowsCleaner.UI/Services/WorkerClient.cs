using System.Diagnostics;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Logging;
using System.IO;

namespace WindowsCleaner.UI.Services;

/// <summary>
/// UI 侧与 Worker 的唯一通道。所有调用都走命名管道（带 HMAC 完整性校验），
/// UI 自己不读注册表、不扫任务、不开进程。
/// </summary>
public static class WorkerClient
{
    private static readonly SemaphoreSlim StartLock = new(1, 1);
    private static bool _helloOk;

    public static string Version { get; private set; } = "";

    public static bool WorkerElevated { get; private set; }

    public static bool CommandLineAvailable { get; private set; } = true;

    public static string HelloDetail { get; private set; } = "";

    public static string PipeName => PipeNames.WorkerPipe;

    /// <summary>确保 Worker 在跑：先连，连不上就拉起 WindowsCleanerWorker.exe。</summary>
    public static async Task<bool> EnsureStartedAsync()
    {
        await StartLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await PipeClient.IsAliveAsync(PipeName).ConfigureAwait(false))
            {
                await RefreshHelloAsync().ConfigureAwait(false);
                return true;
            }

            // 三进程布局有独立的 WindowsCleanerWorker.exe 就用它；
            // 单文件发布只有自己一个文件，就用「本 exe + --worker」再拉起自己。
            var (exe, arguments) = ResolveWorkerLaunch();
            if (!File.Exists(exe))
            {
                HelloDetail = "找不到后台程序（既没有 WindowsCleanerWorker.exe，也定位不到自身 exe）：" + exe;
                ActivityLog.Error("ui", HelloDetail);
                return false;
            }

            try
            {
                // using：Process 对象持有进程句柄，不释放的话每次重拉 Worker 都泄漏一个
                using var workerProcess = Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory,
                });
                ActivityLog.Info("ui", "已拉起后台：" + exe + " " + arguments);
            }
            catch (Exception ex)
            {
                HelloDetail = "拉起 Worker 失败：" + ex.Message;
                ActivityLog.Error("ui", HelloDetail);
                return false;
            }

            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(150).ConfigureAwait(false);
                if (await PipeClient.IsAliveAsync(PipeName, 300).ConfigureAwait(false))
                {
                    await RefreshHelloAsync().ConfigureAwait(false);
                    return true;
                }
            }

            HelloDetail = "Worker 起来了但连不上（可能被安全软件拦了命名管道）";
            return false;
        }
        finally
        {
            StartLock.Release();
        }
    }

    public static async Task RefreshHelloAsync()
    {
        var response = await CallAsync(WorkerMethods.Hello, null, 5000).ConfigureAwait(false);
        if (response is null || !response.Ok) return;
        var payload = response.ReadPayload<HelloPayload>();
        if (payload is null) return;
        Version = payload.Version;
        WorkerElevated = payload.Elevated;
        CommandLineAvailable = payload.CommandLineAvailable;
        HelloDetail = payload.PostReboot;
        _helloOk = true;
    }

    public static Task<PipeResponse?> CallAsync(string method, object? payload = null, int timeoutMs = 120_000, CancellationToken ct = default) =>
        PipeClient.CallAsync(PipeName, method, payload, timeoutMs, ct);

    /// <summary>带自动重连的调用：第一次连不上就拉一次 Worker 再试。</summary>
    public static async Task<PipeResponse?> CallWithRetryAsync(string method, object? payload = null, int timeoutMs = 120_000, CancellationToken ct = default)
    {
        var response = await CallAsync(method, payload, timeoutMs, ct).ConfigureAwait(false);
        if (response is null || response.ErrorCode == "worker_unreachable")
        {
            ActivityLog.Warn("ui", "Worker 连不上，尝试重新拉起");
            if (await EnsureStartedAsync().ConfigureAwait(false))
            {
                response = await CallAsync(method, payload, timeoutMs, ct).ConfigureAwait(false);
            }
        }

        if (response is null)
            return PipeResponse.Fail("", "Worker 没有回应", "no_response");

        if (!response.Ok)
            ActivityLog.Warn("ui", method + " 失败：" + response.Error);

        return response;
    }

    public static async Task<T?> CallTypedAsync<T>(string method, object? payload = null, int timeoutMs = 120_000, CancellationToken ct = default)
        where T : class
    {
        var response = await CallWithRetryAsync(method, payload, timeoutMs, ct).ConfigureAwait(false);
        return response?.ReadPayload<T>();
    }

    /// <summary>让后台退出（换权限前必须先退掉旧后台，否则会留下一个权限不对的常驻进程）。</summary>
    public static async Task ShutdownWorkerAsync(int waitMs = 5000)
    {
        try
        {
            await CallAsync(WorkerMethods.Shutdown, null, 2500).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 连不上就当作已经退了。
        }

        var waited = 0;
        while (waited < waitMs)
        {
            await Task.Delay(120).ConfigureAwait(false);
            waited += 120;
            if (!await PipeClient.IsAliveAsync(PipeName, 200).ConfigureAwait(false)) return;
        }
        ActivityLog.Warn("ui", "后台在 " + waitMs + " 毫秒内没有退出");
    }

    /// <summary>重启后台（用于「界面已是管理员但后台不是」）。</summary>
    public static async Task<bool> RestartWorkerAsync()
    {
        await ShutdownWorkerAsync().ConfigureAwait(false);
        Version = "";
        return await EnsureStartedAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 决定怎么拉起后台：优先同目录的独立 exe（开发时的三进程布局），
    /// 否则用自身 exe 加 --worker（单文件发布形态）。
    /// </summary>
    private static (string FileName, string Arguments) ResolveWorkerLaunch()
    {
        var sibling = Path.Combine(AppContext.BaseDirectory, "WindowsCleanerWorker.exe");
        var args = "--pipe \"" + PipeName + "\"";
        if (File.Exists(sibling)) return (sibling, args);

        var self = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(self) && File.Exists(self))
        {
            return (self, Core.Hosting.RoleSelector.WorkerSwitch + " " + args);
        }
        return (sibling, args);
    }

    private sealed class HelloPayload    {
        public string Version { get; set; } = "";

        public bool Elevated { get; set; }

        public string User { get; set; } = "";

        public int WorkerPid { get; set; }

        public string PostReboot { get; set; } = "";

        public bool CommandLineAvailable { get; set; } = true;

        public string LastScan { get; set; } = "";
    }
}
