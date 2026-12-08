using WindowsCleaner.Core.Models;
using WindowsCleaner.Worker.Close;
using Xunit;

namespace WindowsCleaner.Tests;

/// <summary>
/// 「手动同时关闭」时序的单测。这是整个产品里最危险的一段代码，
/// 而这些失败分支没法用真进程复现（真的会留下被冻结的进程），
/// 所以必须靠可注入的假实现把每条路径钉死。
/// </summary>
public class CloseSequenceTests
{
    private sealed class FakeHandle : ICloseHandle
    {
        public FakeHandle(int pid, string name)
        {
            Pid = pid;
            Name = name;
        }

        public int Pid { get; }

        public string Name { get; }

        public bool Suspended { get; set; }

        public bool Terminated { get; set; }

        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeJob : IJobGuard
    {
        public List<int> Assigned { get; } = new();

        public bool TerminateAllCalled { get; private set; }

        public bool AssignSucceeds { get; set; } = true;

        public bool TryAssign(ICloseHandle handle)
        {
            if (AssignSucceeds) Assigned.Add(handle.Pid);
            return AssignSucceeds;
        }

        public void TerminateAll() => TerminateAllCalled = true;

        public void Dispose()
        {
        }
    }

    private sealed class FakeOps : IProcessOps
    {
        public List<string> Events { get; } = new();

        public HashSet<int> FailOpen { get; } = new();

        public HashSet<int> FailSuspend { get; } = new();

        public HashSet<int> FailVerify { get; } = new();

        public HashSet<int> SurviveTerminate { get; } = new();

        public Dictionary<int, FakeHandle> Handles { get; } = new();

        public List<ProcessFingerprint> SnapshotData { get; set; } = new();

        public FakeJob? Job { get; set; }

        public bool UseJob { get; set; }

        public (ICloseHandle? Handle, int Error) Open(int pid)
        {
            Events.Add("open:" + pid);
            if (FailOpen.Contains(pid)) return (null, 5);
            var handle = new FakeHandle(pid, "proc" + pid);
            Handles[pid] = handle;
            return (handle, 0);
        }

        public bool Suspend(ICloseHandle handle)
        {
            if (FailSuspend.Contains(handle.Pid))
            {
                Events.Add("suspend-failed:" + handle.Pid);
                return false;
            }
            ((FakeHandle)handle).Suspended = true;
            Events.Add("suspend:" + handle.Pid);
            return true;
        }

        public bool Resume(ICloseHandle handle)
        {
            ((FakeHandle)handle).Suspended = false;
            Events.Add("resume:" + handle.Pid);
            return true;
        }

        public bool Terminate(ICloseHandle handle)
        {
            // 关键不变量：终止之前必须已经挂起。
            if (!((FakeHandle)handle).Suspended) Events.Add("VIOLATION-terminate-without-suspend:" + handle.Pid);
            Events.Add("terminate:" + handle.Pid);
            if (!SurviveTerminate.Contains(handle.Pid)) ((FakeHandle)handle).Terminated = true;
            return true;
        }

        public bool WaitExit(ICloseHandle handle, int timeoutMs)
        {
            Events.Add("wait:" + handle.Pid);
            return ((FakeHandle)handle).Terminated;
        }

        public (bool AllSuspended, string Detail) VerifySuspended(int pid)
        {
            var suspended = Handles.TryGetValue(pid, out var handle) && handle.Suspended;
            if (FailVerify.Contains(pid)) return (false, "卡在 Running 状态");
            return (suspended, suspended ? "全部线程已挂起" : "仍有线程在跑");
        }

        public IReadOnlyList<ProcessFingerprint> Snapshot() => SnapshotData;

        public IJobGuard? TryCreateJob() => UseJob ? (Job ??= new FakeJob()) : null;
    }

    private static List<ProcessFingerprint> SnapshotOf(params int[] pids) =>
        pids.Select(p => new ProcessFingerprint(p, "proc" + p, @"C:\X\proc" + p + ".exe", null)).ToList();

    private static List<CloseTarget> Targets(params int[] pids) =>
        pids.Select(p => new CloseTarget(p, "proc" + p, @"C:\X\proc" + p + ".exe")).ToList();

    private static CloseSequence Sequence(FakeOps ops, List<int> delays) =>
        new(ops, (ms, _) =>
        {
            delays.Add(ms);
            return Task.CompletedTask;
        })
        { ReviveWindowMs = 5000, ExitTimeoutMs = 100 };

    [Fact]
    public async Task 有一个打不开就整组不执行()
    {
        var ops = new FakeOps();
        ops.FailOpen.Add(202);
        ops.SnapshotData = SnapshotOf(101, 202);
        var delays = new List<int>();

        var outcome = await Sequence(ops, delays).RunAsync("g1", Targets(101, 202));

        Assert.Equal(CloseStatus.AbortedOpenFailed, outcome.Status);
        Assert.Empty(outcome.ClosedPids);
        Assert.False(ops.Events.Any(e => e.StartsWith("suspend:", StringComparison.Ordinal)));
        Assert.False(ops.Events.Any(e => e.StartsWith("terminate:", StringComparison.Ordinal)));
        Assert.Contains("整组没有做任何关闭", outcome.Message);
        // 成功打开的那个句柄必须被释放，不能泄漏。
        Assert.True(ops.Handles[101].Disposed);
    }

    [Fact]
    public async Task 挂起失败要把已挂起的全部恢复()
    {
        var ops = new FakeOps();
        ops.FailSuspend.Add(202);
        ops.SnapshotData = SnapshotOf(101, 202);
        var delays = new List<int>();

        var outcome = await Sequence(ops, delays).RunAsync("g2", Targets(101, 202));

        Assert.Equal(CloseStatus.AbortedSuspendFailed, outcome.Status);
        Assert.False(ops.Handles[101].Suspended);
        Assert.Contains("resume:101", ops.Events);
        Assert.DoesNotContain(ops.Events, e => e.StartsWith("terminate:", StringComparison.Ordinal));
        Assert.Contains("恢复", outcome.Message);
    }

    [Fact]
    public async Task 全部挂起之前绝不终止任何进程()
    {
        var ops = new FakeOps();
        ops.SnapshotData = SnapshotOf(101, 202, 303);
        var delays = new List<int>();

        var outcome = await Sequence(ops, delays).RunAsync("g3", Targets(101, 202, 303));

        Assert.Equal(CloseStatus.Completed, outcome.Status);
        Assert.DoesNotContain(ops.Events, e => e.StartsWith("VIOLATION", StringComparison.Ordinal));

        var lastSuspendIndex = ops.Events.FindLastIndex(e => e.StartsWith("suspend:", StringComparison.Ordinal));
        var firstTerminateIndex = ops.Events.FindIndex(e => e.StartsWith("terminate:", StringComparison.Ordinal));
        Assert.True(lastSuspendIndex < firstTerminateIndex, "必须全部挂起之后才开始终止");
    }

    [Fact]
    public async Task 复查发现没挂住也要恢复并中止()
    {
        var ops = new FakeOps();
        ops.FailVerify.Add(202);
        ops.SnapshotData = SnapshotOf(101, 202);
        var delays = new List<int>();

        var outcome = await Sequence(ops, delays).RunAsync("g4", Targets(101, 202));

        Assert.Equal(CloseStatus.AbortedSuspendFailed, outcome.Status);
        Assert.Contains("resume:101", ops.Events);
        Assert.Contains("resume:202", ops.Events);
        Assert.DoesNotContain(ops.Events, e => e.StartsWith("terminate:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 成功后做五秒复查()
    {
        var ops = new FakeOps();
        ops.SnapshotData = SnapshotOf(101);
        var delays = new List<int>();

        var outcome = await Sequence(ops, delays).RunAsync("g5", Targets(101));

        Assert.Equal(CloseStatus.Completed, outcome.Status);
        Assert.True(outcome.ReviveCheckDone);
        Assert.Single(delays);
        Assert.Equal(5000, delays[0]);
        Assert.Empty(outcome.Revived);
    }

    [Fact]
    public async Task 复查发现复活时状态是Revived而不是成功()
    {
        var ops = new FakeOps();
        ops.SnapshotData = SnapshotOf(101);
        var delays = new List<int>();

        var sequence = new CloseSequence(ops, (ms, _) =>
        {
            delays.Add(ms);
            // 5 秒之后，同名同路径的新进程出现了。
            ops.SnapshotData = new List<ProcessFingerprint>(ops.SnapshotData)
            {
                new(999, "proc101", @"C:\X\proc101.exe", DateTimeOffset.Now),
            };
            return Task.CompletedTask;
        });

        var outcome = await sequence.RunAsync("g6", Targets(101));

        Assert.Equal(CloseStatus.Revived, outcome.Status);
        Assert.Single(outcome.Revived);
        Assert.Equal(999, outcome.Revived[0].Pid);
        Assert.Contains("重新拉起", outcome.Message);
    }

    [Fact]
    public async Task 同名不同路径不算复活()
    {
        var ops = new FakeOps();
        ops.SnapshotData = SnapshotOf(101);
        var sequence = new CloseSequence(ops, (_, _) =>
        {
            ops.SnapshotData = new List<ProcessFingerprint>(ops.SnapshotData)
            {
                new(999, "proc101", @"D:\Other\proc101.exe", DateTimeOffset.Now),
            };
            return Task.CompletedTask;
        });

        var outcome = await sequence.RunAsync("g7", Targets(101));
        Assert.Equal(CloseStatus.Completed, outcome.Status);
        Assert.Empty(outcome.Revived);
    }

    [Fact]
    public async Task 有进程没退出时报TerminateIncomplete()
    {
        var ops = new FakeOps();
        ops.SurviveTerminate.Add(101);
        ops.SnapshotData = SnapshotOf(101);
        var delays = new List<int>();

        var outcome = await Sequence(ops, delays).RunAsync("g8", Targets(101));

        Assert.Equal(CloseStatus.TerminateIncomplete, outcome.Status);
        Assert.Contains(101, outcome.SurvivingPids);
    }

    [Fact]
    public async Task 系统关键进程直接拒绝()
    {
        var ops = new FakeOps();
        var targets = new List<CloseTarget> { new(4, "System", null) };

        var outcome = await Sequence(ops, new List<int>()).RunAsync("g9", targets);

        Assert.Equal(CloseStatus.Refused, outcome.Status);
        Assert.Empty(ops.Events);
    }

    [Fact]
    public async Task 重复PID只处理一次()
    {
        var ops = new FakeOps();
        ops.SnapshotData = SnapshotOf(101);
        var targets = new List<CloseTarget>
        {
            new(101, "a", null), new(101, "a", null), new(101, "a", null),
        };

        await Sequence(ops, new List<int>()).RunAsync("g10", targets);

        Assert.Single(ops.Events.Where(e => e == "open:101"));
    }

    [Fact]
    public async Task Job对象可用时会加入但不影响主路径()
    {
        var ops = new FakeOps { UseJob = true };
        ops.SnapshotData = SnapshotOf(101, 202);
        var delays = new List<int>();

        var outcome = await Sequence(ops, delays).RunAsync("g11", Targets(101, 202));

        Assert.Equal(CloseStatus.Completed, outcome.Status);
        Assert.NotNull(ops.Job);
        Assert.Equal(2, ops.Job!.Assigned.Count);
        Assert.DoesNotContain(ops.Events, e => e.StartsWith("VIOLATION", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 进程不存在时给出明确拒绝而不是假装成功()
    {
        var ops = new FakeOps();
        var outcome = await Sequence(ops, new List<int>()).RunAsync("g12", new List<CloseTarget>());
        Assert.Equal(CloseStatus.Refused, outcome.Status);
        Assert.Contains("没有可关闭的进程", outcome.Message);
    }
}
