using System.Diagnostics;
using System.Management;
using System.Text;
using System.Text.Json;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Util;

namespace WindowsCleaner.Core.Elevation;

/// <summary>
/// 提权操作的实现。每个方法做**一件事**，做完就返回；
/// 破坏性动作一律先落备份（.reg / 任务 XML / 目录改名），备份路径写进结果与日志。
/// </summary>
public static class ElevatorOpsImpl
{
    public static async Task<ElevatorResult> ExecuteAsync(ElevatorRequest request, bool elevated, CancellationToken ct = default)
    {
        var result = new ElevatorResult
        {
            RequestId = request.RequestId,
            Op = request.Op,
            ElevatorWasElevated = elevated,
        };

        try
        {
            var (ok, reason) = ElevatorGuard.Validate(request, elevated);
            if (!ok)
            {
                result.Ok = false;
                result.Message = "被安全校验拦下：" + reason;
                ActivityLog.Audit("elevator", "拒绝执行 " + request.Op + "：" + reason);
                return result;
            }

            ActivityLog.Audit("elevator", "开始执行 " + request.Op + " " + ArgsText(request) + (elevated ? "（已提权）" : "（未提权）"));

            result = request.Op switch
            {
                ElevatorOps.RegExport => await RegExportAsync(request, ct).ConfigureAwait(false),
                ElevatorOps.RegDeleteValue => await RegDeleteValueAsync(request, ct).ConfigureAwait(false),
                ElevatorOps.ServiceStop => await ServiceStopAsync(request, ct).ConfigureAwait(false),
                ElevatorOps.ServiceDelete => await ServiceDeleteAsync(request, ct).ConfigureAwait(false),
                ElevatorOps.DriverDelete => await DriverDeleteAsync(request, ct).ConfigureAwait(false),
                ElevatorOps.TaskExport => await TaskExportAsync(request, ct).ConfigureAwait(false),
                ElevatorOps.TaskDelete => await TaskDeleteAsync(request, ct).ConfigureAwait(false),
            ElevatorOps.TaskDisable => await TaskSetStateAsync(request, ct, enable: false).ConfigureAwait(false),
            ElevatorOps.TaskEnable => await TaskSetStateAsync(request, ct, enable: true).ConfigureAwait(false),
            ElevatorOps.TaskChangeAction => await TaskChangeActionAsync(request, ct).ConfigureAwait(false),
                ElevatorOps.WmiDelete => WmiDelete(request),
                ElevatorOps.DirRename => DirRename(request),
                ElevatorOps.DirMove => DirMove(request),
                ElevatorOps.TaskCacheScan => TaskCacheScan(request),
                _ => ElevatorResult.Fail(request.RequestId, request.Op, "不支持的操作"),
            };
        }
        catch (Exception ex)
        {
            result = ElevatorResult.Fail(request.RequestId, request.Op, "执行异常：" + ex.Message);
            ActivityLog.Error("elevator", request.Op + " 异常：" + ex);
        }

        result.FinishedAt = DateTimeOffset.Now;
        ActivityLog.Audit("elevator", (result.Ok ? "完成 " : "失败 ") + request.Op + "：" + result.Message);
        return result;
    }

    private static string ArgsText(ElevatorRequest request) =>
        string.Join(" ", request.Args.Select(kv => kv.Key + "=" + kv.Value));

    private static string Arg(ElevatorRequest request, string name) =>
        request.Args.TryGetValue(name, out var v) ? v : "";

    private static string Backup(string prefix, string extension)
    {
        Directory.CreateDirectory(AppPaths.BackupsDir);
        return Path.Combine(AppPaths.BackupsDir, prefix + "-" + AppPaths.Stamp() + extension);
    }

    private static async Task<ElevatorResult> RegExportAsync(ElevatorRequest request, CancellationToken ct)
    {
        var key = Arg(request, "key");
        var outFile = Arg(request, "out");
        if (string.IsNullOrWhiteSpace(outFile))
            outFile = Backup(SafeName(key), ".reg");

        var reg = Path.Combine(Environment.SystemDirectory, "reg.exe");
        var (ok, output) = await RunAsync(reg, $"export \"{key}\" \"{outFile}\" /y", ct).ConfigureAwait(false);
        var result = ok
            ? ElevatorResult.Success(request.RequestId, request.Op, "已导出注册表备份：" + outFile)
            : ElevatorResult.Fail(request.RequestId, request.Op, "导出失败：" + output);
        result.BackupPath = ok ? outFile : null;
        return result;
    }

    private static async Task<ElevatorResult> RegDeleteValueAsync(ElevatorRequest request, CancellationToken ct)
    {
        var key = Arg(request, "key");
        var value = Arg(request, "value");

        // 先导出整个键，再删值。
        var outFile = Backup(SafeName(key), ".reg");
        var reg = Path.Combine(Environment.SystemDirectory, "reg.exe");
        var (exportOk, exportOut) = await RunAsync(reg, $"export \"{key}\" \"{outFile}\" /y", ct).ConfigureAwait(false);
        if (!exportOk)
            return ElevatorResult.Fail(request.RequestId, request.Op, "备份失败，已放弃删除：" + exportOut);

        var (ok, output) = await RunAsync(reg, $"delete \"{key}\" /v \"{value}\" /f", ct).ConfigureAwait(false);
        var result = ok
            ? ElevatorResult.Success(request.RequestId, request.Op, "已删除启动项 " + value + "，备份在 " + outFile)
            : ElevatorResult.Fail(request.RequestId, request.Op, "删除失败（备份已保留）：" + output);
        result.BackupPath = outFile;
        return result;
    }

    private static async Task<ElevatorResult> ServiceStopAsync(ElevatorRequest request, CancellationToken ct)
    {
        var name = Arg(request, "name");
        var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
        var (ok, output) = await RunAsync(sc, $"stop \"{name}\"", ct, 20_000).ConfigureAwait(false);

        // 1056/1062 之类的「已在运行/未启动」也算正常，交给状态复查判断。
        var state = await QueryServiceStateAsync(sc, name, ct).ConfigureAwait(false);
        var result = state == "STOPPED"
            ? ElevatorResult.Success(request.RequestId, request.Op, "服务 " + name + " 已停止")
            : ElevatorResult.Fail(request.RequestId, request.Op,
                $"服务 {name} 没有停下来（当前状态 {state}）。sc 输出：{output.Trim()}。可能被保护或正在被使用。");
        result.Details["state"] = state ?? "";
        result.Details["scExit"] = ok ? "0" : "非零";
        return result;
    }

    private static async Task<string?> QueryServiceStateAsync(string sc, string name, CancellationToken ct)
    {
        var (ok, output) = await RunAsync(sc, $"query \"{name}\"", ct).ConfigureAwait(false);
        if (!ok) return null;
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)) return "STOPPED";
            if (trimmed.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)) return "RUNNING";
            if (trimmed.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase)) return "STOP_PENDING";
            if (trimmed.Contains("PAUSED", StringComparison.OrdinalIgnoreCase)) return "PAUSED";
        }
        return "UNKNOWN";
    }

    private static async Task<ElevatorResult> ServiceDeleteAsync(ElevatorRequest request, CancellationToken ct)
    {
        var name = Arg(request, "name");
        var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");

        // 任务书要求「先停止再删除」：这里再确认一次，没停就自己停一次。
        var state = await QueryServiceStateAsync(sc, name, ct).ConfigureAwait(false);
        if (state is "RUNNING" or "STOP_PENDING" or "PAUSED")
        {
            await RunAsync(sc, $"stop \"{name}\"", ct, 20_000).ConfigureAwait(false);
            await Task.Delay(800, ct).ConfigureAwait(false);
            state = await QueryServiceStateAsync(sc, name, ct).ConfigureAwait(false);
            if (state is "RUNNING" or "STOP_PENDING")
                return ElevatorResult.Fail(request.RequestId, request.Op, "服务还在运行，不能删除（请先在界面上确认它能停）");
        }

        var regKey = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\" + name;
        var backupFile = Backup("service-" + SafeName(name), ".reg");
        var reg = Path.Combine(Environment.SystemDirectory, "reg.exe");
        var (exportOk, exportOut) = await RunAsync(reg, $"export \"{regKey}\" \"{backupFile}\" /y", ct).ConfigureAwait(false);
        if (!exportOk)
            return ElevatorResult.Fail(request.RequestId, request.Op, "注册表备份失败，已放弃删除服务：" + exportOut);

        var (ok, output) = await RunAsync(sc, $"delete \"{name}\"", ct).ConfigureAwait(false);
        var result = ok
            ? ElevatorResult.Success(request.RequestId, request.Op, "服务 " + name + " 已删除，注册表备份在 " + backupFile)
            : ElevatorResult.Fail(request.RequestId, request.Op, "删除服务失败（备份已保留）：" + output);
        result.BackupPath = backupFile;
        result.Details["previousState"] = state ?? "";
        return result;
    }

    private static async Task<ElevatorResult> DriverDeleteAsync(ElevatorRequest request, CancellationToken ct)
    {
        var inf = Arg(request, "inf");
        var pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
        var (ok, output) = await RunAsync(pnputil, $" /delete-driver {inf} /uninstall /force", ct, 60_000).ConfigureAwait(false);
        var success = ok && !output.Contains("失败", StringComparison.Ordinal) && !output.Contains("failed", StringComparison.OrdinalIgnoreCase);
        var result = success
            ? ElevatorResult.Success(request.RequestId, request.Op, "驱动包 " + inf + " 已卸载。系统可能要求重启。")
            : ElevatorResult.Fail(request.RequestId, request.Op, "pnputil 卸载驱动失败：" + output.Trim());
        result.Details["pnputil"] = output.Trim();
        return result;
    }

    private static async Task<ElevatorResult> TaskExportAsync(ElevatorRequest request, CancellationToken ct)
    {
        var task = Arg(request, "task");
        var outFile = Arg(request, "out");
        if (string.IsNullOrWhiteSpace(outFile))
            outFile = Backup("task-" + SafeName(task), ".xml");

        var (ok, xml, source) = await ReadTaskXmlAsync(task, ct).ConfigureAwait(false);
        if (!ok) return ElevatorResult.Fail(request.RequestId, request.Op, "读不到任务定义：" + xml);

        Directory.CreateDirectory(AppPaths.BackupsDir);
        File.WriteAllText(outFile, xml, new UTF8Encoding(false));
        var result = ElevatorResult.Success(request.RequestId, request.Op, $"已导出任务备份：{outFile}（来源 {source}）");
        result.BackupPath = outFile;
        return result;
    }

    /// <summary>
    /// 启用 / 禁用计划任务。走 schtasks /change：这是**可逆**操作，
    /// 禁用后任务定义还在，随时能再启用，所以不需要先导出 XML。
    /// </summary>
    private static async Task<ElevatorResult> TaskSetStateAsync(ElevatorRequest request, CancellationToken ct, bool enable)
    {
        var task = Arg(request, "task");
        if (string.IsNullOrWhiteSpace(task))
            return ElevatorResult.Fail(request.RequestId, request.Op, "没有给出任务名。");

        var schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        var flag = enable ? "/enable" : "/disable";
        var (ok, output) = await RunAsync(schtasks, $"/change /tn \"{task}\" {flag}", ct, 30_000).ConfigureAwait(false);
        if (ok)
        {
            return ElevatorResult.Success(request.RequestId, request.Op,
                (enable ? "任务已启用：" : "任务已禁用：") + task + "（随时可以再改回来）");
        }

        return ElevatorResult.Fail(request.RequestId, request.Op,
            (enable ? "启用" : "禁用") + "任务失败：" + output.Trim());
    }

    /// <summary>
    /// 修改计划任务的「启动命令」。
    /// 只改动作（schtasks /change /tr），不动触发器与其它设置；
    /// 改之前先把原 XML 导出一份，改错了能照着还原。
    /// </summary>
    private static async Task<ElevatorResult> TaskChangeActionAsync(ElevatorRequest request, CancellationToken ct)
    {
        var task = Arg(request, "task");
        var action = Arg(request, "action");
        if (string.IsNullOrWhiteSpace(task)) return ElevatorResult.Fail(request.RequestId, request.Op, "没有给出任务名。");
        if (string.IsNullOrWhiteSpace(action)) return ElevatorResult.Fail(request.RequestId, request.Op, "没有给出新的启动命令。");

        var backupFile = Backup("task-" + SafeName(task) + "-before-edit", ".xml");
        var (exportOk, xml, _) = await ReadTaskXmlAsync(task, ct).ConfigureAwait(false);
        if (!exportOk)
            return ElevatorResult.Fail(request.RequestId, request.Op, "导出任务 XML 失败，已放弃修改：" + xml);
        File.WriteAllText(backupFile, xml, new UTF8Encoding(false));

        var schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        var (ok, output) = await RunAsync(schtasks, $"/change /tn \"{task}\" /tr \"{action}\"", ct, 30_000).ConfigureAwait(false);
        var result = ok
            ? ElevatorResult.Success(request.RequestId, request.Op, "启动命令已改为：" + action + "（原 XML 备份在 " + backupFile + "）")
            : ElevatorResult.Fail(request.RequestId, request.Op, "修改失败：" + output.Trim());
        result.BackupPath = backupFile;
        return result;
    }

    private static async Task<ElevatorResult> TaskDeleteAsync(ElevatorRequest request, CancellationToken ct)
    {
        var task = Arg(request, "task");

        // 先导出 XML，导出不成功就不删。
        var backupFile = Backup("task-" + SafeName(task), ".xml");
        var (exportOk, xml, _) = await ReadTaskXmlAsync(task, ct).ConfigureAwait(false);
        if (!exportOk) return ElevatorResult.Fail(request.RequestId, request.Op, "导出任务 XML 失败，已放弃删除：" + xml);
        File.WriteAllText(backupFile, xml, new UTF8Encoding(false));

        var comResult = TryDeleteTaskCom(task);
        if (comResult is null)
        {
            var schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
            var (ok, output) = await RunAsync(schtasks, $"/delete /tn \"{task}\" /f", ct, 30_000).ConfigureAwait(false);
            var fallbackResult = ok
                ? ElevatorResult.Success(request.RequestId, request.Op, "任务已删除（schtasks），XML 备份在 " + backupFile)
                : ElevatorResult.Fail(request.RequestId, request.Op, "删除任务失败：" + output.Trim());
            fallbackResult.BackupPath = backupFile;
            return fallbackResult;
        }

        var result = comResult.Value
            ? ElevatorResult.Success(request.RequestId, request.Op, "任务已删除（任务计划服务），XML 备份在 " + backupFile)
            : ElevatorResult.Fail(request.RequestId, request.Op, "任务计划服务拒绝删除该任务");
        result.BackupPath = backupFile;
        return result;
    }

    private static async Task<(bool Ok, string Xml, string Source)> ReadTaskXmlAsync(string task, CancellationToken ct)
    {
        var viaCom = TryReadTaskXmlCom(task);
        if (viaCom is not null) return (true, viaCom, "任务计划服务 COM");

        var schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        var (ok, output) = await RunAsync(schtasks, $"/query /tn \"{task}\" /xml", ct, 30_000).ConfigureAwait(false);
        if (!ok) return (false, output.Trim(), "");
        var start = output.IndexOf('<');
        return start < 0 ? (false, "schtasks 没有返回 XML", "") : (true, output[start..], "schtasks");
    }

    private static string? TryReadTaskXmlCom(string task)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return null;
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            var folderPath = task[..(task.LastIndexOf('\\') + 1)];
            var name = task[(task.LastIndexOf('\\') + 1)..];
            if (folderPath.Length == 0) folderPath = "\\";
            dynamic folder = service.GetFolder(folderPath);
            dynamic registered = folder.GetTask(name);
            return (string)registered.Xml;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool? TryDeleteTaskCom(string task)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return null;
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            var folderPath = task[..(task.LastIndexOf('\\') + 1)];
            var name = task[(task.LastIndexOf('\\') + 1)..];
            if (folderPath.Length == 0) folderPath = "\\";
            dynamic folder = service.GetFolder(folderPath);
            folder.DeleteTask(name, 0);
            return true;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static ElevatorResult WmiDelete(ElevatorRequest request)
    {
        var filterName = Arg(request, "filter");
        var consumerName = Arg(request, "consumer");
        var consumerClass = Arg(request, "consumerClass");

        var deleted = new List<string>();
        try
        {
            var scope = new ManagementScope(@"root\subscription");
            scope.Connect();

            foreach (var (cls, name) in new[]
                     {
                         ("__EventFilter", filterName),
                         (consumerClass, consumerName),
                     })
            {
                try
                {
                    var query = new SelectQuery(cls, $"Name = '{name.Replace("'", "\\'")}'");
                    using var searcher = new ManagementObjectSearcher(scope, query);
                    foreach (ManagementBaseObject found in searcher.Get())
                    {
                        using var obj = (ManagementObject)found;
                        obj.Delete();
                        deleted.Add(cls + ":" + name);
                    }
                }
                catch (Exception ex)
                {
                    ActivityLog.Warn("elevator", "删除 " + cls + " 失败：" + ex.Message);
                }
            }

            // 绑定会在过滤器或消费者被删后自动消失；仍残留的手动清一次。
            try
            {
                using var searcher = new ManagementObjectSearcher(scope, new SelectQuery("__FilterToConsumerBinding"));
                foreach (ManagementBaseObject found in searcher.Get())
                {
                    using var binding = (ManagementObject)found;
                    var filter = binding["Filter"]?.ToString() ?? "";
                    if (!filter.Contains(filterName, StringComparison.OrdinalIgnoreCase)) continue;
                    binding.Delete();
                    deleted.Add("binding:" + filterName);
                }
            }
            catch (Exception ex)
            {
                ActivityLog.Warn("elevator", "清理 WMI 绑定失败：" + ex.Message);
            }
        }
        catch (Exception ex)
        {
            return ElevatorResult.Fail(request.RequestId, request.Op, "WMI 删除失败：" + ex.Message);
        }

        if (deleted.Count == 0)
            return ElevatorResult.Fail(request.RequestId, request.Op, "没有找到要删除的 WMI 对象（可能已经不存在）");

        var result = ElevatorResult.Success(request.RequestId, request.Op, "已删除 WMI 订阅：" + string.Join("、", deleted));
        result.Details["deleted"] = string.Join(",", deleted);
        return result;
    }

    private static ElevatorResult DirRename(ElevatorRequest request)
    {
        var path = Arg(request, "path").TrimEnd('\\');
        if (!Directory.Exists(path) && !File.Exists(path))
            return ElevatorResult.Fail(request.RequestId, request.Op, "目标不存在：" + path);

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var target = path + "_disabled_" + stamp;
        try
        {
            if (Directory.Exists(path))
                Directory.Move(path, target);
            else
                File.Move(path, target);
        }
        catch (Exception ex)
        {
            return ElevatorResult.Fail(request.RequestId, request.Op, "改名失败：" + ex.Message);
        }

        var result = ElevatorResult.Success(request.RequestId, request.Op,
            $"已把 {path} 改名为 {Path.GetFileName(target)}。重启确认系统正常后再手动删除它（这就是回退路径）。");
        result.BackupPath = target;
        result.Details["renamedTo"] = target;
        return result;
    }

    private static ElevatorResult DirMove(ElevatorRequest request)
    {
        var path = Arg(request, "path").TrimEnd('\\');
        if (!File.Exists(path) && !Directory.Exists(path))
            return ElevatorResult.Fail(request.RequestId, request.Op, "目标不存在：" + path);

        Directory.CreateDirectory(AppPaths.QuarantineDir);
        var dest = Path.Combine(AppPaths.QuarantineDir, AppPaths.Stamp() + "-" + Path.GetFileName(path));
        try
        {
            if (Directory.Exists(path)) Directory.Move(path, dest);
            else File.Move(path, dest);
        }
        catch (Exception ex)
        {
            return ElevatorResult.Fail(request.RequestId, request.Op, "移入隔离区失败：" + ex.Message);
        }

        var result = ElevatorResult.Success(request.RequestId, request.Op, $"已移入隔离区：{dest}（需要时可以从这里还原）");
        result.BackupPath = dest;
        result.Details["movedTo"] = dest;
        return result;
    }

    /// <summary>
    /// TaskCache 直查（任务书 3.2.2 的「深度隐藏检测」）。
    /// SD 值缺失 = 任务从 schtasks/GUI 消失但仍执行；Index 缺失或为 0 = 隐形任务。
    /// 这个键只有管理员读得到，所以只能在提权器里做。
    /// </summary>
    private static ElevatorResult TaskCacheScan(ElevatorRequest request)
    {
        const string treePath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree";
        var anomalies = new List<Dictionary<string, string>>();
        var total = 0;

        try
        {
            using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var tree = baseKey.OpenSubKey(treePath);
            if (tree is null)
                return ElevatorResult.Fail(request.RequestId, request.Op, "打不开 TaskCache\\Tree（需要管理员权限）");

            void Walk(Microsoft.Win32.RegistryKey parent, string prefix, int depth)
            {
                if (depth > 8) return;
                foreach (var name in parent.GetSubKeyNames())
                {
                    total++;
                    using var taskKey = parent.OpenSubKey(name);
                    if (taskKey is null) continue;

                    var sd = taskKey.GetValue("SD") as byte[];
                    var index = taskKey.GetValue("Index") as int?;
                    var reasons = new List<string>();
                    if (sd is null || sd.Length == 0) reasons.Add("SD 值缺失（任务会从常规接口消失但仍在执行）");
                    if (index is null) reasons.Add("Index 值缺失");
                    else if (index == 0) reasons.Add("Index 为 0（隐形任务）");

                    if (reasons.Count > 0)
                    {
                        anomalies.Add(new Dictionary<string, string>
                        {
                            ["name"] = prefix + "\\" + name,
                            ["reason"] = string.Join("；", reasons),
                            ["index"] = index?.ToString() ?? "",
                            ["hasSd"] = (sd is { Length: > 0 }).ToString(),
                        });
                    }

                    using (taskKey)
                    {
                        Walk(taskKey, prefix + "\\" + name, depth + 1);
                    }
                }
            }

            Walk(tree, "", 0);
        }
        catch (UnauthorizedAccessException)
        {
            return ElevatorResult.Fail(request.RequestId, request.Op, "没有权限读 TaskCache（提权器不是管理员？）");
        }
        catch (Exception ex)
        {
            return ElevatorResult.Fail(request.RequestId, request.Op, "读 TaskCache 失败：" + ex.Message);
        }

        var result = ElevatorResult.Success(request.RequestId, request.Op,
            $"扫了 {total} 个 TaskCache 条目，发现 {anomalies.Count} 个异常");
        result.Details["anomalies"] = JsonUtil.Serialize(anomalies);
        result.Details["total"] = total.ToString();
        return result;
    }

    private static async Task<(bool Ok, string Output)> RunAsync(string exe, string args, CancellationToken ct, int timeoutMs = 30_000)
    {
        var result = await Shell.RunAsync(exe, args, timeoutMs, ct).ConfigureAwait(false);
        if (result.TimedOut) return (false, "命令超时");
        return (result.ExitCode == 0, result.Combined);
    }

    private static string SafeName(string raw)
    {
        var sb = new StringBuilder();
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        }
        var text = sb.ToString().Trim('_');
        if (text.Length == 0) text = "item";
        return text.Length > 60 ? text[..60] : text;
    }
}
