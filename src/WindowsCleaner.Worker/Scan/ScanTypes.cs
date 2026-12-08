using System.Security.Cryptography;
using System.Text;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Signature;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Wmi;

namespace WindowsCleaner.Worker.Scan;

/// <summary>一个探测器的执行结果。探测「没查全」必须如实说，不允许静默空表。</summary>
public sealed class ProbeResult
{
    public string Name { get; init; } = "";

    public ProbeState State { get; init; } = ProbeState.Ok;

    public string Detail { get; init; } = "";

    public List<TraceItem> Items { get; init; } = new();

    public long ElapsedMs { get; init; }

    public bool RequiresElevation { get; init; }

    public string StateText => State switch
    {
        ProbeState.Ok => "完成",
        ProbeState.Partial => "部分完成",
        ProbeState.Skipped => "未执行",
        ProbeState.Failed => "失败",
        ProbeState.NeedsElevation => "需要管理员",
        _ => State.ToString(),
    };

    public static ProbeResult Ok(string name, List<TraceItem> items, long elapsed) =>
        new() { Name = name, Items = items, ElapsedMs = elapsed, Detail = items.Count == 0 ? "没有发现" : "发现 " + items.Count + " 条" };

    public static ProbeResult Failed(string name, string detail, long elapsed) =>
        new() { Name = name, State = ProbeState.Failed, Detail = detail, ElapsedMs = elapsed };

    public static ProbeResult NeedsElevation(string name, string detail, long elapsed) =>
        new() { Name = name, State = ProbeState.NeedsElevation, Detail = detail, ElapsedMs = elapsed, RequiresElevation = true };

    public static ProbeResult Partial(string name, List<TraceItem> items, string detail, long elapsed) =>
        new() { Name = name, State = ProbeState.Partial, Items = items, Detail = detail, ElapsedMs = elapsed };
}

/// <summary>一个探测器。快扫与深扫的差别由 <c>ScanContext.Deep</c> 决定，而不是拆成两套代码。</summary>
public interface IScanProbe
{
    string Name { get; }

    Task<ProbeResult> RunAsync(ScanContext ctx, CancellationToken ct);
}

/// <summary>所有探测器共用的上下文：签名缓存、进程快照、风险判定、ID 生成。</summary>
public sealed class ScanContext
{
    private readonly Dictionary<string, SignatureInfo> _signatures = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sigLock = new();

    public ScanContext(bool deep, bool elevated)
    {
        Deep = deep;
        Elevated = elevated;
    }

    public bool Deep { get; }

    public bool Elevated { get; }

    public CancellationToken Token { get; set; } = CancellationToken.None;

    /// <summary>带缓存的签名查询（深扫时并行调用很多次，缓存是必需的）。</summary>
    public SignatureInfo Signature(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new SignatureInfo { Status = SignatureStatus.Unknown, HResult = -3 };

        lock (_sigLock)
        {
            if (_signatures.TryGetValue(path, out var cached)) return cached;
        }

        var result = SignatureChecker.Check(path);
        lock (_sigLock)
        {
            _signatures[path] = result;
        }
        return result;
    }

    public ProcInfo? Process(int pid) => ProcessCatalog.Find(pid);

    public TraceItem Item(TraceCategory category, string displayName, string sourceKey, string? path = null, string? commandLine = null)
    {
        return new TraceItem
        {
            Id = MakeId(category, sourceKey),
            Category = category,
            DisplayName = displayName,
            SourceKey = sourceKey,
            ExecutablePath = path,
            CommandLine = commandLine,
            IsReversible = true,
        };
    }

    /// <summary>统一收口：算风险等级 + 补默认动作。任何探测器都不许自己拍等级。</summary>
    public TraceItem Finalize(TraceItem item, RiskInput input)
    {
        input.Category = item.Category;
        if (string.IsNullOrEmpty(input.Path)) input.Path = item.ExecutablePath;
        input.Signature ??= item.Signature;

        var (level, reasons) = RiskEngine.Evaluate(input);
        item.Risk = level;
        item.RiskReasons = reasons;
        item.Removal ??= DefaultRemoval(item);
        return item;
    }

    public static string MakeId(TraceCategory category, string sourceKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(category + "\u0001" + sourceKey));
        return category.ToString().ToLowerInvariant() + "-" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>默认动作只是「建议」。真正执行时白名单与二次确认还会再拦一遍。</summary>
    public static RemovalAction? DefaultRemoval(TraceItem item)
    {
        var systemTarget = item.SourceKey ?? "";
        return item.Category switch
        {
            TraceCategory.RunKey => new RemovalAction
            {
                Kind = RemovalKind.DeleteRunValue,
                Target = systemTarget,
                RequiresElevation = systemTarget.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase),
                IsReversible = true,
                Description = "删除这条注册表启动项（先导出所在键做 .reg 备份）",
            },
            TraceCategory.StartupFolder => new RemovalAction
            {
                Kind = RemovalKind.DeleteStartupEntry,
                Target = item.ExecutablePath ?? systemTarget,
                RequiresElevation = systemTarget.Contains("公共", StringComparison.Ordinal),
                IsReversible = true,
                Description = "把启动文件夹里的这个快捷方式移到隔离目录（可回退）",
            },
            TraceCategory.ScheduledTask => new RemovalAction
            {
                Kind = RemovalKind.DeleteScheduledTask,
                Target = systemTarget,
                RequiresElevation = true,
                IsReversible = true,
                Description = "先导出任务 XML，再删除计划任务",
            },
            TraceCategory.WmiSubscription => new RemovalAction
            {
                Kind = RemovalKind.DeleteWmiSubscription,
                Target = systemTarget,
                RequiresElevation = true,
                IsReversible = true,
                Description = "删除 WMI 过滤器与消费者的绑定（定义已记入报告，可重建）",
            },
            TraceCategory.Service => new RemovalAction
            {
                Kind = RemovalKind.DeleteService,
                Target = systemTarget,
                RequiresElevation = true,
                IsReversible = true,
                Description = "先停止服务、导出 Services 注册表项，再删除服务",
                Precondition = "必须先确认服务已 STOPPED",
            },
            TraceCategory.Driver => new RemovalAction
            {
                Kind = RemovalKind.DeleteDriver,
                Target = systemTarget,
                RequiresElevation = true,
                IsReversible = false,
                Description = "用 pnputil 卸载驱动包，再处理残留文件",
                Precondition = "驱动必须先停止；boot/system 级驱动要按卸载引导的顺序处理",
            },
            TraceCategory.UninstallEntry => new RemovalAction
            {
                Kind = RemovalKind.RunUninstaller,
                Target = item.CommandLine ?? systemTarget,
                RequiresElevation = false,
                IsReversible = true,
                Description = "调用程序自带的卸载程序",
            },
            TraceCategory.ResidualFile => new RemovalAction
            {
                Kind = RemovalKind.RenameDirectory,
                Target = item.ExecutablePath ?? systemTarget,
                RequiresElevation = false,
                IsReversible = true,
                Description = "改名而不是删除（重启确认正常后再由用户手动删）",
            },
            TraceCategory.ResidualRegistry => new RemovalAction
            {
                Kind = RemovalKind.DeleteRunValue,
                Target = systemTarget,
                RequiresElevation = true,
                IsReversible = true,
                Description = "删除前先导出 .reg 备份",
            },
            _ => null,
        };
    }
}

/// <summary>统一的外部命令跑批：schtasks / sc / reg export 都用它，便于日志里留痕。</summary>
public static class ScanShell
{
    public static string Schtasks => Path.Combine(Environment.SystemDirectory, "schtasks.exe");
    public static string Sc => Path.Combine(Environment.SystemDirectory, "sc.exe");
    public static string Reg => Path.Combine(Environment.SystemDirectory, "reg.exe");
    public static string PnPUtil => Path.Combine(Environment.SystemDirectory, "pnputil.exe");

    public static async Task<(bool Ok, string Output)> RunCheckedAsync(string exe, string args, CancellationToken ct, int timeoutMs = 25_000)
    {
        var result = await Shell.RunAsync(exe, args, timeoutMs, ct).ConfigureAwait(false);
        if (result.TimedOut) return (false, "命令超时（" + exe + " " + args + "）");
        if (result.ExitCode != 0)
            return (false, "命令失败（退出码 " + result.ExitCode + "）：" + result.Combined.Trim());
        return (true, result.StdOut);
    }
}
