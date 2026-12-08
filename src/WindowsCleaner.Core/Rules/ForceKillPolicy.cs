namespace WindowsCleaner.Core.Rules;

/// <summary>强制结束的判定结果。</summary>
public sealed record KillDecision(
    bool Allowed,
    string Reason,
    string? Warning,
    KnownProcess Known,
    bool IsThisTool,
    bool IsSystemFolder)
{
    public static KillDecision Deny(string reason, KnownProcess known) =>
        new(false, reason, null, known, false, false);
}

/// <summary>
/// 「强制结束进程」的准入判断（纯逻辑，可单测）。
///
/// 用户要的是「强制」，但这个按钮不能变成一把乱砍的刀：
///   · 系统核心进程、内核、安全软件常驻 → 直接拒绝（结束它们会蓝屏或立刻重启）；
///   · 系统文件夹里的程序（Windows / System32 / SysWOW64 / WindowsApps）→ 拒绝；
///   · 本工具自己的进程 → 允许，但明确标注并给警告（用户有权关掉我们）。
///
/// 拒绝的理由一律说人话，并且说明「为什么不能杀」，而不是只弹一句「不允许」。
/// </summary>
public static class ForceKillPolicy
{
    /// <summary>
    /// 判定。name 传 exe 名即可（带路径也行），path 是真实镜像路径（可空）。
    /// pid 用于挡住 0/4 这类内核伪进程。
    /// </summary>
    public static KillDecision Evaluate(int pid, string? name, string? path)
    {
        var known = KnownProcesses.Describe(name ?? path);

        if (pid <= 4)
            return KillDecision.Deny("这是系统内核进程（PID " + pid + "），结束它等于直接关机，工具不会动它。", known);

        if (CriticalWhiteList.IsCriticalProcess(name))
            return KillDecision.Deny("这是 Windows 的关键进程，结束它会导致蓝屏或立刻重启。", known);

        if (known.Kind == ProcessKind.System)
            return KillDecision.Deny("系统进程（" + (known.IsKnown ? known.FriendlyName : name) + "），结束它会破坏系统运行。", known);

        if (known.Kind == ProcessKind.Security)
            return KillDecision.Deny("这是安全软件（" + known.FriendlyName + "）。关掉它等于先把门锁卸了再查小偷，工具不替你做这件事。", known);

        var systemFolder = IsSystemFolderPath(path);
        if (systemFolder)
            return new KillDecision(false,
                "这个程序就在系统文件夹里（" + (path ?? "") + "），结束它很可能连带弄坏系统。",
                null, known, known.Kind == ProcessKind.ThisTool, true);

        // 本工具自己：允许，但要标清楚、并说清后果。
        if (known.Kind == ProcessKind.ThisTool || IsOurOwnBinary(name))
        {
            return new KillDecision(true,
                "",
                "这是本工具自己的进程。结束后台会让你看不到扫描结果（重新打开界面会再起一个）；结束界面则等于退出工具。",
                known, true, false);
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return new KillDecision(true, "",
                "读不到这个进程的程序路径，判断不了它是不是系统程序——请自己确认后再结束。",
                known, false, false);
        }

        return new KillDecision(true, "", null, known, false, false);
    }

    /// <summary>程序是不是在系统文件夹里（Windows 根下，含 System32/SysWOW64/WindowsApps）。</summary>
    public static bool IsSystemFolderPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var family = PathRisk.Family(path);
        return family is PathFamily.System or PathFamily.WindowsOther;
    }

    /// <summary>兜底：按文件名认出「本工具」的几种可能（单文件形态叫 WindowsCleaner.exe）。</summary>
    private static bool IsOurOwnBinary(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var leaf = name;
        var slash = leaf.LastIndexOfAny(new[] { '\\', '/' });
        if (slash >= 0) leaf = leaf[(slash + 1)..];

        return leaf.Equals("WindowsCleaner.exe", StringComparison.OrdinalIgnoreCase)
               || leaf.Equals("WindowsCleanerWorker.exe", StringComparison.OrdinalIgnoreCase)
               || leaf.Equals("WindowsCleanerElevator.exe", StringComparison.OrdinalIgnoreCase)
               || leaf.Equals("WindowsCleaner.exe", StringComparison.OrdinalIgnoreCase);
    }
}
