using System.Diagnostics;
using System.Management;

namespace WindowsCleaner.Core.Wmi;

/// <summary>进程快照里的一条。命令行只有 WMI 拿得到，所以这里是 WMI 优先、Toolhelp 兜底。</summary>
public sealed record ProcInfo(
    int Pid,
    int ParentPid,
    string Name,
    string? Path,
    string? CommandLine,
    DateTimeOffset? StartedAt)
{
    public string Identity => (Name ?? "") + "|" + (Path ?? "");
}

/// <summary>
/// 统一的进程目录。三个用途：
/// 1）弹窗溯源时读目标进程的命令行 / 父进程；
/// 2）互拉静态分析时的父子关系；
/// 3）5 秒复查时的「有没有同名同路径的新进程」。
/// WMI 拿不到时不要假装拿到了——把错误原话记进 LastError，UI 会显示。
/// </summary>
public static class ProcessCatalog
{
    private static readonly object CacheLock = new();
    private static List<ProcInfo>? _cache;
    private static DateTime _cacheAt = DateTime.MinValue;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(2);

    public static string LastError { get; private set; } = "";
    public static bool CommandLineAvailable { get; private set; } = true;

    public static IReadOnlyList<ProcInfo> Snapshot(bool allowCache = true)
    {
        lock (CacheLock)
        {
            if (allowCache && _cache is not null && DateTime.UtcNow - _cacheAt < CacheTtl) return _cache;
            var list = Load();
            _cache = list;
            _cacheAt = DateTime.UtcNow;
            return list;
        }
    }

    public static ProcInfo? Find(int pid)
    {
        var hit = Snapshot().FirstOrDefault(p => p.Pid == pid);
        if (hit is not null) return hit;

        // WMI 里没有（被安全策略限制、或者刚启动还没进快照）：退回直接查镜像路径。
        // 这一步很重要：只靠 WMI 的话，WMI 一被关掉整个溯源就全废了。
        var path = Win32.ProcessNative.QueryImagePath(pid);
        if (string.IsNullOrEmpty(path)) return null;
        var name = System.IO.Path.GetFileName(path);
        return new ProcInfo(pid, 0, name, path, null, null);
    }

    public static void Invalidate()
    {
        lock (CacheLock)
        {
            _cache = null;
            _cacheAt = DateTime.MinValue;
        }
    }

    private static List<ProcInfo> Load()
    {
        var viaWmi = TryWmi();
        if (viaWmi is { Count: > 0 })
        {
            CommandLineAvailable = true;
            LastError = "";
            return viaWmi;
        }

        CommandLineAvailable = false;
        var viaToolhelp = TryToolhelp();
        return viaToolhelp;
    }

    private static List<ProcInfo>? TryWmi()
    {
        var list = new List<ProcInfo>();
        try
        {
            var scope = new ManagementScope("root\\CIMV2");
            scope.Connect();

            var options = new System.Management.EnumerationOptions
            {
                Timeout = TimeSpan.FromSeconds(8),
                ReturnImmediately = false,
            };
            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT ProcessId,ParentProcessId,Name,ExecutablePath,CommandLine,CreationDate FROM Win32_Process"),
                options);

            using var results = searcher.Get();
            foreach (ManagementBaseObject item in results)
            {
                using var mo = (ManagementObject)item;
                var pid = ToInt(mo["ProcessId"]);
                if (pid <= 0) continue;

                DateTimeOffset? started = null;
                if (mo["CreationDate"] is string created && created.Length >= 8)
                {
                    try
                    {
                        started = new DateTimeOffset(ManagementDateTimeConverter.ToDateTime(created));
                    }
                    catch (Exception)
                    {
                        started = null;
                    }
                }

                list.Add(new ProcInfo(
                    pid,
                    ToInt(mo["ParentProcessId"]),
                    mo["Name"] as string ?? "",
                    mo["ExecutablePath"] as string,
                    mo["CommandLine"] as string,
                    started));
            }
        }
        catch (Exception ex)
        {
            LastError = "WMI 查询 Win32_Process 失败：" + ex.Message;
            return null;
        }
        return list;
    }

    private static int ToInt(object? value)
    {
        try
        {
            return value is null ? 0 : Convert.ToInt32(value);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static List<ProcInfo> TryToolhelp()
    {
        var list = new List<ProcInfo>();
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    string? path = null;
                    try
                    {
                        path = process.MainModule?.FileName;
                    }
                    catch (Exception)
                    {
                        path = null;
                    }

                    DateTimeOffset? started = null;
                    try
                    {
                        started = new DateTimeOffset(process.StartTime);
                    }
                    catch (Exception)
                    {
                        started = null;
                    }

                    list.Add(new ProcInfo(process.Id, 0, process.ProcessName + ".exe", path, null, started));
                }
            }
        }
        catch (Exception ex)
        {
            LastError = (LastError.Length > 0 ? LastError + "；" : "") + "进程枚举失败：" + ex.Message;
        }
        return list;
    }
}
