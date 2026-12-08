using System.Text.RegularExpressions;
using Microsoft.Win32;
using WindowsCleaner.Core.Rules;

namespace WindowsCleaner.Core.Elevation;

/// <summary>
/// 提权请求的闸门。**Elevator 自己也要跑一遍**：调用方的白名单检查不能作为唯一防线，
/// 否则改一下请求文件就能删掉系统服务。
/// </summary>
public static partial class ElevatorGuard
{
    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.IgnoreCase)]
    private static partial Regex TokenRegex();

    /// <summary>允许导出的注册表前缀（导出本身只读，但也不许到处乱导）。</summary>
    private static readonly string[] AllowedExportPrefixes =
    {
        @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
        @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon",
    };

    /// <summary>允许删值的键：只有启动项位置。</summary>
    private static readonly string[] AllowedDeleteValuePrefixes =
    {
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
        @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
    };

    public static (bool Ok, string Reason) Validate(ElevatorRequest request, bool elevated)
    {
        if (request is null) return (false, "请求为空");
        if (!TokenRegex().IsMatch(request.Token ?? "")) return (false, "请求口令格式非法");
        if (!ElevatorOps.All.Contains(request.Op)) return (false, "不认识的操作：" + request.Op);
        if (!elevated && ElevatorOps.Destructive.Contains(request.Op))
            return (false, "这个操作需要管理员权限，但提权器当前不是管理员");

        string Arg(string name) => request.Args.TryGetValue(name, out var v) ? v : "";

        switch (request.Op)
        {
            case ElevatorOps.RegExport:
            {
                var key = Arg("key");
                if (key.Length == 0) return (false, "缺少参数 key");
                if (!AllowedExportPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    return (false, "只允许导出指定的服务与启动项键，拒绝：" + key);
                if (IsServicesParent(key)) return (false, "不允许导出 Services 父键");
                return (true, "");
            }

            case ElevatorOps.RegDeleteValue:
            {
                var key = Arg("key");
                var value = Arg("value");
                if (key.Length == 0 || value.Length == 0) return (false, "缺少参数 key/value");
                if (!AllowedDeleteValuePrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    return (false, "只允许删除启动项里的值，拒绝：" + key);
                return (true, "");
            }

            case ElevatorOps.ServiceStop:
            case ElevatorOps.ServiceDelete:
            {
                var name = Arg("name");
                if (name.Length == 0) return (false, "缺少参数 name");
                if (CriticalWhiteList.IsCriticalService(name)) return (false, "服务 " + name + " 在系统关键服务白名单里");
                var start = ReadServiceStartType(name);
                if (start is 0 or 1)
                    return (false, "服务 " + name + " 是 boot/system 级驱动服务，不能用这种方式删除；请走卸载引导里的驱动流程");
                return (true, "");
            }

            case ElevatorOps.DriverDelete:
            {
                var inf = Arg("inf");
                if (inf.Length == 0) return (false, "缺少参数 inf（驱动包的 oemXX.inf）");
                if (!inf.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
                    return (false, "inf 参数必须是一个 .inf 文件名");
                if (inf.Contains('\\') || inf.Contains('/'))
                    return (false, "inf 参数只接受文件名，不接受路径");
                return (true, "");
            }

            case ElevatorOps.TaskExport:
            {
                var task = Arg("task");
                if (task.Length == 0) return (false, "缺少参数 task");
                if (!IsSafeTaskName(task)) return (false, "任务名里不允许包含引号、换行或命令连接符");
                return (true, "");
            }

            case ElevatorOps.TaskDelete:
            {
                var task = Arg("task");
                if (task.Length == 0) return (false, "缺少参数 task");
                if (!IsSafeTaskName(task)) return (false, "任务名里不允许包含引号、换行或命令连接符");
                if (CriticalWhiteList.IsMicrosoftTaskPath(task)) return (false, "\\Microsoft\\ 下的系统任务不允许删除：" + task);
                return (true, "");
            }

            // 这三个操作过去在 Guard 里没有 case，一律落到「不支持的操作」——
            // 「禁用任务 / 启用任务 / 修改启动命令」三个按钮每次都失败，而实现早就写好了。
            case ElevatorOps.TaskDisable:
            case ElevatorOps.TaskEnable:
            {
                var task = Arg("task");
                if (task.Length == 0) return (false, "缺少参数 task");
                if (!IsSafeTaskName(task)) return (false, "任务名里不允许包含引号、换行或命令连接符");
                if (CriticalWhiteList.IsMicrosoftTaskPath(task))
                    return (false, "\\Microsoft\\ 下的系统任务不允许修改：" + task);
                return (true, "");
            }

            case ElevatorOps.TaskChangeAction:
            {
                var task = Arg("task");
                var action = Arg("action");
                if (task.Length == 0) return (false, "缺少参数 task");
                if (action.Length == 0) return (false, "缺少参数 action（新的启动命令）");
                if (!IsSafeTaskName(task)) return (false, "任务名里不允许包含引号、换行或命令连接符");
                if (CriticalWhiteList.IsMicrosoftTaskPath(task))
                    return (false, "\\Microsoft\\ 下的系统任务不允许修改：" + task);
                // 启动命令会拼进 schtasks 的命令行：引号/换行/命令连接符一律拒绝（参数注入）
                if (action.Any(c => c is '"' or '\r' or '\n' or '&' or '|' or '>' or '<'))
                    return (false, "启动命令里不允许包含引号、换行或命令连接符");
                return (true, "");
            }

            case ElevatorOps.WmiDelete:
            {
                if (Arg("filter").Length == 0) return (false, "缺少参数 filter");
                if (Arg("consumer").Length == 0) return (false, "缺少参数 consumer");
                if (Arg("consumerClass").Length == 0) return (false, "缺少参数 consumerClass");
                return (true, "");
            }

            case ElevatorOps.DirRename:
            {
                var path = Arg("path");
                if (path.Length == 0) return (false, "缺少参数 path");
                if (CriticalWhiteList.IsProtectedDirectory(path))
                    return (false, "这个目录在受保护范围内（系统目录 / 程序目录 / 盘根），不能改名：" + path);
                return (true, "");
            }

            case ElevatorOps.DirMove:
            {
                var path = Arg("path");
                if (path.Length == 0) return (false, "缺少参数 path");
                if (CriticalWhiteList.IsProtectedDirectory(path))
                    return (false, "这个路径在受保护范围内，不能移动：" + path);
                return (true, "");
            }

            case ElevatorOps.TaskCacheScan:
                return (true, "");

            default:
                return (false, "不支持的操作：" + request.Op);
        }
    }

    private static bool IsServicesParent(string key) =>
        key.TrimEnd('\\').Equals(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services", StringComparison.OrdinalIgnoreCase)
        || key.TrimEnd('\\').Equals(@"HKLM\SYSTEM\CurrentControlSet\Services", StringComparison.OrdinalIgnoreCase);

    /// <summary>任务名会拼进 schtasks 命令行，引号/换行/命令连接符都算注入。</summary>
    private static bool IsSafeTaskName(string task)
        => task.Length > 0 && task.Length < 512
           && !task.Any(c => c is '"' or '\r' or '\n' or '&' or '|' or '>' or '<');

    /// <summary>读服务的启动类型；读不到返回 null（那就不拦，由后续操作自己失败）。</summary>
    public static int? ReadServiceStartType(string name)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
            return key?.GetValue("Start") as int?;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool IsDriverService(string name)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
            var type = key?.GetValue("Type") as int? ?? 0;
            return (type & 0x3) != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
