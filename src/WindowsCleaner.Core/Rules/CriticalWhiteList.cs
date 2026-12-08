using WindowsCleaner.Core.Models;

namespace WindowsCleaner.Core.Rules;

/// <summary>
/// 硬编码白名单（任务书 4「白名单保护」）。这是最后一道闸：
/// 即使风险引擎误判、即使 UI 传了错误的动作，Elevator 与 Worker 都会先过这里。
/// 原则：宁可拒绝一次合法清理，也不能碰一次系统关键对象。
/// </summary>
public static class CriticalWhiteList
{
    /// <summary>永远不允许停止/删除的服务。冷门名字也列进来，因为「删了会怎样」无法现场验证。</summary>
    public static readonly IReadOnlySet<string> CriticalServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // 内核与启动关键
        "RpcSs", "RpcEptMapper", "DcomLaunch", "LsaIso", "SamSs", "KeyIso", "gpsvc", "EventLog",
        "Schedule", "Winmgmt", "PlugPlay", "Power", "ProfSvc", "UserManager", "nsi", "SysMain",
        "Themes", "Winlogon", "LSM", "BrokerInfrastructure", "SystemEventsBroker", "StateRepository",
        "CoreMessagingRegistrar", "camsvc", "TokenBroker", "seclogon", "AppXSvc", "ClipSVC",
        // 网络（删了直接没网，且很难现场恢复）
        "Tcpip", "Tcpip6", "Dhcp", "Dnscache", "NlaSvc", "netprofm", "NcaSvc", "LanmanWorkstation",
        "LanmanServer", "WinHttpAutoProxySvc", "iphlpsvc", "Bfe", "MpsSvc", "IKEEXT", "PolicyAgent",
        "WlanSvc", "Wcmsvc", "WpnService", "WpnUserService",
        // 存储与文件系统过滤驱动
        "Ntfs", "Disk", "partmgr", "volmgr", "volsnap", "fvevol", "FltMgr", "FileInfo", "FileCrypt",
        "Wdf01000", "Wdfilter", "WdFilter", "BAM", "iorate", "storufs", "stornvme", "storahci",
        "WudfPf", "WudfRd", "Srtsp", "Mup", "MRxSmb", "rdbss", "cldflt", "bindflt",
        // 更新 / 安装 / 安全中心
        "TrustedInstaller", "msiserver", "UsoSvc", "wuauserv", "WinDefend", "WdNisSvc", "Sense",
        "SecurityHealthService", "wscsvc", "SgrmBroker", "SgrmAgent", "webthreatdefsvc",
        // 图形 / 音频 / 打印（删了用户会说「黑屏」）
        "AudioSrv", "Audiosrv", "AudioEndpointBuilder", "Spooler", "DisplayEnhancementService",
        // 时间 / 设备 / 会话
        "W32Time", "DeviceInstall", "DeviceAssociationService", "ShellHWDetection", "TermService",
        "UmRdpService", "WdiServiceHost", "WdiSystemHost", "TimeBrokerSvc", "TrkWks", "SENS",
        "WSearch", "CryptSvc", "Sppsvc", "VSS", "swprv", "wudfsvc", "hidserv", "DsmSvc",
    };

    /// <summary>绝对不允许改名/删除的目录（含其全部子目录）。比较时忽略尾部反斜杠。</summary>
    public static IReadOnlyList<string> ProtectedDirectories { get; } = BuildProtectedDirectories();

    /// <summary>系统关键进程：即便用户手动选中，也不在「同时关闭」里放行。</summary>
    public static readonly IReadOnlySet<string> CriticalProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "system", "smss.exe", "csrss.exe", "wininit.exe", "winlogon.exe", "services.exe",
        "lsass.exe", "lsaiso.exe", "svchost.exe", "dwm.exe", "explorer.exe", "fontdrvhost.exe",
        "ctfmon.exe", "sihost.exe", "taskhostw.exe", "runtimebroker.exe", "dllhost.exe",
        "audiodg.exe", "msmpeng.exe", "nissrv.exe", "securityhealthservice.exe", "spoolsv.exe",
        "registry", "memory compression", "memcompression", "wudfhost.exe", "searchindexer.exe",
        "trustedinstaller.exe", "tiworker.exe", "mpdefendercoreservice.exe", "msmpsvc.exe",
    };

    /// <summary>计划任务的系统根：\Microsoft\ 下一律只报告，不提供删除动作。</summary>
    public static bool IsMicrosoftTaskPath(string? taskPath) =>
        !string.IsNullOrEmpty(taskPath) &&
        (taskPath.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)
         || taskPath.Equals(@"\Microsoft", StringComparison.OrdinalIgnoreCase));

    public static bool IsCriticalService(string? name) =>
        !string.IsNullOrWhiteSpace(name) && CriticalServices.Contains(name);

    public static bool IsCriticalProcess(string? name) =>
        !string.IsNullOrWhiteSpace(name) && CriticalProcesses.Contains(name.Trim());

    /// <summary>路径是否落在系统目录（System32/SysWOW64/WinSxS 等）。</summary>
    public static bool IsSystemPath(string? path) => PathRisk.Family(path) == PathFamily.System;

    /// <summary>path 本身或它的任一祖先是否命中受保护目录。</summary>
    public static bool IsProtectedDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true; // 空路径一律视为不可操作
        string full;
        try
        {
            full = Path.GetFullPath(path).TrimEnd('\\');
        }
        catch (Exception)
        {
            return true;
        }

        if (IsDriveRoot(full)) return true;

        foreach (var dir in ProtectedDirectories)
        {
            if (full.Equals(dir, StringComparison.OrdinalIgnoreCase)) return true;
            if (full.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        }

        // 用户目录根部（C:\Users\xxx）本身不允许动；子目录可以。
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        if (full.Equals(profile, StringComparison.OrdinalIgnoreCase)) return true;
        if (full.Equals(Path.Combine(profile, "AppData"), StringComparison.OrdinalIgnoreCase)) return true;
        if (full.Equals(Path.Combine(profile, "AppData", "Local"), StringComparison.OrdinalIgnoreCase)) return true;
        if (full.Equals(Path.Combine(profile, "AppData", "Roaming"), StringComparison.OrdinalIgnoreCase)) return true;
        if (full.Equals(Path.Combine(profile, "AppData", "LocalLow"), StringComparison.OrdinalIgnoreCase)) return true;

        // 任何账户的「用户根目录」也保护（X:\Users\某账户），以及其 AppData 三兄弟。
        var usersRoot = PathRisk.UsersRoot();
        if (usersRoot.Length > 0 && PathRisk.Under(full, usersRoot))
        {
            var rest = full[(usersRoot.Length + 1)..];
            var segments = rest.Split('\\');
            if (segments.Length == 1) return true;
            if (segments.Length == 2 && segments[1].Equals("AppData", StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>该签名者是不是微软。有效签名 + 微软 = 只报告不处置。</summary>
    public static bool IsMicrosoftSigner(SignatureInfo? sig)
    {
        if (sig is null || !sig.IsValid) return false;
        return ContainsMicrosoft(sig.SignerCommonName) || ContainsMicrosoft(sig.Signer);
    }

    public static bool IsMicrosoftSignerName(string? signer)
    {
        if (string.IsNullOrWhiteSpace(signer)) return false;
        return ContainsMicrosoft(signer);
    }

    /// <summary>路径是否属于微软自己的安装位置（WindowsApps / Defender / Common Files 等）。</summary>
    public static bool IsMicrosoftOwnedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return false;
        }

        var roots = new[]
        {
            PathRisk.SystemRoot,
            Path.Combine(PathRisk.ProgramFiles, "WindowsApps"),
            Path.Combine(PathRisk.ProgramFiles, "Windows Defender"),
            Path.Combine(PathRisk.ProgramFiles, "Windows Defender Advanced Threat Protection"),
            Path.Combine(PathRisk.ProgramFiles, "Common Files", "microsoft shared"),
            Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)", "Common Files", "microsoft shared"),
            Path.Combine(Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData", "Microsoft"),
        };
        return roots.Any(r => !string.IsNullOrEmpty(r) && PathRisk.Under(full, r));
    }

    private static bool ContainsMicrosoft(string? value) =>
        !string.IsNullOrEmpty(value) &&
        (value.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
         || value.Contains("Windows", StringComparison.OrdinalIgnoreCase) && value.Contains("Corporation", StringComparison.OrdinalIgnoreCase));

    private static bool IsDriveRoot(string full) =>
        full.Length <= 3 && (full.EndsWith(":\\", StringComparison.Ordinal) || full.EndsWith(":"));

    private static List<string> BuildProtectedDirectories()
    {
        var pf = PathRisk.ProgramFiles;
        var pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)";
        var programData = Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData";
        var list = new List<string>
        {
            PathRisk.SystemRoot.TrimEnd('\\'),
            pf.TrimEnd('\\'),
            pf86.TrimEnd('\\'),
            Path.Combine(pf, "WindowsApps"),
            Path.Combine(pf, "Common Files"),
            Path.Combine(pf86, "Common Files"),
            Path.Combine(pf, "Windows Defender"),
            Path.Combine(pf, "Windows NT"),
            Path.Combine(pf, "Internet Explorer"),
            Path.Combine(pf, "Windows Mail"),
            Path.Combine(pf, "Windows Media Player"),
            Path.Combine(pf, "Windows Photo Viewer"),
            Path.Combine(programData, "Microsoft"),
            Path.Combine(programData, "Package Cache"),
            @"C:\$Recycle.Bin",
            @"C:\Recovery",
            @"C:\Boot",
            @"C:\System Volume Information",
        };
        return list.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
