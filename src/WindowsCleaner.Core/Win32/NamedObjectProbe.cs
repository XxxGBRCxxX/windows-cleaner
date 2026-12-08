using System.Runtime.InteropServices;

namespace WindowsCleaner.Core.Win32;

/// <summary>
/// 命名对象探测（共享互斥体 / 事件 / 信号量）。
/// 做法：枚举系统句柄表 → 只保留候选进程的句柄 → 复制到本进程 → 先问「类型」再问「名字」。
/// 先问类型是关键：对某些句柄类型（例如同步命名管道）直接问名字会永久阻塞，
/// 按类型过滤只对 Mutant/Event/Semaphore 取名字就绕开了这个坑。
/// 非管理员只能复制「同用户」进程的句柄，跨用户的一律跳过——这一点会写进取证说明。
/// </summary>
public static class NamedObjectProbe
{
    private const int SystemExtendedHandleInformation = 64;
    private const int ObjectNameInformation = 1;
    private const int ObjectTypeInformation = 2;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);

    private const uint PROCESS_DUP_HANDLE = 0x0040;
    private const uint DUPLICATE_SAME_ACCESS = 0x00000002;

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int length, out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryObject(IntPtr handle, int infoClass, IntPtr info, int length, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(IntPtr srcProcess, IntPtr srcHandle, IntPtr targetProcess,
        out IntPtr targetHandle, uint access, bool inherit, uint options);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX
    {
        public IntPtr Object;
        public IntPtr UniqueProcessId;
        public IntPtr HandleValue;
        public uint GrantedAccess;
        public ushort CreatorBacktraceIndex;
        public ushort ObjectTypeIndex;
        public uint HandleAttributes;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    public sealed record NamedObject(string Name, string Type, int Pid);

    /// <summary>
    /// 找出这些 PID 之间共享的命名对象。任何一步失败都返回已拿到的部分 + 说明，
    /// 不抛异常（探测失败不能把整个「互拉分析」打死）。
    /// </summary>
    public static (List<NamedObject> Objects, string Note) Probe(IReadOnlyCollection<int> pids, int budgetMs = 4000)
    {
        var found = new List<NamedObject>();
        var note = "";
        if (pids.Count == 0) return (found, note);

        var wanted = new HashSet<int>(pids);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var entries = ReadHandleTable(out var readNote);
        if (entries.Count == 0) return (found, readNote);

        var processHandles = new Dictionary<int, IntPtr>();
        var me = GetCurrentProcess();

        try
        {
            foreach (var entry in entries)
            {
                if (stopwatch.ElapsedMilliseconds > budgetMs)
                {
                    note = "命名对象探测达到时间预算（" + budgetMs + " 毫秒），结果不完整";
                    break;
                }

                var pid = entry.UniqueProcessId.ToInt32();
                if (!wanted.Contains(pid)) continue;

                if (!processHandles.TryGetValue(pid, out var sourceProcess))
                {
                    sourceProcess = OpenProcess(PROCESS_DUP_HANDLE, false, pid);
                    processHandles[pid] = sourceProcess;
                    if (sourceProcess == IntPtr.Zero) continue;
                }

                if (!DuplicateHandle(sourceProcess, entry.HandleValue, me, out var dup, 0, false, DUPLICATE_SAME_ACCESS))
                    continue;

                try
                {
                    var type = QueryTypeName(dup);
                    if (type is not ("Mutant" or "Event" or "Semaphore")) continue;

                    var name = QueryObjectName(dup);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (name.StartsWith(@"\RPC Control\", StringComparison.OrdinalIgnoreCase)) continue;

                    found.Add(new NamedObject(name, type, pid));
                }
                finally
                {
                    CloseHandle(dup);
                }
            }
        }
        finally
        {
            foreach (var handle in processHandles.Values)
            {
                if (handle != IntPtr.Zero) CloseHandle(handle);
            }
        }

        return (found, note);
    }

    private static List<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX> ReadHandleTable(out string note)
    {
        note = "";
        var size = 1 << 20;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, size, out var needed);
                if (status == StatusInfoLengthMismatch || status == StatusBufferOverflow)
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                    size = Math.Max(needed + (1 << 16), size * 2);
                    continue;
                }
                if (status < 0)
                {
                    note = "枚举系统句柄表失败（NTSTATUS 0x" + status.ToString("X8") + "）";
                    return new List<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>();
                }

                var count = Marshal.ReadIntPtr(buffer).ToInt64();
                var entrySize = Marshal.SizeOf<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>();
                var list = new List<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>();
                var limit = Math.Min(count, (size - IntPtr.Size) / entrySize);
                var cursor = buffer + IntPtr.Size;
                for (var i = 0; i < limit; i++)
                {
                    var entry = Marshal.PtrToStructure<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>(cursor);
                    list.Add(entry);
                    cursor += entrySize;
                }
                return list;
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            }
        }

        note = "系统句柄表反复变大，放弃读取";
        return new List<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>();
    }

    private static string QueryTypeName(IntPtr handle)
    {
        var buffer = Marshal.AllocHGlobal(1024);
        try
        {
            var status = NtQueryObject(handle, ObjectTypeInformation, buffer, 1024, out _);
            if (status < 0) return "";
            var us = Marshal.PtrToStructure<UNICODE_STRING>(buffer);
            return us.Buffer == IntPtr.Zero ? "" : Marshal.PtrToStringUni(us.Buffer, us.Length / 2) ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string QueryObjectName(IntPtr handle)
    {
        var size = 4096;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var status = NtQueryObject(handle, ObjectNameInformation, buffer, size, out var needed);
            if (status == StatusInfoLengthMismatch && needed > size)
            {
                Marshal.FreeHGlobal(buffer);
                size = needed;
                buffer = Marshal.AllocHGlobal(size);
                status = NtQueryObject(handle, ObjectNameInformation, buffer, size, out _);
            }
            if (status < 0) return "";
            var us = Marshal.PtrToStructure<UNICODE_STRING>(buffer);
            return us.Buffer == IntPtr.Zero ? "" : Marshal.PtrToStringUni(us.Buffer, us.Length / 2) ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
