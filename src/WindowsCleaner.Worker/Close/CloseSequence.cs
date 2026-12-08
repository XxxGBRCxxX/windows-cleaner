using WindowsCleaner.Core.Models;

namespace WindowsCleaner.Worker.Close;

/// <summary>一个已打开的进程句柄（真实实现包 SafeProcessHandle，测试实现包一个假对象）。</summary>
public interface ICloseHandle : IDisposable
{
    int Pid { get; }

    string Name { get; }
}

/// <summary>
/// 「手动同时关闭」需要的全部系统能力。抽成接口是为了让时序（这才是安全关键的部分）
/// 能脱离真实进程做单测——线上的失败分支没法用真进程复现。
/// </summary>
public interface IProcessOps
{
    (ICloseHandle? Handle, int Error) Open(int pid);

    bool Suspend(ICloseHandle handle);

    bool Resume(ICloseHandle handle);

    bool Terminate(ICloseHandle handle);

    bool WaitExit(ICloseHandle handle, int timeoutMs);

    (bool AllSuspended, string Detail) VerifySuspended(int pid);

    IReadOnlyList<ProcessFingerprint> Snapshot();

    /// <summary>Job Object 只是可用时的优化：拿不到就返回 null，不影响主路径。</summary>
    IJobGuard? TryCreateJob();
}

/// <summary>Job Object 的抽象（设置了 KILL_ON_JOB_CLOSE 的作业）。</summary>
public interface IJobGuard : IDisposable
{
    bool TryAssign(ICloseHandle handle);

    void TerminateAll();
}

public sealed record CloseTarget(int Pid, string Name, string? Path);

/// <summary>一次「同时关闭」的结果。UI 只允许按这个结构如实展示。</summary>
public sealed class CloseOutcome
{
    public CloseStatus Status { get; set; } = CloseStatus.Refused;

    public string Message { get; set; } = "";

    public List<string> Steps { get; set; } = new();

    public List<int> ClosedPids { get; set; } = new();

    public List<int> SurvivingPids { get; set; } = new();

    public List<ProcessFingerprint> Revived { get; set; } = new();

    public bool ReviveCheckDone { get; set; }

    public long ElapsedMs { get; set; }

    public string GroupId { get; set; } = "";

    /// <summary>为 true 时 UI 必须提示「关闭进程不等于卸载，持久化项还在」。</summary>
    public bool PersistenceStillExistsHint => Status is CloseStatus.Completed or CloseStatus.Revived or CloseStatus.TerminateIncomplete;

    public string StatusText => Status switch
    {
        CloseStatus.Completed => "已同时关闭",
        CloseStatus.AbortedOpenFailed => "中止（有进程打不开）",
        CloseStatus.AbortedSuspendFailed => "中止（挂起失败，已全部恢复）",
        CloseStatus.TerminateIncomplete => "部分进程没有退出",
        CloseStatus.Revived => "关闭后又被拉起",
        CloseStatus.Refused => "未执行",
        _ => Status.ToString(),
    };
}

/// <summary>
/// 「手动同时关闭」的时序（任务书 3.3.3）。顺序是死的：
/// 打开全部 → 全部挂起并验证 → 全部终止 → 等退出 → 5 秒复查。
///
/// 三条硬约束（任何一条被破坏，看门狗就会把进程拉回来，或者把用户坑在半关状态）：
/// 1）**任一进程打不开就整组中止**，不出现「关了一半」；
/// 2）**挂起失败要把已挂起的全部恢复**，不留下被冻结的进程；
/// 3）**全部确认挂起之后才允许终止**，绝不连续 TerminateProcess。
/// </summary>
public sealed class CloseSequence
{
    private readonly IProcessOps _ops;
    private readonly Func<int, CancellationToken, Task> _delay;

    public CloseSequence(IProcessOps ops, Func<int, CancellationToken, Task>? delay = null)
    {
        _ops = ops;
        _delay = delay ?? ((ms, ct) => Task.Delay(ms, ct));
    }

    /// <summary>复查窗口：任务书要求「5 秒内」。</summary>
    public int ReviveWindowMs { get; init; } = 5000;

    /// <summary>每个进程终止后等待退出的上限。</summary>
    public int ExitTimeoutMs { get; init; } = 2000;

    public async Task<CloseOutcome> RunAsync(string groupId, IReadOnlyList<CloseTarget> targets, CancellationToken ct = default)
    {
        var outcome = new CloseOutcome { GroupId = groupId };
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var list = targets
            .Where(t => t.Pid > 4 && t.Pid != Environment.ProcessId)
            .GroupBy(t => t.Pid)
            .Select(g => g.First())
            .ToList();

        if (list.Count == 0)
        {
            outcome.Status = CloseStatus.Refused;
            outcome.Message = "这一组里没有可关闭的进程（可能是系统进程或已经退出）。";
            return outcome;
        }

        foreach (var target in list)
        {
            if (WindowsCleaner.Core.Rules.CriticalWhiteList.IsCriticalProcess(target.Name))
            {
                outcome.Status = CloseStatus.Refused;
                outcome.Message = "这一组里有系统关键进程（" + target.Name + "），本工具不会关闭它。";
                outcome.Steps.Add("拒绝：命中系统关键进程白名单");
                return outcome;
            }
        }

        var before = _ops.Snapshot();

        // ── 第二步：逐个打开。任一失败 → 全部关掉，一个都不动。
        var handles = new List<ICloseHandle>();
        foreach (var target in list)
        {
            var (handle, error) = _ops.Open(target.Pid);
            if (handle is null)
            {
                foreach (var h in handles) h.Dispose();
                outcome.Status = CloseStatus.AbortedOpenFailed;
                outcome.Message = $"进程 {target.Name}（PID {target.Pid}）打不开，整组没有做任何关闭。建议：重启进入安全模式后再处理。";
                outcome.Steps.Add($"打开 {target.Name}({target.Pid}) 失败，Win32 错误码 {error}");
                outcome.Steps.Add("按规则中止：不做部分关闭");
                sw.Stop();
                outcome.ElapsedMs = sw.ElapsedMilliseconds;
                return outcome;
            }
            handles.Add(handle);
            outcome.Steps.Add($"打开 {target.Name}({target.Pid}) 成功");
        }

        using var job = _ops.TryCreateJob();
        var assigned = 0;
        if (job is not null)
        {
            foreach (var handle in handles)
            {
                if (job.TryAssign(handle)) assigned++;
            }
            outcome.Steps.Add(assigned == handles.Count
                ? "全部进程已加入 Job Object（句柄关闭即终止）"
                : $"只有 {assigned}/{handles.Count} 个进程允许加入 Job Object（流氓软件常反作业对象，不勉强）");
        }

        try
        {
            // ── 第三步：逐个挂起，并验证线程状态。
            var suspended = new List<ICloseHandle>();
            foreach (var handle in handles)
            {
                if (!_ops.Suspend(handle))
                {
                    ResumeAll(suspended, outcome);
                    outcome.Status = CloseStatus.AbortedSuspendFailed;
                    outcome.Message = $"挂起 {handle.Name}（PID {handle.Pid}）失败，已经把所有挂起的进程恢复原状，这一组没有被关闭。";
                    sw.Stop();
                    outcome.ElapsedMs = sw.ElapsedMilliseconds;
                    return outcome;
                }
                suspended.Add(handle);
                outcome.Steps.Add($"挂起 {handle.Name}({handle.Pid})");
            }

            // 全部挂起之后再统一验证一遍：逐个挂起时，后面挂起的过程中前面那个可能已经被看门狗唤醒。
            foreach (var handle in handles)
            {
                var (allSuspended, detail) = _ops.VerifySuspended(handle.Pid);
                if (!allSuspended)
                {
                    ResumeAll(suspended, outcome);
                    outcome.Status = CloseStatus.AbortedSuspendFailed;
                    outcome.Message = $"复查发现 {handle.Name}（PID {handle.Pid}）没有完全挂起（{detail}），已经恢复所有已挂起的进程。";
                    sw.Stop();
                    outcome.ElapsedMs = sw.ElapsedMilliseconds;
                    return outcome;
                }
                outcome.Steps.Add($"确认 {handle.Name}({handle.Pid}) 全部线程已挂起：{detail}");
            }

            // ── 第四步：确认都挂起了，才统一终止。
            foreach (var handle in handles)
            {
                var ok = _ops.Terminate(handle);
                outcome.Steps.Add((ok ? "终止 " : "终止失败 ") + $"{handle.Name}({handle.Pid})");
            }

            // ── 第五步：等退出。
            foreach (var handle in handles)
            {
                if (_ops.WaitExit(handle, ExitTimeoutMs))
                {
                    outcome.ClosedPids.Add(handle.Pid);
                }
                else
                {
                    outcome.SurvivingPids.Add(handle.Pid);
                    outcome.Steps.Add($"{handle.Name}({handle.Pid}) 在 {ExitTimeoutMs} 毫秒内没有退出");
                }
            }

            if (job is not null && outcome.SurvivingPids.Count > 0)
            {
                job.TerminateAll();
                outcome.Steps.Add("对未退出的进程触发 Job Object 终止（保险措施）");
            }
        }
        finally
        {
            foreach (var handle in handles) handle.Dispose();
        }

        // ── 第六步：5 秒复查。
        await _delay(ReviveWindowMs, ct).ConfigureAwait(false);
        var closedFingerprints = before.Where(f => outcome.ClosedPids.Contains(f.Pid)).ToList();
        var after = _ops.Snapshot();
        outcome.ReviveCheckDone = true;

        foreach (var fingerprint in closedFingerprints)
        {
            var revived = after.FirstOrDefault(p =>
                p.Pid != fingerprint.Pid &&
                string.Equals(p.Name, fingerprint.Name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.Path ?? "", fingerprint.Path ?? "", StringComparison.OrdinalIgnoreCase));
            if (revived is not null) outcome.Revived.Add(revived);
        }

        sw.Stop();
        outcome.ElapsedMs = sw.ElapsedMilliseconds;

        if (outcome.Revived.Count > 0)
        {
            outcome.Status = CloseStatus.Revived;
            outcome.Message = $"进程已经被关闭，但 {ReviveWindowMs / 1000} 秒内检测到它们被重新拉起（" +
                              string.Join("、", outcome.Revived.Select(r => r.Name + "(" + r.Pid + ")")) +
                              "）。这说明还有没清掉的持久化机制。";
            outcome.Steps.Add("5 秒复查：发现复活，转复活链检查");
            return outcome;
        }

        if (outcome.SurvivingPids.Count > 0)
        {
            outcome.Status = CloseStatus.TerminateIncomplete;
            outcome.Message = $"有 {outcome.SurvivingPids.Count} 个进程没有退出（" +
                              string.Join(", ", outcome.SurvivingPids) + "），其它进程已关闭。";
            return outcome;
        }

        outcome.Status = CloseStatus.Completed;
        outcome.Message = $"已同时关闭 {outcome.ClosedPids.Count} 个进程，{ReviveWindowMs / 1000} 秒内没有发现它们被重新拉起。" +
                          "注意：这只关闭了进程，启动项/计划任务/服务仍然存在，重启后可能还会起来。";
        outcome.Steps.Add("5 秒复查：没有发现复活");
        return outcome;
    }

    private void ResumeAll(List<ICloseHandle> suspended, CloseOutcome outcome)
    {
        for (var i = suspended.Count - 1; i >= 0; i--)
        {
            var handle = suspended[i];
            var ok = _ops.Resume(handle);
            outcome.Steps.Add((ok ? "恢复 " : "恢复失败 ") + $"{handle.Name}({handle.Pid})");
        }
    }
}
