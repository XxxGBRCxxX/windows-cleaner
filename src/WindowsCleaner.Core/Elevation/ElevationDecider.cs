namespace WindowsCleaner.Core.Elevation;

/// <summary>该对提权状态做什么。</summary>
public enum ElevationAction
{
    /// <summary>什么都不用做。</summary>
    None,

    /// <summary>界面要整体以管理员重启（后台会跟着起来）。</summary>
    RelaunchElevated,

    /// <summary>界面已经是管理员，但后台 Worker 还是标准用户：只重启后台。</summary>
    RestartWorkerOnly,

    /// <summary>可以切回标准用户（已经提权时提供）。</summary>
    RelaunchStandard,
}

/// <summary>一次提权判定的结果：动作 + 给用户看的标题与理由。</summary>
public sealed record ElevationPlan(ElevationAction Action, string Title, string Reason);

/// <summary>
/// 提权状态的判定（纯逻辑，可单测）。
///
/// 设计取舍：**默认以标准用户运行**，需要时才提权，不做 requireAdministrator。
/// 常驻工具如果开机就要管理员，绝大多数时间在白白暴露权限；
/// 需要管理员的其实只有「深度检查」与「动服务/驱动」两类 ——
/// 前者由用户点按钮重启，后者本来就单独走短生命周期的 WindowsCleanerElevator。
///
/// 「界面是管理员、后台不是」是最坑的状态：界面看着有权限，深度扫描却悄悄少查东西。
/// 所以它单独成一个动作（只重启后台），而不是靠用户自己发现。
/// </summary>
public static class ElevationDecider
{
    public static ElevationPlan Decide(bool uiElevated, bool workerElevated)
    {
        if (!uiElevated && !workerElevated)
        {
            return new ElevationPlan(ElevationAction.RelaunchElevated,
                "以管理员身份重启",
                "现在是标准用户：隐藏计划任务、WMI 订阅、TaskCache 深度检查、驱动停机重扫都会查不全。" +
                "重启后后台会一起提权；不提权也能照常用，只是报告里会标明哪些没查全。");
        }

        if (uiElevated && !workerElevated)
        {
            return new ElevationPlan(ElevationAction.RestartWorkerOnly,
                "重启后台（管理员）",
                "界面是管理员，但后台进程还是标准用户——深度扫描会少查内容。点一下把后台换成管理员。");
        }

        if (uiElevated)
        {
            return new ElevationPlan(ElevationAction.RelaunchStandard,
                "切回标准用户",
                "界面与后台都已是管理员，深度检查可以做全。平时建议切回标准用户，权限小一点更安全。");
        }

        // 界面标准用户、后台却是管理员：功能上没问题（扫描靠后台），
        // 只是形态少见，如实说明，不诱导用户去动它。
        return new ElevationPlan(ElevationAction.None,
            "后台已有管理员权限",
            "界面是标准用户、后台是管理员：扫描能力是完整的（查东西的是后台）。" +
            "这种组合少见但安全，不需要处理。");
    }

    public static string DescribeState(bool uiElevated, bool workerElevated) => (uiElevated, workerElevated) switch
    {
        (true, true) => "界面与后台都是管理员",
        (true, false) => "界面是管理员，后台不是（建议重启后台）",
        (false, true) => "后台是管理员，界面不是",
        _ => "标准用户",
    };
}
