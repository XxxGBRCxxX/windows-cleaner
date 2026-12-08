using System.Text;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Logging;

namespace WindowsCleaner.Worker.State;

/// <summary>
/// 跨进程持久化的应用状态。三个用途：
/// 1）任务书 3.6 的受控重置解锁条件需要「曾经检测到驱动残留」「清理过且重启后仍在」这些历史事实；
/// 2）卸载/熔断流程需要「重启后复查」的待办；
/// 3）UI 需要记住上一次看到哪份复活链报告。
/// 一律落 %LOCALAPPDATA%\WindowsCleaner\state\appstate.json。
/// </summary>
public sealed class AppState
{
    public DateTimeOffset? LastScanAt { get; set; }

    public string? LastScanId { get; set; }

    public bool DriverResidueSeen { get; set; }

    public DateTimeOffset? DriverResidueAt { get; set; }

    public bool CleanupAttempted { get; set; }

    public DateTimeOffset? CleanupAttemptedAt { get; set; }

    /// <summary>「清理过 + 重启后仍然存在」这一条最硬：只有真的重启复查过才能置位。</summary>
    public bool ResidueAfterReboot { get; set; }

    public DateTimeOffset? ResidueAfterRebootAt { get; set; }

    public bool RevivalReportViewed { get; set; }

    public DateTimeOffset? RevivalReportViewedAt { get; set; }

    public string? LastRevivalTarget { get; set; }

    public string? LastUninstallSessionId { get; set; }

    /// <summary>重启后要复查的待办（卸载会话 / 复活链目标）。</summary>
    public List<PendingRecheck> PendingRechecks { get; set; } = new();

    /// <summary>最近一次「互拉同时关闭」的结果摘要，供 UI 与复活链引用。</summary>
    public string? LastCloseSummary { get; set; }

    public DateTimeOffset? LastCloseAt { get; set; }
}

public sealed class PendingRecheck
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];

    public string Kind { get; set; } = "uninstall";

    public string Title { get; set; } = "";

    public List<string> Paths { get; set; } = new();

    public List<string> ServiceNames { get; set; } = new();

    public List<string> TaskNames { get; set; } = new();

    public List<string> ProcessNames { get; set; } = new();

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>写这条待办时的开机时间，用来判断「是否真的重启过」。</summary>
    public DateTimeOffset BootTimeAtCreation { get; set; }
}

/// <summary>AppState 的读写门面（带进程内锁，写入用原子写）。</summary>
public static class AppStateStore
{
    private static readonly object Lock = new();
    private static AppState? _cached;

    public static AppState Load()
    {
        lock (Lock)
        {
            if (_cached is not null) return _cached;
            _cached = JsonUtil.ReadFile<AppState>(AppPaths.StateFile) ?? new AppState();
            return _cached;
        }
    }

    public static void Save()
    {
        lock (Lock)
        {
            if (_cached is null) return;
            try
            {
                JsonUtil.WriteAtomic(AppPaths.StateFile, _cached);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ActivityLog.Warn("state", "状态落盘失败：" + ex.Message);
            }
        }
    }

    /// <summary>改完自动保存的便捷入口。</summary>
    public static void Update(Action<AppState> mutate)
    {
        var state = Load();
        lock (Lock)
        {
            mutate(state);
        }
        Save();
    }

    private static DateTimeOffset? _bootTime;

    /// <summary>
    /// 本次系统启动的时刻。
    /// 不能用 Environment.TickCount64 反推：那个计数**不包含睡眠/休眠时间**，
    /// 笔记本合盖一晚就少算几小时，于是 HasRebootedSince 会把「没重启」误判成「重启过」，
    /// 「清理过且重启后仍在」这个最硬的解锁条件就被假重启满足了。
    /// 这里优先问 WMI（Win32_OperatingSystem.LastBootUpTime），拿不到才退回 TickCount64。
    /// </summary>
    public static DateTimeOffset CurrentBootTime()
    {
        if (_bootTime is { } cached) return cached;

        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT LastBootUpTime FROM Win32_OperatingSystem");
            foreach (var item in searcher.Get())
            {
                using var obj = item;
                var text = obj["LastBootUpTime"]?.ToString() ?? "";
                if (text.Length < 14) continue;

                var dt = System.Management.ManagementDateTimeConverter.ToDateTime(text);
                _bootTime = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Local));
                return _bootTime.Value;
            }
        }
        catch (Exception)
        {
            // WMI 不可用就退回下面的估算
        }

        _bootTime = DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
        return _bootTime.Value;
    }

    /// <summary>系统是否在我们写下待办之后重启过（机器活着超过 15 分钟也算重启过）。</summary>
    public static bool HasRebootedSince(PendingRecheck recheck) =>
        CurrentBootTime() > recheck.BootTimeAtCreation.AddSeconds(30);
}
