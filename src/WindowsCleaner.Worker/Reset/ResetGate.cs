using System.Text;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Worker.State;

namespace WindowsCleaner.Worker.Reset;

/// <summary>未解锁的一条原因，带「怎么才能满足」。</summary>
public sealed class ResetBlockerInfo
{
    public ResetBlocker Code { get; set; }

    public string Title { get; set; } = "";

    public string HowTo { get; set; } = "";
}

/// <summary>受控重置的解锁判定结果（任务书 3.6.1）。</summary>
public sealed class ResetReadiness
{
    public bool IsUnlocked { get; set; }

    public List<ResetBlockerInfo> Blockers { get; set; } = new();

    public List<string> Satisfied { get; set; } = new();

    public bool DriverResidueDetected { get; set; }

    public bool CleanupAttempted { get; set; }

    public bool ResidueAfterReboot { get; set; }

    public bool RevivalReportViewed { get; set; }

    public DateTimeOffset? LastScanAt { get; set; }

    public string ExplainText
    {
        get
        {
            if (IsUnlocked) return "三个解锁条件都已满足，可以生成备份清单并进入重置入口。";
            var sb = new StringBuilder("还不能进入受控重置：\r\n");
            foreach (var blocker in Blockers) sb.AppendLine("· " + blocker.Title + " —— " + blocker.HowTo);
            return sb.ToString().TrimEnd();
        }
    }
}

/// <summary>
/// 受控重置的闸门。三个条件必须**同时**满足：
/// 1）检测到驱动级残留；
/// 2）常规清理做过，而且重启后残留仍在；
/// 3）用户至少完整看过一次复活链报告。
/// 少一条都不解锁，并且要说清楚缺哪条、怎么补。
/// </summary>
public static class ResetGate
{
    public static ResetReadiness Evaluate(AppState? state = null, ScanReport? lastReport = null)
    {
        state ??= AppStateStore.Load();
        var readiness = new ResetReadiness
        {
            DriverResidueDetected = state.DriverResidueSeen,
            CleanupAttempted = state.CleanupAttempted,
            ResidueAfterReboot = state.ResidueAfterReboot,
            RevivalReportViewed = state.RevivalReportViewed,
            LastScanAt = state.LastScanAt,
        };

        // 现场再确认一次：如果上一次扫描报告里已经没有驱动残留，就不能只凭历史标记解锁。
        if (lastReport is not null)
        {
            var driverResidue = lastReport.Items.Any(IsDriverResidue);
            if (!driverResidue && state.DriverResidueSeen)
            {
                readiness.Blockers.Add(new ResetBlockerInfo
                {
                    Code = ResetBlocker.NoDriverResidue,
                    Title = "最近一次扫描没有再发现驱动级残留",
                    HowTo = "如果残留确实已经清干净了，就不需要重置。再扫一次确认，或重启后复查。",
                });
            }
        }

        if (!readiness.DriverResidueDetected)
        {
            readiness.Blockers.Add(new ResetBlockerInfo
            {
                Code = ResetBlocker.NoDriverResidue,
                Title = "还没有检测到驱动级残留",
                HowTo = "先做一次深度扫描。只有「驱动服务存在但二进制缺失」或「驱动导致系统日志持续报错」才算。",
            });
        }

        if (!readiness.CleanupAttempted)
        {
            readiness.Blockers.Add(new ResetBlockerInfo
            {
                Code = ResetBlocker.CleanupNotAttempted,
                Title = "还没有用常规手段清理过",
                HowTo = "先在「卸载引导」里把服务/驱动熔断流程走完。重置是最后手段，不该当第一选择。",
            });
        }

        if (!readiness.ResidueAfterReboot)
        {
            readiness.Blockers.Add(new ResetBlockerInfo
            {
                Code = ResetBlocker.ResidueStillPresentAfterReboot,
                Title = "还没有「清理后重启仍然复发」的记录",
                HowTo = "清理完重启一次，重启后打开本工具做一次复查。复发记录是解锁条件里最硬的一条。",
            });
        }

        if (!readiness.RevivalReportViewed)
        {
            readiness.Blockers.Add(new ResetBlockerInfo
            {
                Code = ResetBlocker.RevivalReportNotViewed,
                Title = "还没有完整看过一次复活链报告",
                HowTo = "到「复活链检查」跑一次并逐条看完。不看清「什么东西会把它拉回来」，重置之后还会复发。",
            });
        }

        if (readiness.DriverResidueDetected) readiness.Satisfied.Add("检测到驱动级残留");
        if (readiness.CleanupAttempted) readiness.Satisfied.Add("已尝试常规清理");
        if (readiness.ResidueAfterReboot) readiness.Satisfied.Add("清理后重启仍然复发");
        if (readiness.RevivalReportViewed) readiness.Satisfied.Add("已查看复活链报告");

        readiness.IsUnlocked = readiness.Blockers.Count == 0;
        return readiness;
    }

    /// <summary>扫描结束后调用：把「检测到驱动残留」这条事实记进状态。</summary>
    public static void NoteScan(ScanReport report)
    {
        var residue = report.Items.Any(IsDriverResidue);
        AppStateStore.Update(state =>
        {
            state.LastScanAt = DateTimeOffset.Now;
            state.LastScanId = report.Id;
            if (!residue) return;
            state.DriverResidueSeen = true;
            state.DriverResidueAt ??= DateTimeOffset.Now;

            // 清理过之后又扫到了 → 这就是「重启后仍然存在」的硬证据。
            if (state.CleanupAttempted && state.CleanupAttemptedAt is { } cleanedAt &&
                DateTimeOffset.Now - cleanedAt > TimeSpan.FromMinutes(2))
            {
                state.ResidueAfterReboot = true;
                state.ResidueAfterRebootAt ??= DateTimeOffset.Now;
            }
        });
    }

    /// <summary>驱动级残留的判定：孤儿驱动服务、异常路径驱动、boot/system 级且文件不在。任务书 3.6.1。</summary>
    public static bool IsDriverResidue(TraceItem item)
    {
        if (item.Category != TraceCategory.Driver) return false;
        var missing = item.Evidence.GetValueOrDefault("二进制文件", "").StartsWith("不存在", StringComparison.Ordinal);
        var suspicious = item.RiskReasons.Any(r => r.Contains("不在 System32", StringComparison.Ordinal));
        return missing || suspicious || item.Risk >= RiskLevel.High;
    }
}
