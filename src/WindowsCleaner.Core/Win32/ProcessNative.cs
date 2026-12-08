using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WindowsCleaner.Core.Win32;

/// <summary>进程相关的 P/Invoke。挂起走 ntdll 的 NtSuspendProcess（线程级 SuspendThread 作为备选在注释里说明）。</summary>
public static class ProcessNative
{
    public const uint PROCESS_TERMINATE = 0x0001;
    public const uint PROCESS_SUSPEND_RESUME = 0x0800;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint SYNCHRONIZE = 0x00100000;

    public const uint WAIT_OBJECT_0 = 0;
    public const uint WAIT_TIMEOUT = 0x102;
    public const uint WAIT_FAILED = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags,
        System.Text.StringBuilder lpExeName, ref uint lpdwSize);

    /// <summary>
    /// 只靠 OpenProcess + QueryFullProcessImageName 拿进程路径。
    /// WMI 被安全策略关掉、或进程不在 WMI 结果里时，这是最靠谱的兜底
    /// （只需要 PROCESS_QUERY_LIMITED_INFORMATION，比读 MainModule 宽容得多）。
    /// </summary>
    public static string? QueryImagePath(int pid)
    {
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new System.Text.StringBuilder(1024);
            uint size = 1024;
            if (!QueryFullProcessImageNameW(handle, 0, buffer, ref size)) return null;
            var path = buffer.ToString();
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr processHandle);

    // Job Object
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    /// <summary>打开进程用于「挂起 + 终止 + 查询」。失败时返回 null 并给出 Win32 错误码。</summary>
    public static (SafeProcessHandle? Handle, int Error) TryOpenForClose(int pid)
    {
        var access = PROCESS_SUSPEND_RESUME | PROCESS_TERMINATE | PROCESS_QUERY_INFORMATION;
        var handle = OpenProcess(access, false, pid);
        if (handle != IntPtr.Zero) return (new SafeProcessHandle(handle, true), 0);

        var error = Marshal.GetLastWin32Error();

        // 有些进程拒绝 PROCESS_QUERY_INFORMATION 但允许 LIMITED：那种情况仍然挂不起来，
        // 但我们把错误码换成「查询权限不足」以便文案说明，绝不降级成偷偷只终止。
        var limited = OpenProcess(PROCESS_SUSPEND_RESUME | PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (limited != IntPtr.Zero)
        {
            CloseHandle(limited);
            return (null, 5); // ERROR_ACCESS_DENIED：挂起权限被拒
        }

        return (null, error);
    }

    public static bool Suspend(SafeProcessHandle handle) => NtSuspendProcess(handle.DangerousGetHandle()) >= 0;

    public static bool Resume(SafeProcessHandle handle) => NtResumeProcess(handle.DangerousGetHandle()) >= 0;

    public static bool Terminate(SafeProcessHandle handle)
    {
        try
        {
            return TerminateProcess(handle.DangerousGetHandle(), 1);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool WaitExit(SafeProcessHandle handle, int milliseconds)
    {
        var result = WaitForSingleObject(handle.DangerousGetHandle(), (uint)Math.Max(0, milliseconds));
        return result == WAIT_OBJECT_0;
    }

    /// <summary>
    /// 为了「强制结束」打开进程：只要 TERMINATE + SYNCHRONIZE + 有限的查询权限。
    /// 比 <see cref="TryOpenForClose"/> 宽容——有些进程允许终止但不允许挂起。
    /// </summary>
    public static (SafeProcessHandle? Handle, int Error) TryOpenForTerminate(int pid)
    {
        var primary = PROCESS_TERMINATE | SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION;
        var handle = OpenProcess(primary, false, pid);
        if (handle != IntPtr.Zero) return (new SafeProcessHandle(handle, true), 0);
        var error = Marshal.GetLastWin32Error();

        var minimal = OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, false, pid);
        if (minimal != IntPtr.Zero) return (new SafeProcessHandle(minimal, true), 0);
        return (null, error);
    }

    /// <summary>
    /// 读进程的 IO 计数（读 / 写 / 其它 字节数）。
    /// 说明：Windows 把套接字也当文件句柄，所以这里统计的「IO」包含网络收发，
    /// 界面上不能只写「磁盘」——我们写「磁盘/IO」。
    /// </summary>
    public static (bool Ok, ulong Read, ulong Write, ulong Other) TryGetIoCounters(int pid)
    {
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return (false, 0, 0, 0);
        try
        {
            if (!GetProcessIoCounters(handle, out var counters)) return (false, 0, 0, 0);
            return (true, counters.ReadTransferCount, counters.WriteTransferCount, counters.OtherTransferCount);
        }
        catch (Exception)
        {
            return (false, 0, 0, 0);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS_NATIVE
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS_NATIVE counters);

    /// <summary>
    /// 线程级判定「这个进程真的被挂起了」：所有线程都处于 Wait + Suspended。
    /// 这是「先挂起再终止」能成立的关键证据，不能只看 API 返回值。
    /// </summary>
    public static (bool AllSuspended, int Total, int Suspended, string Detail) CheckSuspended(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var threads = process.Threads;
            var total = threads.Count;
            var suspended = 0;
            foreach (ProcessThread thread in threads)
            {
                if (thread.ThreadState == System.Diagnostics.ThreadState.Wait &&
                    thread.WaitReason == ThreadWaitReason.Suspended)
                {
                    suspended++;
                }
            }
            return (total > 0 && suspended == total, total, suspended, $"{suspended}/{total} 个线程已挂起");
        }
        catch (ArgumentException)
        {
            return (false, 0, 0, "进程已不存在");
        }
        catch (Exception ex)
        {
            return (false, 0, 0, "读线程状态失败：" + ex.Message);
        }
    }

    /// <summary>Job Object 只是「可用时更好」的保险：设置 KILL_ON_JOB_CLOSE，句柄一关整组必死。</summary>
    public sealed class KillOnCloseJob : IDisposable
    {
        private IntPtr _job;

        private KillOnCloseJob(IntPtr job) => _job = job;

        public static KillOnCloseJob? TryCreate()
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return null;

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size))
                {
                    CloseHandle(job);
                    return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            return new KillOnCloseJob(job);
        }

        /// <summary>加入作业。流氓软件常反作业对象，失败是常态，调用方必须能继续走挂起-终止。</summary>
        public bool TryAssign(SafeProcessHandle process)
        {
            if (_job == IntPtr.Zero) return false;
            try
            {
                return AssignProcessToJobObject(_job, process.DangerousGetHandle());
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void Terminate()
        {
            if (_job != IntPtr.Zero) TerminateJobObject(_job, 1);
        }

        public int HandleValue => _job.ToInt32();

        public void Dispose()
        {
            if (_job != IntPtr.Zero)
            {
                CloseHandle(_job);
                _job = IntPtr.Zero;
            }
        }
    }
}
