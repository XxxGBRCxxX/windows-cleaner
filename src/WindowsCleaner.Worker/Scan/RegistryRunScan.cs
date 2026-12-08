using System.Diagnostics;
using Microsoft.Win32;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;

namespace WindowsCleaner.Worker.Scan;

/// <summary>
/// 注册表启动项枚举（任务书 3.2.1）。覆盖 Run / RunOnce / Winlogon / AppInit / Explorer Run /
/// 组策略 Run / Session Manager 的 BootExecute，并且分别读 32 位与 64 位视图
/// （Wow6432Node 里的启动项在 64 位视图里是看不到的）。
/// </summary>
public sealed class RegistryRunScan : IScanProbe
{
    public string Name => "注册表启动项";

    private sealed record Target(RegistryHive Hive, string SubKey, string Label, bool IsPolicies, bool IsLegacy);

    private static readonly Target[] ValueTargets =
    {
        new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "HKLM Run", false, false),
        new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", "HKLM RunOnce", false, false),
        new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunServices", "HKLM RunServices", false, true),
        new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunServicesOnce", "HKLM RunServicesOnce", false, true),
        new(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "HKCU Run", false, false),
        new(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", "HKCU RunOnce", false, false),
        new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Run", "HKLM Explorer Run", false, true),
        new(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Run", "HKCU Explorer Run", false, true),
        new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", "HKLM 策略 Run", true, true),
        new(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", "HKCU 策略 Run", true, true),
        new(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows", "HKLM AppInit_DLLs", false, true),
        new(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows", "HKCU Windows Load/Run", false, true),
    };

    public Task<ProbeResult> RunAsync(ScanContext ctx, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var items = new List<TraceItem>();
        var problems = new List<string>();

        foreach (var target in ValueTargets)
        {
            ct.ThrowIfCancellationRequested();
            CollectValues(ctx, target, items, problems);
        }

        CollectWinlogon(ctx, items, problems);
        CollectSessionManager(ctx, items, problems);

        sw.Stop();
        if (problems.Count > 0 && items.Count == 0)
            return Task.FromResult(ProbeResult.Partial(Name, items, string.Join("；", problems), sw.ElapsedMilliseconds));
        if (problems.Count > 0)
            return Task.FromResult(ProbeResult.Partial(Name, items, "部分键读不到：" + string.Join("；", problems), sw.ElapsedMilliseconds));
        return Task.FromResult(ProbeResult.Ok(Name, items, sw.ElapsedMilliseconds));
    }

    private static void CollectValues(ScanContext ctx, Target target, List<TraceItem> items, List<string> problems)
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            RegistryKey? key = null;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(target.Hive, view);
                key = baseKey.OpenSubKey(target.SubKey);
                if (key is null) continue;

                var approved = target.Hive == RegistryHive.CurrentUser
                    ? ReadStartupApproved(RegistryHive.CurrentUser, target.SubKey, view)
                    : new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

                foreach (var valueName in key.GetValueNames())
                {
                    if (string.IsNullOrWhiteSpace(valueName)) continue;
                    var raw = key.GetValue(valueName)?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(raw)) continue;

                    // Windows NT\CurrentVersion\Windows 这个键里还有别的值，只认启动相关的。
                    if (target.Label.Contains("Windows Load", StringComparison.Ordinal) &&
                        !valueName.Equals("load", StringComparison.OrdinalIgnoreCase) &&
                        !valueName.Equals("run", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (target.Label.Contains("AppInit", StringComparison.Ordinal) &&
                        !valueName.Equals("AppInit_DLLs", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var (exe, args) = CmdLine.Split(raw);
                    var path = exe ?? CmdLine.DeepResolveExe(raw);
                    var hiveText = target.Hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM";
                    var viewText = view == RegistryView.Registry32 ? "（32 位视图）" : "";
                    var sourceKey = $@"{hiveText}\{target.SubKey}|{valueName}{viewText}";

                    var item = ctx.Item(TraceCategory.RunKey, $"{valueName}", sourceKey, path, raw);
                    item.Signature = ctx.Signature(path);
                    item.PersistenceChain.Add(target.Label + " → " + valueName);
                    if (path is not null) item.PersistenceChain.Add("执行体：" + path);
                    item.Evidence["注册表位置"] = $@"{hiveText}\{target.SubKey}{viewText}";
                    item.Evidence["值名"] = valueName;
                    item.Evidence["原值"] = raw;
                    if (args.Length > 0) item.Evidence["参数"] = args;

                    var targetMissing = path is null || !File.Exists(path);
                    if (targetMissing) item.Evidence["可执行文件"] = "不存在";

                    var approvedBytes = approved.TryGetValue(valueName, out var bytes) ? bytes : null;
                    if (approvedBytes is { Length: > 0 })
                    {
                        var disabled = (approvedBytes[0] & 1) == 1;
                        item.Evidence["任务管理器状态"] = disabled ? "已被禁用" : "已启用";
                    }

                    var input = new RiskInput
                    {
                        Path = path,
                        CommandLine = raw,
                        TargetMissing = targetMissing,
                        Signature = item.Signature,
                    };

                    if (target.IsPolicies)
                    {
                        input.ExtraScore += 25;
                        input.ExtraReasons.Add("这条启动项位于「策略」子键下，正常软件不该往这里写");
                    }

                    if (target.IsLegacy)
                    {
                        input.ExtraScore += 10;
                        input.ExtraReasons.Add("这是老式启动位置，现代软件很少使用");
                    }

                    if (target.Label.Contains("AppInit", StringComparison.Ordinal) &&
                        valueName.Equals("AppInit_DLLs", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(raw))
                    {
                        input.ExtraScore += 30;
                        input.ExtraReasons.Add("AppInit_DLLs 会让 DLL 注入到所有加载 user32 的进程，正常软件不该用它自启");
                    }

                    item.Detail = targetMissing
                        ? "这个启动项指向的文件已经不存在了（残留，或已经被清理了一半）"
                        : null;

                    items.Add(ctx.Finalize(item, input));
                }
            }
            catch (UnauthorizedAccessException)
            {
                problems.Add($@"{view} {target.SubKey} 没有读权限");
            }
            catch (Exception ex)
            {
                problems.Add($@"{view} {target.SubKey} 读取失败：{ex.Message}");
            }
            finally
            {
                key?.Dispose();
            }
        }
    }

    private static Dictionary<string, byte[]> ReadStartupApproved(RegistryHive hive, string subKey, RegistryView view)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var leaf = subKey[(subKey.LastIndexOf('\\') + 1)..];
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\{leaf}");
            if (key is null) return result;
            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name) is byte[] bytes) result[name] = bytes;
            }
        }
        catch (Exception)
        {
            // StartupApproved 只是补充证据，读不到不影响主流程。
        }
        return result;
    }

    /// <summary>Winlogon 的 Userinit / Shell：被追加了额外命令是典型的持久化手法。</summary>
    private static void CollectWinlogon(ScanContext ctx, List<TraceItem> items, List<string> problems)
    {
        ReadOnlySpan<string> names = new[] { "Userinit", "Shell", "Taskman", "VmApplet" };
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon");
            if (key is null) return;

            foreach (var name in names)
            {
                var raw = key.GetValue(name)?.ToString();
                if (string.IsNullOrWhiteSpace(raw)) continue;

                var (exe, _) = CmdLine.Split(raw);
                var path = exe ?? CmdLine.DeepResolveExe(raw);
                var sourceKey = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon|" + name;
                var item = ctx.Item(TraceCategory.RunKey, "Winlogon " + name, sourceKey, path, raw);
                item.Signature = ctx.Signature(path);
                item.PersistenceChain.Add("Winlogon → " + name + " → " + raw);
                item.Evidence["注册表位置"] = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
                item.Evidence["值名"] = name;
                item.Evidence["原值"] = raw;

                var input = new RiskInput { Path = path, CommandLine = raw, Signature = item.Signature };

                var expected = name switch
                {
                    "Userinit" => "userinit.exe",
                    "Shell" => "explorer.exe",
                    _ => "",
                };
                var actual = Path.GetFileName(path ?? "").ToLowerInvariant();
                var extraParts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Skip(1)
                    .Where(p => p.Length > 0)
                    .ToList();

                if (expected.Length > 0 && !actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                {
                    input.ExtraScore += 40;
                    input.ExtraReasons.Add($"Winlogon 的 {name} 不再是默认的 {expected}，而是 {actual}");
                }
                if (extraParts.Count > 0)
                {
                    input.ExtraScore += 30;
                    input.ExtraReasons.Add($"Winlogon 的 {name} 被追加了额外命令：{string.Join(" ", extraParts)}");
                }

                item.Detail = "这是登录过程的关键值，正常只指向系统文件；被改写通常意味着登录时会被拉起别的东西";
                items.Add(ctx.Finalize(item, input));
            }
        }
        catch (UnauthorizedAccessException)
        {
            problems.Add("Winlogon 键没有读权限");
        }
        catch (Exception ex)
        {
            problems.Add("Winlogon 读取失败：" + ex.Message);
        }
    }

    /// <summary>Session Manager\BootExecute：默认只有 autocheck/autochk，多了别的东西非常可疑。</summary>
    private static void CollectSessionManager(ScanContext ctx, List<TraceItem> items, List<string> problems)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager");
            if (key?.GetValue("BootExecute") is not string[] entries || entries.Length == 0) return;

            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                var trimmed = entry.Trim();
                var isBaseline = trimmed.StartsWith("autocheck", StringComparison.OrdinalIgnoreCase)
                                 || trimmed.StartsWith("autochk", StringComparison.OrdinalIgnoreCase);
                var (exe, _) = CmdLine.Split(trimmed);
                var path = exe ?? CmdLine.DeepResolveExe(trimmed);
                var sourceKey = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager|BootExecute|" + trimmed;
                var item = ctx.Item(TraceCategory.RunKey, "BootExecute：" + trimmed, sourceKey, path, trimmed);
                item.Signature = ctx.Signature(path);
                item.PersistenceChain.Add("Session Manager → BootExecute → " + trimmed);
                item.Evidence["注册表位置"] = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager";
                item.Evidence["值名"] = "BootExecute";
                item.Evidence["原值"] = trimmed;

                var input = new RiskInput { Path = path, CommandLine = trimmed, Signature = item.Signature };
                if (!isBaseline)
                {
                    input.ExtraScore += 45;
                    input.ExtraReasons.Add("BootExecute 里出现了非 autocheck 的项：这是开机最早执行的程序之一");
                }
                else
                {
                    input.ExtraReasons.Add("默认的开机磁盘自检项");
                }

                items.Add(ctx.Finalize(item, input));
            }
        }
        catch (UnauthorizedAccessException)
        {
            problems.Add("Session Manager 没有读权限");
        }
        catch (Exception ex)
        {
            problems.Add("Session Manager 读取失败：" + ex.Message);
        }
    }
}
