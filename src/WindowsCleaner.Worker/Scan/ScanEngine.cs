using System.Diagnostics;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Win32;

namespace WindowsCleaner.Worker.Scan;

/// <summary>
/// 扫描总调度。快扫 = 启动项 + 启动文件夹 + 计划任务 + 服务（只查可疑路径的签名）；
/// 深扫 = 全部探测器 + WMI 订阅 + 浏览器通知 + 互拉关系分析。
/// 报告一律落盘（scans 目录），UI 重启后还能看到上一次的结论。
/// </summary>
public static class ScanEngine
{
    private static ScanReport? _last;

    public static ScanReport? Last => _last;

    public static async Task<ScanReport> RunAsync(string kind, CancellationToken ct)
    {
        var deep = !string.Equals(kind, "quick", StringComparison.OrdinalIgnoreCase);
        var sw = Stopwatch.StartNew();
        var ctx = new ScanContext(deep, Token.IsElevated) { Token = ct };
        var report = new ScanReport
        {
            Id = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + (deep ? "deep" : "quick"),
            Kind = deep ? "deep" : "quick",
            Elevated = Token.IsElevated,
            UserName = Token.UserName,
            MachineName = Environment.MachineName,
            OsVersion = Environment.OSVersion.VersionString,
        };

        var probes = new List<IScanProbe>
        {
            new RegistryRunScan(),
            new StartupFolderScan(),
            new ScheduledTaskScan(),
            new ServiceScan(),
            new UninstallCatalogScan(),
        };
        if (deep)
        {
            probes.Add(new WmiSubscriptionScan());
            probes.Add(new BrowserNotificationScan());
        }

        foreach (var probe in probes)
        {
            ct.ThrowIfCancellationRequested();
            var probeSw = Stopwatch.StartNew();
            try
            {
                var result = await probe.RunAsync(ctx, ct).ConfigureAwait(false);
                report.Probes.Add(new ProbeStatus
                {
                    Name = result.Name,
                    State = result.State,
                    Detail = result.Detail,
                    RequiresElevation = result.RequiresElevation,
                    ItemCount = result.Items.Count,
                    ElapsedMs = result.ElapsedMs,
                });
                report.Items.AddRange(result.Items);
                ActivityLog.Info("scan", $"{result.Name}：{result.State}，{result.Items.Count} 条，{result.ElapsedMs} 毫秒，{result.Detail}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                report.Probes.Add(new ProbeStatus
                {
                    Name = probe.Name,
                    State = ProbeState.Failed,
                    Detail = ex.Message,
                    ElapsedMs = probeSw.ElapsedMilliseconds,
                });
                ActivityLog.Error("scan", probe.Name + " 探测器崩了：" + ex);
            }
        }

        // 互拉关系分析（深扫才做：它要读命令行与签名，成本不低）。
        if (deep)
        {
            var relSw = Stopwatch.StartNew();
            try
            {
                report.Relations = await Analyze.RelationAnalyzer.AnalyzeAsync(ctx, staticOnly: true, ct).ConfigureAwait(false);
                report.Probes.Add(new ProbeStatus
                {
                    Name = "互拉关系（静态）",
                    State = ProbeState.Ok,
                    Detail = report.Relations.Count == 0 ? "没有发现可疑的互拉结构" : "发现 " + report.Relations.Count + " 组",
                    ItemCount = report.Relations.Count,
                    ElapsedMs = relSw.ElapsedMilliseconds,
                });
            }
            catch (Exception ex)
            {
                report.Probes.Add(new ProbeStatus
                {
                    Name = "互拉关系（静态）",
                    State = ProbeState.Failed,
                    Detail = ex.Message,
                    ElapsedMs = relSw.ElapsedMilliseconds,
                });
            }
        }

        // 高风险项排前面，UI 不用再排一次。
        report.Items.Sort((a, b) =>
        {
            var byRisk = b.Risk.CompareTo(a.Risk);
            return byRisk != 0 ? byRisk : string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCulture);
        });

        sw.Stop();
        report.DurationMs = sw.ElapsedMilliseconds;
        _last = report;

        try
        {
            var path = Path.Combine(AppPaths.ScansDir, "scan-" + report.Id + ".json");
            JsonUtil.WriteAtomic(path, report);
            ActivityLog.Info("scan", $"报告已保存：{path}（{report.SummaryText}）");
        }
        catch (Exception ex)
        {
            ActivityLog.Warn("scan", "报告落盘失败：" + ex.Message);
        }

        return report;
    }
}
