using System.Diagnostics;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Win32;
using WindowsCleaner.Core.Wmi;

namespace WindowsCleaner.Worker.Processes;

/// <summary>带资源占用的进程行（进程管理器用）。</summary>
public sealed class ProcessStatRow
{
    public int Pid { get; set; }

    public int ParentPid { get; set; }

    public string Name { get; set; } = "";

    public string? Path { get; set; }

    public string Friendly { get; set; } = "";

    public string Badge { get; set; } = "";

    public string Kind { get; set; } = "Unknown";

    public bool IsKnown { get; set; }

    public bool IsThisTool { get; set; }

    public bool IsSystem { get; set; }

    /// <summary>CPU 占用（% 单核口径，已按核心数归一）。</summary>
    public double CpuPercent { get; set; }

    public double MemoryMb { get; set; }

    public double PrivateMb { get; set; }

    /// <summary>磁盘/IO 读写速率（KB/s，含套接字）。</summary>
    public double IoReadKbPerSec { get; set; }

    public double IoWriteKbPerSec { get; set; }

    /// <summary>网络连接数（TCP 已建立 + 监听 + UDP）。</summary>
    public int Connections { get; set; }

    public int EstablishedConnections { get; set; }

    public bool Accessible { get; set; } = true;

    /// <summary>能对应到哪个已安装程序（用于「卸载」按钮），没有就是空。</summary>
    public string? InstallName { get; set; }

    public bool CanKill { get; set; }

    public string? KillBlockReason { get; set; }

    public string? KillWarning { get; set; }

    public string CpuText => CpuPercent < 0 ? "—" : CpuPercent.ToString(CpuPercent >= 10 ? "0" : "0.0") + "%";

    public string MemoryText => MemoryMb <= 0 ? "—" : (MemoryMb >= 1024 ? (MemoryMb / 1024).ToString("0.00") + " GB" : MemoryMb.ToString("0") + " MB");

    public string IoText
    {
        get
        {
            var total = IoReadKbPerSec + IoWriteKbPerSec;
            if (total < 0) return "—";
            if (total < 1) return "0";
            return total >= 1024 ? (total / 1024).ToString("0.0") + " MB/s" : total.ToString("0") + " KB/s";
        }
    }

    public string NetText => Connections <= 0 ? "—" : Connections + (EstablishedConnections > 0 ? "（" + EstablishedConnections + " 个已连接）" : "");

    public string DisplayName => string.IsNullOrEmpty(Friendly) ? Name : Friendly + "（" + Name + "）";
}

/// <summary>
/// 进程管理器：CPU / 内存 / 磁盘IO / 网络连接数。
///
/// 两个采样才有一个速率，所以 Worker 侧记住上一次采样（按 PID）。
/// 第一次取数时 CPU 与 IO 显示「—」——这是老实话，不是 0。
/// </summary>
public static class ProcessStatsService
{
    private sealed record Previous(TimeSpan Cpu, ulong Io, DateTime At);

    private static readonly object Lock = new();
    private static Dictionary<int, Previous> _previous = new();

    /// <summary>上一轮展示的 CPU%（窗口太短时沿用，避免连点刷新把数字打成 0）。</summary>
    private static Dictionary<int, double> _lastShown = new();
    private static readonly Dictionary<int, (string Name, DateTime At)> InstallCache = new();

    public static (List<ProcessStatRow> Rows, string Note, bool HasBaseline) Sample(int max = 400)
    {
        var snapshot = ProcessCatalog.Snapshot(allowCache: false);
        var (connections, netNote) = NetTable.Snapshot();
        var now = DateTime.UtcNow;
        var cores = Math.Max(1, Environment.ProcessorCount);

        var rows = new List<ProcessStatRow>();
        var fresh = new Dictionary<int, Previous>();
        bool hasBaseline;

        lock (Lock)
        {
            hasBaseline = _previous.Count > 0;
            foreach (var process in snapshot.OrderBy(p => p.Pid))
            {
                if (rows.Count >= max) break;

                var path = process.Path;
                if (string.IsNullOrWhiteSpace(path) && process.Pid > 4)
                    path = ProcessNative.QueryImagePath(process.Pid);

                var decision = ForceKillPolicy.Evaluate(process.Pid, process.Name, path);
                var known = decision.Known;
                var row = new ProcessStatRow
                {
                    Pid = process.Pid,
                    ParentPid = process.ParentPid,
                    Name = process.Name,
                    Path = path,
                    Friendly = known.IsKnown ? known.FriendlyName : "",
                    Badge = known.Badge,
                    Kind = known.Kind.ToString(),
                    IsKnown = known.IsKnown,
                    IsThisTool = decision.IsThisTool,
                    IsSystem = known.Kind == ProcessKind.System || ForceKillPolicy.IsSystemFolderPath(path),
                    CanKill = decision.Allowed,
                    KillBlockReason = decision.Allowed ? null : decision.Reason,
                    KillWarning = decision.Warning,
                };

                // 连接数
                if (connections.TryGetValue(process.Pid, out var conn))
                {
                    row.Connections = conn.Total;
                    row.EstablishedConnections = conn.Established;
                }

                // CPU / 内存 / IO
                try
                {
                    using var proc = Process.GetProcessById(process.Pid);
                    row.MemoryMb = proc.WorkingSet64 / 1024.0 / 1024.0;
                    try
                    {
                        row.PrivateMb = proc.PrivateMemorySize64 / 1024.0 / 1024.0;
                    }
                    catch (Exception)
                    {
                        row.PrivateMb = 0;
                    }

                    TimeSpan cpu;
                    try
                    {
                        cpu = proc.TotalProcessorTime;
                    }
                    catch (Exception)
                    {
                        cpu = TimeSpan.Zero;
                        row.Accessible = false;
                    }

                    var io = ProcessNative.TryGetIoCounters(process.Pid);
                    var ioTotal = io.Ok ? io.Read + io.Write : 0UL;
                    fresh[process.Pid] = new Previous(cpu, ioTotal, now);

                    if (_previous.TryGetValue(process.Pid, out var prev))
                    {
                        // 采样窗口太短会把噪声放大成假数字（手动连点刷新时满核进程显示接近 0）。
                        // 短于 400ms 就沿用上一轮的展示值，不拿它当一次有效采样。
                        var seconds = (now - prev.At).TotalSeconds;
                        if (seconds < 0.4)
                        {
                            row.CpuPercent = _lastShown.TryGetValue(process.Pid, out var shown) ? shown : -1;
                        }
                        else
                        {
                            var cpuDelta = (cpu - prev.Cpu).TotalSeconds;
                            // 口径统一成「占整机」：除以逻辑核数，结果 0..100（与任务管理器一致）。
                            // 过去注释写「单核口径」却按整机算，还把上限放到 100*cores，自相矛盾。
                            row.CpuPercent = Math.Clamp(cpuDelta / seconds / cores * 100.0, 0, 100.0);
                            _lastShown[process.Pid] = row.CpuPercent;
                        }

                        if (io.Ok && ioTotal >= prev.Io)
                        {
                            var ioDelta = ioTotal - prev.Io;
                            // 读/写的比例拿不到，这里按总量记在「IO」列（界面写的是 磁盘/IO）
                            row.IoReadKbPerSec = ioDelta / 1024.0 / seconds;
                            row.IoWriteKbPerSec = 0;
                        }
                    }
                    else
                    {
                        row.CpuPercent = -1; // 没有基线：显示「—」
                    }
                }
                catch (Exception)
                {
                    row.Accessible = false;
                    row.CpuPercent = -1;
                }

                // 能不能卸载：靠 exe 路径去匹配已安装程序
                row.InstallName = MatchInstall(process.Pid, path);

                rows.Add(row);
            }

            _previous = fresh;
            // 进程没了就从「上一轮展示值」里摘掉，避免这个字典无限增长
            _lastShown = _lastShown.Where(kv => fresh.ContainsKey(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value);
        }

        var note = netNote;
        if (rows.Count == 0) note = "一个进程都没读到（可能被安全策略限制）。";
        else if (rows.Count >= max) note = Append(note, "进程太多，只列了前 " + max + " 个。");
        return (rows, note, hasBaseline);
    }

    /// <summary>按 exe 路径找它属于哪个已安装程序（找不到返回 null）。</summary>
    private static string? MatchInstall(int pid, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        lock (Lock)
        {
            if (InstallCache.TryGetValue(pid, out var hit) && (DateTime.UtcNow - hit.At).TotalMinutes < 5)
                return hit.Name.Length == 0 ? null : hit.Name;
        }

        var name = FindInstallName(path);
        lock (Lock)
        {
            if (InstallCache.Count > 2000) InstallCache.Clear();
            InstallCache[pid] = (name ?? "", DateTime.UtcNow);
        }
        return name;
    }

    private static string? FindInstallName(string exePath)
    {
        string full;
        try
        {
            full = Path.GetFullPath(exePath);
        }
        catch (Exception)
        {
            return null;
        }

        foreach (var entry in UninstallCatalog())
        {
            var location = entry.Location;
            if (string.IsNullOrWhiteSpace(location)) continue;
            try
            {
                var root = Path.GetFullPath(location).TrimEnd('\\');
                if (root.Length < 4) continue;
                if (full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return entry.Name;
            }
            catch (Exception)
            {
                // 路径怪就跳过这一条。
            }
        }
        return null;
    }

    private static readonly object CatalogLock = new();
    private static List<(string Name, string? Location)> _catalog = new();
    private static DateTime _catalogAt = DateTime.MinValue;

    /// <summary>已安装程序清单（5 分钟缓存，避免每 2 秒扫一次注册表）。</summary>
    private static List<(string Name, string? Location)> UninstallCatalog()
    {
        lock (CatalogLock)
        {
            if (_catalog.Count > 0 && (DateTime.UtcNow - _catalogAt).TotalMinutes < 5) return _catalog;

            var list = new List<(string, string?)>();
            try
            {
                var ctx = new Scan.ScanContext(deep: false, elevated: false);
                var probe = new Scan.UninstallCatalogScan();
                var result = probe.RunAsync(ctx, CancellationToken.None).GetAwaiter().GetResult();
                foreach (var item in result.Items)
                {
                    list.Add((item.DisplayName, item.Evidence.GetValueOrDefault("安装目录")));
                }
            }
            catch (Exception)
            {
                // 读不到就让「卸载」按钮不出现，不要紧。
            }

            _catalog = list;
            _catalogAt = DateTime.UtcNow;
            return list;
        }
    }

    private static string Append(string note, string line) => note.Length == 0 ? line : note + "；" + line;
}
