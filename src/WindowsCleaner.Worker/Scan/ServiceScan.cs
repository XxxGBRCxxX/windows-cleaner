using System.Diagnostics;
using Microsoft.Win32;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;

namespace WindowsCleaner.Worker.Scan;

/// <summary>
/// 服务与驱动（任务书 3.2.4）。判定三件事：
/// 1）二进制是不是落在 System32 / SysWOW64 之外（服务不该出现在用户可写目录）；
/// 2）孤儿服务：注册了但文件不存在（卸载残留信号）；
/// 3）svchost 托管服务的真身是 Parameters\ServiceDll，ImagePath 只是 svchost.exe。
/// 驱动只标记，不在这里删除——删除顺序错了会启动失败，必须走卸载引导。
/// </summary>
public sealed class ServiceScan : IScanProbe
{
    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";

    public string Name => "服务与驱动";

    public async Task<ProbeResult> RunAsync(ScanContext ctx, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var items = new List<TraceItem>();
        var problems = new List<string>();

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var servicesKey = baseKey.OpenSubKey(ServicesKey);
            if (servicesKey is null)
                return ProbeResult.Failed(Name, "打不开注册表里的服务列表", sw.ElapsedMilliseconds);

            foreach (var name in servicesKey.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var item = BuildItem(ctx, servicesKey, name);
                    if (item is not null) items.Add(item);
                }
                catch (Exception ex)
                {
                    problems.Add(name + " 读取失败：" + ex.Message);
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return ProbeResult.Failed(Name, "没有读取服务注册表的权限", sw.ElapsedMilliseconds);
        }

        // 深扫：把二进制签名补齐（并行 + 缓存）。快扫只查可疑路径，避免几百次 WinVerifyTrust 拖慢启动。
        if (ctx.Deep)
        {
            await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
                (item, _) =>
                {
                    if (!string.IsNullOrEmpty(item.ExecutablePath) && File.Exists(item.ExecutablePath))
                    {
                        item.Signature = ctx.Signature(item.ExecutablePath);
                    }
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
        }

        sw.Stop();
        var detail = $"共 {items.Count} 个服务和驱动";
        if (problems.Count > 0) detail += "；" + problems.Count + " 个读不到";
        return problems.Count > 0
            ? ProbeResult.Partial(Name, items, detail, sw.ElapsedMilliseconds)
            : ProbeResult.Ok(Name, items, sw.ElapsedMilliseconds);
    }

    private static TraceItem? BuildItem(ScanContext ctx, RegistryKey servicesKey, string name)
    {
        using var key = servicesKey.OpenSubKey(name);
        if (key is null) return null;

        var type = key.GetValue("Type") as int? ?? 0;
        var start = key.GetValue("Start") as int? ?? 4;
        var displayName = key.GetValue("DisplayName") as string ?? name;
        var imagePathRaw = key.GetValue("ImagePath") as string;
        var objectName = key.GetValue("ObjectName") as string ?? "";
        var description = key.GetValue("Description") as string ?? "";

        var isDriver = (type & 0x3) != 0;
        var isSharedProcess = (type & 0x20) != 0;

        string? serviceDll = null;
        using (var parameters = key.OpenSubKey("Parameters"))
        {
            serviceDll = parameters?.GetValue("ServiceDll") as string;
        }

        var (exe, args) = CmdLine.Split(imagePathRaw);
        var binary = CmdLine.Normalize(serviceDll) ?? exe ?? CmdLine.Normalize(imagePathRaw);
        if (string.IsNullOrWhiteSpace(binary) && string.IsNullOrWhiteSpace(imagePathRaw)) return null;

        var category = isDriver ? TraceCategory.Driver : TraceCategory.Service;
        var sourceKey = "service|" + name;
        var display = displayName;
        if (display.StartsWith("@", StringComparison.Ordinal)) display = name;

        var item = ctx.Item(category, display, sourceKey, binary, imagePathRaw);
        if (!string.Equals(displayName, name, StringComparison.OrdinalIgnoreCase))
            item.DisplayName = $"{display}（{name}）";

        item.PersistenceChain.Add((isDriver ? "驱动服务 " : "服务 ") + name);
        if (!string.IsNullOrWhiteSpace(imagePathRaw)) item.PersistenceChain.Add("ImagePath：" + imagePathRaw);
        if (!string.IsNullOrWhiteSpace(serviceDll)) item.PersistenceChain.Add("ServiceDll：" + serviceDll);

        item.Evidence["服务名"] = name;
        item.Evidence["显示名"] = displayName;
        item.Evidence["启动类型"] = StartText(start);
        item.Evidence["服务类型"] = TypeText(type);
        if (!string.IsNullOrWhiteSpace(imagePathRaw)) item.Evidence["ImagePath"] = imagePathRaw;
        if (!string.IsNullOrWhiteSpace(serviceDll)) item.Evidence["ServiceDll"] = serviceDll;
        if (!string.IsNullOrWhiteSpace(objectName)) item.Evidence["运行身份"] = objectName;
        if (!string.IsNullOrWhiteSpace(description) && !description.StartsWith("@", StringComparison.Ordinal))
            item.Evidence["描述"] = description.Length > 200 ? description[..200] + "…" : description;

        var exists = binary is not null && File.Exists(binary);
        if (!exists) item.Evidence["二进制文件"] = "不存在（孤儿服务）";

        var suspicious = PathRisk.IsSuspiciousServicePath(binary);
        var quickSignature = suspicious || !exists ? ctx.Signature(binary) : null;
        if (quickSignature is not null) item.Signature = quickSignature;

        var input = new RiskInput
        {
            Path = binary,
            CommandLine = imagePathRaw,
            Signature = item.Signature,
            ServiceBinaryMissing = !exists,
            IsDriver = isDriver,
            BootOrSystemStart = start <= 1,
            TaskHidden = false,
        };

        if (isSharedProcess && string.Equals(Path.GetFileName(binary ?? ""), "svchost.exe", StringComparison.OrdinalIgnoreCase))
        {
            item.Evidence["托管方式"] = "svchost 共享进程";
        }

        if (CriticalWhiteList.IsCriticalService(name))
        {
            item.Removal = null;
            item.Detail = "这是系统关键服务（白名单保护），本工具只报告，不提供停止或删除动作。";
        }
        else if (isDriver)
        {
            item.Removal = new RemovalAction
            {
                Kind = RemovalKind.DeleteDriver,
                Target = name,
                RequiresElevation = true,
                IsReversible = false,
                Description = "先停止驱动、用 pnputil 卸载驱动包，再处理残留文件",
                Precondition = start <= 1 ? "boot/system 级驱动：必须按卸载引导的顺序处理，不能直接删注册表" : "先停止驱动",
            };
            item.Detail = "驱动运行在内核态，删除顺序错了会导致系统无法启动。请走「卸载引导」而不是手工删除。";
        }
        else
        {
            item.Removal = new RemovalAction
            {
                Kind = RemovalKind.DeleteService,
                Target = name,
                RequiresElevation = true,
                IsReversible = true,
                Description = "先停止服务、导出 Services 注册表项，再删除服务",
                Precondition = "必须先确认服务已经 STOPPED",
            };
        }

        if (!exists && item.Detail is null && !CriticalWhiteList.IsCriticalService(name))
            item.Detail = "服务还注册着，但二进制文件已经不在了。这通常意味着「程序被删了、注册项没删」，是卸载残留。";

        return ctx.Finalize(item, input);
    }

    private static string StartText(int start) => start switch
    {
        0 => "0 引导启动（boot）",
        1 => "1 系统启动（system）",
        2 => "2 自动",
        3 => "3 手动",
        4 => "4 已禁用",
        _ => start.ToString(),
    };

    private static string TypeText(int type)
    {
        var parts = new List<string>();
        if ((type & 0x1) != 0) parts.Add("内核驱动");
        if ((type & 0x2) != 0) parts.Add("文件系统驱动");
        if ((type & 0x10) != 0) parts.Add("独立进程");
        if ((type & 0x20) != 0) parts.Add("共享进程");
        if ((type & 0x100) != 0) parts.Add("交互式");
        return parts.Count == 0 ? "0x" + type.ToString("X") : string.Join(" / ", parts);
    }
}
