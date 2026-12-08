using System.Net;
using System.Runtime.InteropServices;

namespace WindowsCleaner.Core.Win32;

/// <summary>
/// 每个进程的 TCP/UDP 连接数（网络活动的「看得见」的部分）。
///
/// 说明一句实话：**单个进程的实时网速需要内核 ETW（Microsoft-Windows-Kernel-Network）**，
/// 而且要常驻采集。本工具的 Worker 虽然默认随界面提权，但不想为此塞进一个 ETW 会话
/// （开销大、容易被安全软件盯上）。所以这里给的是「连接数」——
/// 对判断「这个进程正在外联吗」已经够用，界面上也如实写「网络连接」而不是「网速」。
/// </summary>
public static class NetTable
{
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;
    private const int UdpTableOwnerPid = 1;
    private const uint ErrorInsufficientBuffer = 122;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder,
        int ulAf, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int pdwSize, bool bOrder,
        int ulAf, int tableClass, uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] RemoteAddr;
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDPROW_OWNER_PID
    {
        public uint LocalAddr;
        public uint LocalPort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        public uint OwningPid;
    }

    /// <summary>一个进程的连接统计。</summary>
    public sealed record ConnectionCount(int Established, int Listening, int Udp)
    {
        public int Total => Established + Listening + Udp;
    }

    /// <summary>
    /// 统计所有进程的连接数。返回 pid → 统计；某张表读失败时在 note 里留话，
    /// 界面据此显示「—」而不是假装的 0。
    /// </summary>
    public static (Dictionary<int, ConnectionCount> Map, string Note) Snapshot()
    {
        var established = new Dictionary<int, int>();
        var listening = new Dictionary<int, int>();
        var udp = new Dictionary<int, int>();
        var notes = new List<string>();
        var totals = new List<(string Table, int Rows)>();

        ReadTcp(AfInet, established, listening, notes, totals, "TCP/IPv4");
        ReadTcp(AfInet6, established, listening, notes, totals, "TCP/IPv6");
        ReadUdp(AfInet, udp, notes, totals, "UDP/IPv4");
        ReadUdp(AfInet6, udp, notes, totals, "UDP/IPv6");

        var map = new Dictionary<int, ConnectionCount>();
        foreach (var pid in established.Keys.Union(listening.Keys).Union(udp.Keys))
        {
            map[pid] = new ConnectionCount(
                established.GetValueOrDefault(pid),
                listening.GetValueOrDefault(pid),
                udp.GetValueOrDefault(pid));
        }

        var note = string.Join("；", notes);
        if (map.Count == 0 && note.Length == 0)
        {
            note = "连接表里没有条目（总共 " + totals.Sum(t => t.Rows) + " 行），可能是本机环境限制了网络表读取。";
        }

        return (map, note);
    }

    private static void ReadTcp(int af, Dictionary<int, int> established, Dictionary<int, int> listening,
        List<string> notes, List<(string, int)> totals, string label)
    {
        var size = 0;
        var first = GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, TcpTableOwnerPidAll, 0);
        if (first != ErrorInsufficientBuffer && first != 0)
        {
            notes.Add(label + " 查询失败（" + first + "）");
            return;
        }
        if (size <= 0)
        {
            totals.Add((label, 0));
            return;
        }

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var result = GetExtendedTcpTable(buffer, ref size, false, af, TcpTableOwnerPidAll, 0);
            if (result != 0)
            {
                notes.Add(label + " 读取失败（" + result + "）");
                return;
            }

            var count = Marshal.ReadInt32(buffer);
            totals.Add((label, count));

            var rowSize = af == AfInet
                ? Marshal.SizeOf<MIB_TCPROW_OWNER_PID>()
                : Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>();
            var cursor = buffer + 4;

            for (var i = 0; i < count; i++)
            {
                uint state;
                int pid;
                if (af == AfInet)
                {
                    var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(cursor);
                    state = row.State;
                    pid = (int)row.OwningPid;
                }
                else
                {
                    var row = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(cursor);
                    state = row.State;
                    pid = (int)row.OwningPid;
                }

                if (pid > 0)
                {
                    // MIB_TCP_STATE: 2 = Listen, 5 = Established
                    if (state == 2) listening[pid] = listening.GetValueOrDefault(pid) + 1;
                    else if (state == 5) established[pid] = established.GetValueOrDefault(pid) + 1;
                }

                cursor += rowSize;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void ReadUdp(int af, Dictionary<int, int> udp, List<string> notes,
        List<(string, int)> totals, string label)
    {
        var size = 0;
        var first = GetExtendedUdpTable(IntPtr.Zero, ref size, false, af, UdpTableOwnerPid, 0);
        if (first != ErrorInsufficientBuffer && first != 0)
        {
            notes.Add(label + " 查询失败（" + first + "）");
            return;
        }
        if (size <= 0)
        {
            totals.Add((label, 0));
            return;
        }

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var result = GetExtendedUdpTable(buffer, ref size, false, af, UdpTableOwnerPid, 0);
            if (result != 0)
            {
                notes.Add(label + " 读取失败（" + result + "）");
                return;
            }

            var count = Marshal.ReadInt32(buffer);
            totals.Add((label, count));

            var rowSize = af == AfInet
                ? Marshal.SizeOf<MIB_UDPROW_OWNER_PID>()
                : Marshal.SizeOf<MIB_UDP6ROW_OWNER_PID>();
            var cursor = buffer + 4;

            for (var i = 0; i < count; i++)
            {
                var pid = af == AfInet
                    ? (int)Marshal.PtrToStructure<MIB_UDPROW_OWNER_PID>(cursor).OwningPid
                    : (int)Marshal.PtrToStructure<MIB_UDP6ROW_OWNER_PID>(cursor).OwningPid;
                if (pid > 0) udp[pid] = udp.GetValueOrDefault(pid) + 1;
                cursor += rowSize;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>排错用：逐张表报告「首次调用 / 缓冲大小 / 第二次调用 / 行数」（纯 ASCII，避免终端乱码）。</summary>
    public static string Probe()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var af in new[] { AfInet, AfInet6 })
        {
            var size = 0;
            var r1 = GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, TcpTableOwnerPidAll, 0);
            var buffer = Marshal.AllocHGlobal(Math.Max(size, 4));
            try
            {
                var r2 = GetExtendedTcpTable(buffer, ref size, false, af, TcpTableOwnerPidAll, 0);
                var count = r2 == 0 ? Marshal.ReadInt32(buffer) : -1;
                sb.AppendLine($"TCP af={af} first={r1} size={size} second={r2} rows={count}");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        foreach (var af in new[] { AfInet, AfInet6 })
        {
            var size = 0;
            var r1 = GetExtendedUdpTable(IntPtr.Zero, ref size, false, af, UdpTableOwnerPid, 0);
            var buffer = Marshal.AllocHGlobal(Math.Max(size, 4));
            try
            {
                var r2 = GetExtendedUdpTable(buffer, ref size, false, af, UdpTableOwnerPid, 0);
                var count = r2 == 0 ? Marshal.ReadInt32(buffer) : -1;
                sb.AppendLine($"UDP af={af} first={r1} size={size} second={r2} rows={count}");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>端口是网络字节序的低 16 位，还原成可读端口。</summary>
    public static int DecodePort(uint rawPort) => (int)(((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF));

    /// <summary>把表里的 INADDR 还原成可读地址（排错时用）。</summary>
    public static string DecodeAddress(uint addr) => new IPAddress(BitConverter.GetBytes(addr)).ToString();
}

/// <summary>进程资源占用的一行采样（Core 侧的中间形态；Worker 会再包装成 IPC 行）。</summary>
public sealed record ProcessSample(
    int Pid,
    string Name,
    string? Path,
    double CpuPercent,
    long WorkingSetBytes,
    long PrivateBytes,
    long IoReadBytesPerSec,
    long IoWriteBytesPerSec,
    long IoTotalBytes,
    int Connections,
    int EstablishedConnections,
    bool Accessible);
