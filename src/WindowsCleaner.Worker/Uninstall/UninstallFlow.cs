using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Elevation;
using WindowsCleaner.Worker.Scan;
using WindowsCleaner.Worker.State;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Logging;

namespace WindowsCleaner.Worker.Uninstall;

/// <summary>卸载/熔断流程里的一步。</summary>
public sealed class UninstallStep
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    public string Title { get; set; } = "";

    /// <summary>动作种类，决定谁来执行（本地 / 提权器 / 用户自己）。</summary>
    public string Kind { get; set; } = "";

    public StepState State { get; set; } = StepState.Pending;

    public string Detail { get; set; } = "";

    public bool RequiresElevation { get; set; }

    public bool Destructive { get; set; }

    /// <summary>执行前必须让用户勾选确认。</summary>
    public bool NeedsConfirm { get; set; }

    public Dictionary<string, string> Args { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public DateTimeOffset? DoneAt { get; set; }
}

/// <summary>一次卸载会话。必须落盘：重启后还要回来复查。</summary>
public sealed class UninstallSession
{
    public string Id { get; set; } = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];

    public string DisplayName { get; set; } = "";

    public string EntryId { get; set; } = "";

    public string? InstallLocation { get; set; }

    public string? UninstallCommand { get; set; }

    /// <summary>uninstaller（有官方卸载程序） 或 breakglass（没有卸载程序，走服务/驱动熔断）。</summary>
    public string Mode { get; set; } = "uninstaller";

    public List<UninstallStep> Steps { get; set; } = new();

    public List<string> RelatedServices { get; set; } = new();

    public List<string> RelatedDrivers { get; set; } = new();

    public List<string> RelatedTasks { get; set; } = new();

    public List<string> RelatedRunValues { get; set; } = new();

    public string State { get; set; } = "进行中";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    public bool AwaitingRebootRecheck { get; set; }

    public string? LastRecheckSummary { get; set; }

    public UninstallStep? NextStep => Steps.FirstOrDefault(s => s.State is StepState.Pending or StepState.NeedsElevation or StepState.NeedsUser);

    public string ProgressText => $"{Steps.Count(s => s.State == StepState.Done)}/{Steps.Count} 步完成";
}

/// <summary>
/// 卸载引导（任务书 3.4）。
/// 有卸载程序 → 调用它，再扫残留；
/// 没有卸载程序 → **绝不直接删目录**，必须先过服务/驱动熔断，最后用「改名」代替删除。
/// </summary>
public static class UninstallFlow
{
    public static UninstallSession? Load(string sessionId) =>
        JsonUtil.ReadFile<UninstallSession>(AppPaths.SessionFile(sessionId));

    public static void Save(UninstallSession session)
    {
        session.UpdatedAt = DateTimeOffset.Now;
        AppPaths.EnsureAll();
        JsonUtil.WriteAtomic(AppPaths.SessionFile(session.Id), session);
        AppStateStore.Update(s => s.LastUninstallSessionId = session.Id);
    }

    /// <summary>
    /// 按一个 exe 路径反查它属于哪个已安装程序，并直接建会话（进程管理器的「卸载」按钮用）。
    /// 找不到（绿色软件/便携版）返回 null —— 那种情况只能用熔断流程手工清。
    /// </summary>
    public static UninstallSession? CreateForPath(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;

        string full;
        try
        {
            full = Path.GetFullPath(exePath);
        }
        catch (Exception)
        {
            return null;
        }

        var ctx = new ScanContext(deep: false, elevated: false);
        var result = new UninstallCatalogScan().RunAsync(ctx, CancellationToken.None).GetAwaiter().GetResult();

        foreach (var entry in result.Items)
        {
            var location = entry.Evidence.GetValueOrDefault("安装目录");
            if (string.IsNullOrWhiteSpace(location)) continue;
            try
            {
                var root = Path.GetFullPath(location).TrimEnd('\\');
                if (root.Length < 4) continue;
                if (full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    return Create(entry);
            }
            catch (Exception)
            {
                // 路径异常就跳过。
            }
        }

        return null;
    }

    /// <summary>为一个「已安装程序」建一份卸载计划。</summary>
    public static UninstallSession Create(TraceItem entry)
    {
        var location = entry.Evidence.GetValueOrDefault("安装目录");
        var uninstallCommand = entry.Evidence.GetValueOrDefault("静默卸载命令");
        if (string.IsNullOrWhiteSpace(uninstallCommand)) uninstallCommand = entry.Evidence.GetValueOrDefault("卸载命令");
        var hasUninstaller = !string.IsNullOrWhiteSpace(uninstallCommand) && uninstallCommand != "（没有卸载程序）";

        var session = new UninstallSession
        {
            DisplayName = entry.DisplayName,
            EntryId = entry.Id,
            InstallLocation = string.IsNullOrWhiteSpace(location) ? null : location,
            UninstallCommand = uninstallCommand,
            Mode = hasUninstaller ? "uninstaller" : "breakglass",
        };

        if (hasUninstaller)
        {
            session.Steps.Add(new UninstallStep
            {
                Title = "调用程序自带的卸载程序",
                Kind = "run-uninstaller",
                Detail = "会启动它自己的卸载界面，剩下的步骤由你按它自己的提示走完。本工具不会静默卸载。",
                NeedsConfirm = true,
                Args = { ["command"] = uninstallCommand! },
            });
            session.Steps.Add(new UninstallStep
            {
                Title = "卸载后扫残留",
                Kind = "residual-scan",
                Detail = "检查安装目录、服务、计划任务、启动项里还剩下什么。",
            });
        }
        else
        {
            session.Steps.Add(new UninstallStep
            {
                Title = "检查关联服务与驱动",
                Kind = "discover",
                Detail = "先找出这个目录下注册的服务和驱动——有服务还挂着的时候删目录是没用的。",
            });
            session.Steps.Add(new UninstallStep
            {
                Title = "停止关联服务",
                Kind = "stop-services",
                Detail = "先 sc stop，确认 STOPPED 之后才允许删除。",
                RequiresElevation = true,
                Destructive = true,
                NeedsConfirm = true,
            });
            session.Steps.Add(new UninstallStep
            {
                Title = "导出并删除关联服务",
                Kind = "delete-services",
                Detail = "每个服务都会先导出 .reg 备份再删除；删不动就停下来报告，不会强删。",
                RequiresElevation = true,
                Destructive = true,
                NeedsConfirm = true,
            });
            session.Steps.Add(new UninstallStep
            {
                Title = "卸载关联驱动包",
                Kind = "delete-drivers",
                Detail = "用 pnputil /delete-driver <oemXX.inf> /uninstall 卸载，而不是直接删 .sys 文件。",
                RequiresElevation = true,
                Destructive = true,
                NeedsConfirm = true,
            });
            session.Steps.Add(new UninstallStep
            {
                Title = "处理幽灵设备（需要你自己操作）",
                Kind = "ghost-device",
                Detail = "设备管理器 → 查看 → 显示隐藏的设备，找到带黄色感叹号的残留设备项卸载。这一步工具不替你做。",
                NeedsConfirm = true,
            });
            session.Steps.Add(new UninstallStep
            {
                Title = "安装目录改名（不是删除）",
                Kind = "rename-dir",
                Detail = "改成 <原名>_disabled_<时间>，重启确认系统正常之后再由你手动删除，随时可以改回来。",
                RequiresElevation = true,
                Destructive = true,
                NeedsConfirm = true,
            });
            session.Steps.Add(new UninstallStep
            {
                Title = "重启后复查",
                Kind = "post-reboot",
                Detail = "登记一条待办：下次开机时自动复查服务、驱动、计划任务是否复活。",
            });
        }

        if (!hasUninstaller)
        {
            // 熔断流程同样要复查。
        }
        else
        {
            session.Steps.Add(new UninstallStep
            {
                Title = "重启后复查",
                Kind = "post-reboot",
                Detail = "登记一条待办：下次开机时自动复查是否复活。",
            });
        }

        Save(session);
        ActivityLog.Audit("uninstall", $"创建卸载会话 {session.Id}：{session.DisplayName}（模式 {session.Mode}）");
        return session;
    }

    /// <summary>执行某一步。返回执行后的会话（已落盘）。</summary>
    public static async Task<(UninstallSession Session, string Message)> ExecuteStepAsync(
        UninstallSession session, string stepId, CancellationToken ct)
    {
        var step = session.Steps.FirstOrDefault(s => s.Id == stepId);
        if (step is null) return (session, "找不到这一步");
        if (step.State == StepState.Done) return (session, "这一步已经做过了");

        var messages = new List<string>();
        try
        {
            switch (step.Kind)
            {
                case "run-uninstaller":
                {
                    var command = step.Args.GetValueOrDefault("command") ?? session.UninstallCommand ?? "";
                    var (exe, args) = CmdLine.Split(command);
                    if (exe is null)
                    {
                        step.State = StepState.NeedsUser;
                        step.Detail = "卸载命令解析不出可执行文件，请手动到「应用和功能」里卸载。原始命令：" + command;
                        messages.Add(step.Detail);
                        break;
                    }

                    var psi = new System.Diagnostics.ProcessStartInfo { FileName = exe, Arguments = args, UseShellExecute = true };
                    System.Diagnostics.Process.Start(psi);
                    step.State = StepState.Done;
                    step.Detail = "已启动卸载程序：" + command + "。" + "请按它自己的界面完成卸载，然后回到这里点「卸载后扫残留」。";
                    messages.Add(step.Detail);
                    break;
                }

                case "discover":
                {
                    await DiscoverAsync(session, ct).ConfigureAwait(false);
                    step.State = StepState.Done;
                    step.Detail = $"关联服务 {session.RelatedServices.Count} 个、驱动 {session.RelatedDrivers.Count} 个、计划任务 {session.RelatedTasks.Count} 个、启动项 {session.RelatedRunValues.Count} 个";
                    messages.Add(step.Detail);
                    break;
                }

                case "stop-services":
                {
                    if (session.RelatedServices.Count == 0)
                    {
                        step.State = StepState.Skipped;
                        step.Detail = "没有需要停止的服务";
                        break;
                    }

                    foreach (var service in session.RelatedServices)
                    {
                        var result = await ElevatorLauncher.RunAsync(ElevatorOps.ServiceStop,
                            new Dictionary<string, string> { ["name"] = service }, "卸载引导：停止服务", ct).ConfigureAwait(false);
                        messages.Add((result.Ok ? "已停止 " : "停止失败 ") + service + "：" + result.Message);
                        if (!result.Ok)
                        {
                            step.State = StepState.Failed;
                            step.Detail = string.Join("\r\n", messages);
                            return Finish(session, step, messages);
                        }
                    }

                    step.State = StepState.Done;
                    step.Detail = string.Join("\r\n", messages);
                    break;
                }

                case "delete-services":
                {
                    if (session.RelatedServices.Count == 0)
                    {
                        step.State = StepState.Skipped;
                        step.Detail = "没有需要删除的服务";
                        break;
                    }

                    foreach (var service in session.RelatedServices)
                    {
                        if (CriticalWhiteList.IsCriticalService(service))
                        {
                            messages.Add("跳过系统关键服务 " + service + "（白名单）");
                            continue;
                        }
                        var result = await ElevatorLauncher.RunAsync(ElevatorOps.ServiceDelete,
                            new Dictionary<string, string> { ["name"] = service }, "卸载引导：删除服务", ct).ConfigureAwait(false);
                        messages.Add((result.Ok ? "已删除 " : "删除失败 ") + service + "：" + result.Message);
                        if (!result.Ok)
                        {
                            step.State = StepState.Failed;
                            step.Detail = string.Join("\r\n", messages);
                            return Finish(session, step, messages);
                        }
                    }

                    step.State = StepState.Done;
                    step.Detail = string.Join("\r\n", messages);
                    break;
                }

                case "delete-drivers":
                {
                    if (session.RelatedDrivers.Count == 0)
                    {
                        step.State = StepState.Skipped;
                        step.Detail = "没有从 pnputil 里找到对应的驱动包（可能已经卸载，或驱动是系统自带的）";
                        break;
                    }

                    foreach (var inf in session.RelatedDrivers)
                    {
                        var result = await ElevatorLauncher.RunAsync(ElevatorOps.DriverDelete,
                            new Dictionary<string, string> { ["inf"] = inf }, "卸载引导：卸载驱动包", ct).ConfigureAwait(false);
                        messages.Add((result.Ok ? "已卸载 " : "卸载失败 ") + inf + "：" + result.Message);
                        if (!result.Ok)
                        {
                            step.State = StepState.Failed;
                            step.Detail = string.Join("\r\n", messages);
                            return Finish(session, step, messages);
                        }
                    }

                    step.State = StepState.Done;
                    step.Detail = string.Join("\r\n", messages);
                    break;
                }

                case "ghost-device":
                    step.State = StepState.NeedsUser;
                    step.Detail = "设备管理器 → 查看 → 显示隐藏的设备，卸载带感叹号的残留设备项。做完点上一步的确认。";
                    messages.Add(step.Detail);
                    break;

                case "rename-dir":
                {
                    if (string.IsNullOrWhiteSpace(session.InstallLocation) || !Directory.Exists(session.InstallLocation))
                    {
                        step.State = StepState.Skipped;
                        step.Detail = "安装目录不存在，不需要改名";
                        break;
                    }

                    if (CriticalWhiteList.IsProtectedDirectory(session.InstallLocation))
                    {
                        step.State = StepState.Blocked;
                        step.Detail = "安装目录在受保护范围内，拒绝改名：" + session.InstallLocation;
                        break;
                    }

                    var result = await ElevatorLauncher.RunAsync(ElevatorOps.DirRename,
                        new Dictionary<string, string> { ["path"] = session.InstallLocation }, "卸载引导：目录改名", ct).ConfigureAwait(false);
                    step.State = result.Ok ? StepState.Done : StepState.Failed;
                    step.Detail = result.Message;
                    messages.Add(result.Message);
                    break;
                }

                case "residual-scan":
                {
                    await DiscoverAsync(session, ct).ConfigureAwait(false);
                    var leftover = session.RelatedServices.Count + session.RelatedTasks.Count + session.RelatedRunValues.Count;
                    step.State = StepState.Done;
                    step.Detail = leftover == 0
                        ? "没有发现残留的服务/任务/启动项"
                        : $"还有残留：服务 {session.RelatedServices.Count}、任务 {session.RelatedTasks.Count}、启动项 {session.RelatedRunValues.Count}。可以到「复活链检查」逐条处理。";
                    messages.Add(step.Detail);
                    break;
                }

                case "post-reboot":
                {
                    AppStateStore.Update(state =>
                    {
                        state.PendingRechecks.RemoveAll(r => r.Title == session.DisplayName);
                        state.PendingRechecks.Add(new PendingRecheck
                        {
                            Kind = "uninstall",
                            Title = session.DisplayName,
                            Paths = string.IsNullOrWhiteSpace(session.InstallLocation) ? new List<string>() : new List<string> { session.InstallLocation! },
                            ServiceNames = new List<string>(session.RelatedServices),
                            TaskNames = new List<string>(session.RelatedTasks),
                            BootTimeAtCreation = AppStateStore.CurrentBootTime(),
                        });
                    });
                    session.AwaitingRebootRecheck = true;
                    step.State = StepState.Done;
                    step.Detail = "已登记复查待办：下次开机时 Worker 会自动复查这几项。";
                    messages.Add(step.Detail);
                    break;
                }

                default:
                    step.State = StepState.Failed;
                    step.Detail = "不认识的步骤类型：" + step.Kind;
                    break;
            }
        }
        catch (Exception ex)
        {
            step.State = StepState.Failed;
            step.Detail = "执行出错：" + ex.Message;
            messages.Add(step.Detail);
            ActivityLog.Error("uninstall", $"步骤 {step.Title} 失败：{ex}");
        }

        return Finish(session, step, messages);
    }

    private static (UninstallSession Session, string Message) Finish(UninstallSession session, UninstallStep step, List<string> messages)
    {
        if (step.State == StepState.Done) step.DoneAt = DateTimeOffset.Now;
        if (step.State is StepState.Done or StepState.Skipped)
        {
            var remaining = session.Steps.Any(s => s.State is StepState.Pending or StepState.NeedsElevation or StepState.NeedsUser);
            if (!remaining) session.State = session.AwaitingRebootRecheck ? "等待重启复查" : "已完成";
        }
        else
        {
            session.State = "中断：" + step.Title;
        }

        // 只要动过服务/驱动，就记一条「清理尝试」（受控重置的解锁条件之一）。
        if (step.Destructive && step.State is StepState.Done or StepState.Failed)
        {
            AppStateStore.Update(state =>
            {
                state.CleanupAttempted = true;
                state.CleanupAttemptedAt ??= DateTimeOffset.Now;
            });
        }

        Save(session);
        return (session, messages.Count == 0 ? step.Detail : string.Join("\r\n", messages));
    }

    /// <summary>找出与这个安装目录相关的服务、驱动、任务、启动项。</summary>
    public static async Task DiscoverAsync(UninstallSession session, CancellationToken ct)
    {
        session.RelatedServices.Clear();
        session.RelatedDrivers.Clear();
        session.RelatedTasks.Clear();
        session.RelatedRunValues.Clear();

        var location = session.InstallLocation;
        if (string.IsNullOrWhiteSpace(location)) return;

        var report = await ScanEngine.RunAsync("deep", ct).ConfigureAwait(false);

        foreach (var item in report.Items)
        {
            if (item.ExecutablePath is null) continue;
            if (!PathRisk.Under(Path.GetFullPath(item.ExecutablePath), Path.GetFullPath(location))) continue;

            switch (item.Category)
            {
                case TraceCategory.Service:
                    session.RelatedServices.Add(item.Evidence.GetValueOrDefault("服务名"));
                    break;
                case TraceCategory.Driver:
                    var driver = item.Evidence.GetValueOrDefault("服务名");
                    if (!string.IsNullOrWhiteSpace(driver))
                    {
                        session.RelatedServices.Add(driver);
                        foreach (var inf in await DriverPackFinder.FindInfsAsync(driver, item.ExecutablePath, ct).ConfigureAwait(false))
                        {
                            if (!session.RelatedDrivers.Contains(inf)) session.RelatedDrivers.Add(inf);
                        }
                    }
                    break;
                case TraceCategory.ScheduledTask:
                    var task = item.Evidence.GetValueOrDefault("任务全名");
                    if (!string.IsNullOrWhiteSpace(task)) session.RelatedTasks.Add(task);
                    break;
                case TraceCategory.RunKey:
                    var value = item.Evidence.GetValueOrDefault("值名");
                    if (!string.IsNullOrWhiteSpace(value)) session.RelatedRunValues.Add(value);
                    break;
            }
        }

        session.RelatedServices = session.RelatedServices.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        session.RelatedTasks = session.RelatedTasks.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>重启后复查：核对待办里的服务/任务/路径是否复活。</summary>
    public static async Task<string> RunPendingRechecksAsync(CancellationToken ct)
    {
        var state = AppStateStore.Load();
        if (state.PendingRechecks.Count == 0) return "";

        var report = await ScanEngine.RunAsync("quick", ct).ConfigureAwait(false);
        var lines = new List<string>();
        var stillThere = new List<PendingRecheck>();

        foreach (var recheck in state.PendingRechecks)
        {
            if (!AppStateStore.HasRebootedSince(recheck)) continue;

            var hits = new List<string>();
            foreach (var service in recheck.ServiceNames)
            {
                if (report.Items.Any(i => i.Evidence.GetValueOrDefault("服务名").Equals(service, StringComparison.OrdinalIgnoreCase)))
                    hits.Add("服务 " + service);
            }
            foreach (var task in recheck.TaskNames)
            {
                if (report.Items.Any(i => (i.Evidence.GetValueOrDefault("任务全名") ?? "").Equals(task, StringComparison.OrdinalIgnoreCase)))
                    hits.Add("任务 " + task);
            }
            foreach (var path in recheck.Paths)
            {
                if (Directory.Exists(path)) hits.Add("目录 " + path);
            }

            lines.Add(hits.Count == 0
                ? $"{recheck.Title}：重启后没有复发"
                : $"{recheck.Title}：重启后仍然存在 —— " + string.Join("、", hits));
            if (hits.Count > 0) stillThere.Add(recheck);
        }

        if (lines.Count > 0)
        {
            var summary = string.Join("\r\n", lines);
            AppStateStore.Update(s =>
            {
                s.PendingRechecks.RemoveAll(r => stillThere.Contains(r));
                if (stillThere.Count > 0 && s.CleanupAttempted)
                {
                    s.ResidueAfterReboot = true;
                    s.ResidueAfterRebootAt ??= DateTimeOffset.Now;
                }
            });
            ActivityLog.Info("uninstall", "重启后复查：" + summary.Replace("\r\n", "；"));
            return summary;
        }

        return "";
    }
}

/// <summary>把驱动服务名/二进制名对应到 pnputil 里的 oemXX.inf（语言无关的粗粒度匹配）。</summary>
public static class DriverPackFinder
{
    public static async Task<List<string>> FindInfsAsync(string serviceName, string? binaryPath, CancellationToken ct)
    {
        var found = new List<string>();
        try
        {
            var pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
            var result = await Shell.RunAsync(pnputil, "/enum-drivers", 20_000, ct).ConfigureAwait(false);
            if (result.ExitCode != 0) return found;

            var sysName = Path.GetFileName(binaryPath ?? "").ToLowerInvariant();
            var blocks = result.StdOut.Split(new[] { "\r\n\r\n", "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var block in blocks)
            {
                var published = ExtractInfName(block);
                if (published is null) continue;

                var lower = block.ToLowerInvariant();
                if (lower.Contains(serviceName.ToLowerInvariant()) ||
                    (sysName.Length > 0 && lower.Contains(sysName)))
                {
                    found.Add(published);
                }
            }
        }
        catch (Exception)
        {
            // 找不到就算了，步骤会报「没有找到对应驱动包」。
        }
        return found;
    }

    /// <summary>
    /// pnputil 的输出是本地化的，所以不按字段名匹配，只认「值形如 oem12.inf」的那一行。
    /// </summary>
    private static string? ExtractInfName(string block)
    {
        foreach (var rawLine in block.Split('\n'))
        {
            var line = rawLine.Trim();
            var idx = line.IndexOf(':');
            if (idx < 0) idx = line.IndexOf('：');
            if (idx < 0) continue;
            var value = line[(idx + 1)..].Trim();
            if (value.StartsWith("oem", StringComparison.OrdinalIgnoreCase) &&
                value.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }
        return null;
    }
}
