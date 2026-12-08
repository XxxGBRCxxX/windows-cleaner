using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Win32;
using WindowsCleaner.Core.Wmi;

namespace WindowsCleaner.Worker.Close;

/// <summary>真实的进程操作实现（挂起走 NtSuspendProcess，验证走线程状态）。</summary>
public sealed class RealProcessOps : IProcessOps
{
    private readonly Dictionary<int, string> _names = new();

    public (ICloseHandle? Handle, int Error) Open(int pid)
    {
        var (handle, error) = ProcessNative.TryOpenForClose(pid);
        if (handle is null) return (null, error);

        var name = "";
        try
        {
            using var process = Process.GetProcessById(pid);
            name = process.ProcessName + ".exe";
        }
        catch (Exception)
        {
            name = "pid-" + pid;
        }
        _names[pid] = name;
        return (new RealHandle(pid, name, handle), 0);
    }

    public bool Suspend(ICloseHandle handle) => handle is RealHandle real && ProcessNative.Suspend(real.SafeHandle);

    public bool Resume(ICloseHandle handle) => handle is RealHandle real && ProcessNative.Resume(real.SafeHandle);

    public bool Terminate(ICloseHandle handle) => handle is RealHandle real && ProcessNative.Terminate(real.SafeHandle);

    public bool WaitExit(ICloseHandle handle, int timeoutMs) => handle is RealHandle real && ProcessNative.WaitExit(real.SafeHandle, timeoutMs);

    public (bool AllSuspended, string Detail) VerifySuspended(int pid)
    {
        var (ok, total, suspended, detail) = ProcessNative.CheckSuspended(pid);
        return (ok, total == 0 ? detail + "（" + total + " 个线程）" : detail);
    }

    public IReadOnlyList<ProcessFingerprint> Snapshot() =>
        ProcessCatalog.Snapshot(allowCache: false)
            .Select(p => new ProcessFingerprint(p.Pid, p.Name, p.Path, p.StartedAt))
            .ToList();

    public IJobGuard? TryCreateJob()
    {
        var job = ProcessNative.KillOnCloseJob.TryCreate();
        return job is null ? null : new RealJob(job);
    }

    private sealed class RealHandle : ICloseHandle
    {
        public RealHandle(int pid, string name, SafeProcessHandle handle)
        {
            Pid = pid;
            Name = name;
            SafeHandle = handle;
        }

        public int Pid { get; }

        public string Name { get; }

        public SafeProcessHandle SafeHandle { get; }

        public void Dispose() => SafeHandle.Dispose();
    }

    private sealed class RealJob : IJobGuard
    {
        private readonly ProcessNative.KillOnCloseJob _job;

        public RealJob(ProcessNative.KillOnCloseJob job) => _job = job;

        public bool TryAssign(ICloseHandle handle) => handle is RealHandle real && _job.TryAssign(real.SafeHandle);

        public void TerminateAll() => _job.Terminate();

        public void Dispose() => _job.Dispose();
    }
}
