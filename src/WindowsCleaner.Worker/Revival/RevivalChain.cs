using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Worker.Scan;

namespace WindowsCleaner.Worker.Revival;

/// <summary>复活链检查要盯的目标：路径、服务名、任务名、进程名、签名者、关键词。</summary>
public sealed class RevivalContext
{
    public string Target { get; set; } = "";

    public List<string> Paths { get; set; } = new();

    public List<string> ServiceNames { get; set; } = new();

    public List<string> TaskNames { get; set; } = new();

    public List<string> ProcessNames { get; set; } = new();

    public List<string> Keywords { get; set; } = new();

    /// <summary>只看这几类（默认按任务书顺序：任务 → 服务 → 启动项 → WMI → 进程）。</summary>
    public TraceCategory[] Categories { get; set; } =
    {
        TraceCategory.ScheduledTask, TraceCategory.Service, TraceCategory.Driver,
        TraceCategory.RunKey, TraceCategory.StartupFolder, TraceCategory.WmiSubscription,
        TraceCategory.ResidualRegistry, TraceCategory.ResidualFile,
    };

    public bool IsEmpty => Paths.Count == 0 && ServiceNames.Count == 0 && TaskNames.Count == 0
                           && ProcessNames.Count == 0 && Keywords.Count == 0;
}

/// <summary>一条复活链发现，带「删了安不安全」和「不删会怎样」。</summary>
public sealed class RevivalFinding
{
    public TraceItem Item { get; set; } = new();

    public bool SafeToDelete { get; set; }

    /// <summary>为什么（不）安全。</summary>
    public string SafetyReason { get; set; } = "";

    /// <summary>不处理的后果——这一句是给用户做决定用的，必须具体。</summary>
    public string IfNotDeleted { get; set; } = "";

    /// <summary>这一条其实已经是死链（指向的东西没了），删掉只是清理记录。</summary>
    public bool IsDangling { get; set; }
}

public sealed class RevivalReport
{
    public string Target { get; set; } = "";

    public DateTimeOffset GeneratedAt { get; set; } = DateTimeOffset.Now;

    public List<RevivalFinding> Findings { get; set; } = new();

    public List<string> Probes { get; set; } = new();

    public List<string> RevivedProcesses { get; set; } = new();

    public string Summary { get; set; } = "";

    public string ToMarkdown()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# 复活链检查报告");
        sb.AppendLine();
        sb.AppendLine("- 目标：" + (Target.Length == 0 ? "（未指定）" : Target));
        sb.AppendLine("- 生成时间：" + GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("- 结论：" + Summary);
        sb.AppendLine();
        if (RevivedProcesses.Count > 0)
        {
            sb.AppendLine("## 又被拉起来的进程");
            foreach (var p in RevivedProcesses) sb.AppendLine("- " + p);
            sb.AppendLine();
        }
        sb.AppendLine("## 逐条结论");
        var order = new[] { TraceCategory.ScheduledTask, TraceCategory.Service, TraceCategory.Driver, TraceCategory.RunKey, TraceCategory.StartupFolder, TraceCategory.WmiSubscription };
        var sorted = Findings
            .OrderBy(f => Array.IndexOf(order, f.Item.Category) is var i && i >= 0 ? i : 99)
            .ThenByDescending(f => f.Item.Risk)
            .ToList();
        foreach (var finding in sorted)
        {
            sb.AppendLine();
            sb.AppendLine($"### [{finding.Item.CategoryText}] {finding.Item.DisplayName}");
            sb.AppendLine("- 位置：" + (finding.Item.SourceKey ?? "（未知）"));
            if (!string.IsNullOrEmpty(finding.Item.ExecutablePath)) sb.AppendLine("- 执行体：" + finding.Item.ExecutablePath);
            sb.AppendLine("- 风险：" + finding.Item.RiskText);
            sb.AppendLine("- 删除是否安全：" + (finding.SafeToDelete ? "安全" : "不安全") + "——" + finding.SafetyReason);
            sb.AppendLine("- 不删会怎样：" + finding.IfNotDeleted);
            if (finding.Item.RiskReasons.Count > 0) sb.AppendLine("- 判定理由：" + string.Join("；", finding.Item.RiskReasons));
        }
        return sb.ToString();
    }
}

/// <summary>
/// 复活链检查（任务书 3.5）。卸载或关闭之后，针对「刚处理过的目标」再扫一遍，
/// 回答一个具体问题：**还有什么会把它拉回来**。
/// 每一条都必须写清「删除是否安全」和「不删会发生什么」，不许只丢一张列表。
/// </summary>
public static class RevivalChain
{
    public static async Task<RevivalReport> ScanAsync(RevivalContext context, CancellationToken ct)
    {
        var report = new RevivalReport { Target = context.Target };

        var probes = new List<IScanProbe>
        {
            new ScheduledTaskScan(),
            new ServiceScan(),
            new RegistryRunScan(),
            new StartupFolderScan(),
            new WmiSubscriptionScan(),
        };

        var ctx = new ScanContext(deep: true, elevated: WindowsCleaner.Core.Win32.Token.IsElevated) { Token = ct };
        var all = new List<TraceItem>();
        foreach (var probe in probes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await probe.RunAsync(ctx, ct).ConfigureAwait(false);
                report.Probes.Add($"{result.Name}：{result.StateText}（{result.Items.Count} 条）");
                all.AddRange(result.Items);
            }
            catch (Exception ex)
            {
                report.Probes.Add(probe.Name + "：失败（" + ex.Message + "）");
            }
        }

        foreach (var item in all)
        {
            if (!context.Categories.Contains(item.Category)) continue;
            if (!Matches(item, context)) continue;
            report.Findings.Add(Annotate(item, context));
        }

        // 互拉：检查目标进程名是否又在跑。
        try
        {
            var snapshot = Core.Wmi.ProcessCatalog.Snapshot(allowCache: false);
            foreach (var name in context.ProcessNames.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (name.Length == 0) continue;
                foreach (var proc in snapshot.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    report.RevivedProcesses.Add($"{proc.Name}（PID {proc.Pid}）{(string.IsNullOrEmpty(proc.Path) ? "" : "：" + proc.Path)}");
                }
            }
        }
        catch (Exception ex)
        {
            report.Probes.Add("进程复查：失败（" + ex.Message + "）");
        }

        report.Summary = BuildSummary(report);
        return report;
    }

    private static bool Matches(TraceItem item, RevivalContext context)
    {
        if (context.TaskNames.Any(t => (item.SourceKey ?? "").Contains(t, StringComparison.OrdinalIgnoreCase))) return true;
        if (context.ServiceNames.Any(s =>
                string.Equals(item.Evidence.GetValueOrDefault("服务名"), s, StringComparison.OrdinalIgnoreCase))) return true;
        if (context.Paths.Any(p => PathHits(item, p))) return true;
        if (context.Keywords.Any(k =>
                (item.CommandLine ?? "").Contains(k, StringComparison.OrdinalIgnoreCase) ||
                (item.DisplayName ?? "").Contains(k, StringComparison.OrdinalIgnoreCase))) return true;
        if (context.ProcessNames.Any(n =>
                (item.ExecutablePath ?? "").EndsWith("\\" + n, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    private static bool PathHits(TraceItem item, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var target = path.TrimEnd('\\');
        if (!string.IsNullOrEmpty(item.ExecutablePath))
        {
            if (item.ExecutablePath.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(item.ExecutablePath, target, StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (!string.IsNullOrEmpty(item.CommandLine) &&
            item.CommandLine.Contains(target, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static RevivalFinding Annotate(TraceItem item, RevivalContext context)
    {
        var finding = new RevivalFinding { Item = item };

        var dangling = item.Evidence.GetValueOrDefault("可执行文件") == "不存在"
                       || item.Evidence.GetValueOrDefault("目标") == "不存在或无法解析"
                       || item.Evidence.GetValueOrDefault("二进制文件", "").StartsWith("不存在", StringComparison.Ordinal)
                       || item.Evidence.GetValueOrDefault("安装目录", "").EndsWith("（不存在）", StringComparison.Ordinal);
        finding.IsDangling = dangling;

        var protectedByWhitelist =
            (item.Category == TraceCategory.Service && CriticalWhiteList.IsCriticalService(item.Evidence.GetValueOrDefault("服务名")))
            || CriticalWhiteList.IsMicrosoftTaskPath(item.Evidence.GetValueOrDefault("任务全名"))
            || CriticalWhiteList.IsMicrosoftOwnedPath(item.ExecutablePath)
            || CriticalWhiteList.IsMicrosoftSigner(item.Signature);

        finding.SafeToDelete = !protectedByWhitelist && item.Removal is not null;
        finding.SafetyReason = protectedByWhitelist
            ? "命中系统白名单（系统组件或微软签名），删掉可能影响系统本身"
            : item.Removal is null
                ? "这一类没有安全的删除路径（只报告）"
                : dangling
                    ? "它指向的东西已经不存在了，删掉这条只是清理死记录"
                    : "不属于系统组件，删除前会做备份（注册表导出 / 任务 XML / 目录改名）";

        finding.IfNotDeleted = item.Category switch
        {
            TraceCategory.ScheduledTask =>
                "系统会在它的触发器条件（登录、定时、空闲、事件）满足时再次启动这个程序" + (finding.IsDangling ? "——但目标文件已经没了，所以实际只会报错" : ""),
            TraceCategory.Service =>
                "服务一旦启动就会加载这个二进制（自动启动的服务几乎立刻复活）",
            TraceCategory.Driver =>
                "驱动会被内核在启动或设备加载时装载，卸载顺序错了可能导致启动失败",
            TraceCategory.RunKey =>
                "下次登录时这条启动项还会把它拉起来",
            TraceCategory.StartupFolder =>
                "下次登录时启动文件夹里的东西还会被执行",
            TraceCategory.WmiSubscription =>
                "绑定的事件一旦发生，系统会按消费者定义执行命令",
            _ => "它仍会按自己的机制把目标拉回来",
        };

        return finding;
    }

    private static string BuildSummary(RevivalReport report)
    {
        if (report.Findings.Count == 0 && report.RevivedProcesses.Count == 0)
            return "没有找到与目标相关的持久化项，也没有发现同名的进程在跑。可以认为这一轮清理是干净的（重启后建议再查一次）。";

        var safe = report.Findings.Count(f => f.SafeToDelete);
        var unsafeCount = report.Findings.Count(f => !f.SafeToDelete);
        var dangling = report.Findings.Count(f => f.IsDangling);
        var parts = new List<string>
        {
            $"找到 {report.Findings.Count} 条与目标相关的持久化项（可安全清理 {safe} 条，不建议动 {unsafeCount} 条，死链 {dangling} 条）",
        };
        if (report.RevivedProcesses.Count > 0)
            parts.Add($"另外有 {report.RevivedProcesses.Count} 个同名进程正在运行——说明它已经被拉起来了");
        if (unsafeCount > 0)
            parts.Add("标为「不建议动」的是系统组件或微软签名对象，本工具只报告");
        return string.Join("；", parts) + "。";
    }
}
