using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Wmi;

namespace WindowsCleaner.Worker.Analyze;

/// <summary>观测到一个进程变化。</summary>
public sealed record ProcessEvent(DateTimeOffset At, string Kind, int Pid, int ParentPid, string Name, string? Path)
{
    public string KindText => Kind == "start" ? "启动" : "结束";
}

/// <summary>「一个结束后另一个马上起来」的相关性。</summary>
public sealed record RevivalHint(string Name, DateTimeOffset StoppedAt, DateTimeOffset StartedAt, int IntervalMs, int OldPid, int NewPid)
{
    public string Text => $"{Name} 在 {IntervalMs} 毫秒内被重新拉起（旧 PID {OldPid} → 新 PID {NewPid}）";
}

public sealed class ObservationReport
{
    public int Seconds { get; set; }

    public string Source { get; set; } = "";

    public string Note { get; set; } = "";

    public List<ProcessEvent> Events { get; set; } = new();

    public List<RevivalHint> Hints { get; set; } = new();

    public bool NothingObserved => Events.Count == 0;

    public string Summary => NothingObserved
        ? $"观测了 {Seconds} 秒，没有观察到任何进程启动或结束"
        : $"观测了 {Seconds} 秒，记录 {Events.Count} 次进程变化，命中 {Hints.Count} 条「关了又被拉起来」的相关性";
}

/// <summary>
/// 有限的动态观测（任务书 3.2.5 第 3 条）。**只在用户主动点「分析互拉关系」时运行**。
///
/// 诚实说明：内核 ETW（Microsoft-Windows-Kernel-Process）需要管理员权限，
/// 而本工具的 Worker 以标准用户常驻、Elevator 是短生命周期的，
/// 所以未提权时用 WMI 进程事件（WITHIN 2 的实例创建/删除事件）做轮询观测。
/// 轮询会漏掉活不到 2 秒的进程——这一点会原样写在报告的 Source/Note 里，
/// 不假装自己看到了全部。
/// </summary>
public static class DynamicObserver
{
    public static async Task<ObservationReport> ObserveAsync(int seconds, CancellationToken ct)
    {
        seconds = Math.Clamp(seconds, 5, 120);
        var report = new ObservationReport
        {
            Seconds = seconds,
            Source = WindowsCleaner.Core.Win32.Token.IsElevated ? "WMI 进程事件（已提权）" : "WMI 进程事件（标准用户，轮询 2 秒）",
        };

        var events = new ConcurrentQueue<ProcessEvent>();
        var watchers = new List<ManagementEventWatcher>();

        try
        {
            watchers.Add(CreateWatcher("__InstanceCreationEvent", "start", events, ct));
            watchers.Add(CreateWatcher("__InstanceDeletionEvent", "stop", events, ct));
        }
        catch (Exception ex)
        {
            report.Note = "WMI 事件订阅失败：" + ex.Message;
            return report;
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var watcher in watchers)
            {
                try
                {
                    watcher.Stop();
                    watcher.Dispose();
                }
                catch (Exception)
                {
                    // 停止时的异常不影响已有结果。
                }
            }
        }

        var ordered = events.OrderBy(e => e.At).ToList();
        report.Events = ordered;
        report.Hints = DetectRevivals(ordered);
        if (report.Note.Length == 0)
        {
            report.Note = "WMI 轮询间隔 2 秒，活不到 2 秒的进程不会出现在这里；内核 ETW 需要管理员权限，本次没有使用。";
        }
        return report;
    }

    private static ManagementEventWatcher CreateWatcher(string eventClass, string kind, ConcurrentQueue<ProcessEvent> sink, CancellationToken ct)
    {
        var scope = new ManagementScope(@"root\CIMV2");
        scope.Connect();
        var query = new WqlEventQuery(eventClass, TimeSpan.FromSeconds(2),
            "TargetInstance ISA 'Win32_Process'");
        var watcher = new ManagementEventWatcher(scope, query);
        watcher.EventArrived += (_, args) =>
        {
            try
            {
                using var target = args.NewEvent["TargetInstance"] as ManagementBaseObject;
                if (target is null) return;
                var pid = SafeInt(target["ProcessId"]);
                var parent = SafeInt(target["ParentProcessId"]);
                var name = target["Name"] as string ?? "";
                var path = target["ExecutablePath"] as string;
                sink.Enqueue(new ProcessEvent(DateTimeOffset.Now, kind, pid, parent, name, path));
            }
            catch (Exception)
            {
                // 单条事件解析失败就丢掉。
            }
        };
        watcher.Start();
        ct.Register(() =>
        {
            try
            {
                watcher.Stop();
            }
            catch (Exception)
            {
                // 已停止。
            }
        });
        return watcher;
    }

    private static int SafeInt(object? value)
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

    /// <summary>
    /// 相关性判定：同一个进程名在「结束」后 5 秒内又出现「启动」。
    /// 这是「一个把另一个拉起来」可观测的最强静态证据，时间窗口刻意放宽到 5 秒。
    /// </summary>
    public static List<RevivalHint> DetectRevivals(IReadOnlyList<ProcessEvent> events)
    {
        var hints = new List<RevivalHint>();
        var stops = events.Where(e => e.Kind == "stop").ToList();
        var starts = events.Where(e => e.Kind == "start").ToList();

        foreach (var stop in stops)
        {
            var match = starts
                .Where(s => s.At > stop.At && (s.At - stop.At).TotalMilliseconds <= 5000)
                .Where(s => string.Equals(s.Name, stop.Name, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s.At)
                .FirstOrDefault();
            if (match is null) continue;

            hints.Add(new RevivalHint(stop.Name, stop.At, match.At, (int)(match.At - stop.At).TotalMilliseconds, stop.Pid, match.Pid));
        }

        return hints;
    }

    /// <summary>把观测结果转成一段人能读的说明（UI 的「动态观测」页直接用）。</summary>
    public static string Render(ObservationReport report)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(report.Summary);
        sb.AppendLine("观测方式：" + report.Source);
        if (report.Note.Length > 0) sb.AppendLine("说明：" + report.Note);
        if (report.Hints.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("检测到「关了又被拉起来」：");
            foreach (var hint in report.Hints) sb.AppendLine("  · " + hint.Text);
        }
        if (report.Events.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("进程变化明细（最多 200 条）：");
            foreach (var e in report.Events.Take(200))
                sb.AppendLine($"  {e.At:HH:mm:ss} {e.KindText} {e.Name}({e.Pid}) 父进程 {e.ParentPid}");
        }
        return sb.ToString();
    }

    /// <summary>进程快照差值：给「5 秒复查」与复活链检查复用。</summary>
    public static List<ProcInfo> NewSince(IReadOnlyCollection<ProcessFingerprint> before, out List<ProcInfo> disappeared)
    {
        var now = ProcessCatalog.Snapshot(allowCache: false);
        var beforeKeys = new HashSet<string>(before.Select(f => Key(f.Name, f.Path)), StringComparer.OrdinalIgnoreCase);
        var nowKeys = new HashSet<string>(now.Select(p => Key(p.Name, p.Path)), StringComparer.OrdinalIgnoreCase);

        var newOnes = now.Where(p => !beforeKeys.Contains(Key(p.Name, p.Path))).ToList();
        disappeared = before.Where(f => !nowKeys.Contains(Key(f.Name, f.Path)))
            .Select(f => new ProcInfo(f.Pid, 0, f.Name, f.Path, null, f.StartedAt))
            .ToList();
        return newOnes;
    }

    public static string Key(string name, string? path) => (name ?? "").ToLowerInvariant() + "|" + (path ?? "").ToLowerInvariant();
}
