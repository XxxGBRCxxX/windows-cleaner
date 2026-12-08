namespace WindowsCleaner.Core.Models;

/// <summary>风险等级。数值越大越危险，UI 与导出排序都依赖这个顺序。</summary>
public enum RiskLevel
{
    Info = 0,
    Low = 1,
    Medium = 2,
    High = 3,
}

/// <summary>TraceItem 的分类。与任务书 2.2 的 Category 一一对应。</summary>
public enum TraceCategory
{
    PopupSource,
    RunKey,
    StartupFolder,
    ScheduledTask,
    WmiSubscription,
    Service,
    Driver,
    MutualWatchdog,
    UninstallEntry,
    ResidualFile,
    ResidualRegistry,
    BrowserNotification,
    Process,
}

/// <summary>
/// 签名状态。任务书只要求 Valid/Invalid/Unsigned/Unknown，
/// 这里把 Valid 拆成「文件内嵌签名」与「目录（catalog）签名」两种：
/// System32 下大量系统文件只有 catalog 签名，不区分会误报成几十个 Unsigned。
/// </summary>
public enum SignatureStatus
{
    Unknown = 0,
    Unsigned = 1,
    Invalid = 2,
    ValidEmbedded = 3,
    ValidCatalog = 4,
}

/// <summary>互拉关系的证据类型。</summary>
public enum RelationType
{
    ParentChild,
    NamedObject,
    CoDirectorySameSigner,
    DynamicObserved,
}

/// <summary>建议的清除动作种类。真正执行一律走 Elevator 的原子操作。</summary>
public enum RemovalKind
{
    None,
    RunUninstaller,
    StopService,
    DeleteService,
    DeleteDriver,
    DeleteScheduledTask,
    DeleteWmiSubscription,
    DeleteRunValue,
    DeleteStartupEntry,
    RenameDirectory,
    DeleteFile,
}

/// <summary>一次探测的结果。扫描报告里必须如实列出「哪些没查到、为什么」。</summary>
public enum ProbeState
{
    Ok,
    Partial,
    Skipped,
    Failed,
    NeedsElevation,
}

/// <summary>手动同时关闭的最终结果。</summary>
public enum CloseStatus
{
    /// <summary>全部挂起、全部终止、5 秒内没有复活。</summary>
    Completed,

    /// <summary>任一进程打不开 → 整组一个都没动。</summary>
    AbortedOpenFailed,

    /// <summary>挂起失败 → 已挂起的全部恢复原状。</summary>
    AbortedSuspendFailed,

    /// <summary>挂起过了，但有个别进程 Terminate 后没退出。</summary>
    TerminateIncomplete,

    /// <summary>终止成功，但 5 秒内检测到同身份新进程。</summary>
    Revived,

    /// <summary>用户取消 / 前置校验未通过。</summary>
    Refused,
}

/// <summary>卸载引导 / 熔断流程里单步的状态。</summary>
public enum StepState
{
    Pending,
    Done,
    Skipped,
    Failed,
    NeedsUser,
    NeedsElevation,
    Blocked,
}

/// <summary>受控重置的解锁条件之一，用来在 UI 上逐条解释「为什么还没解锁」。</summary>
public enum ResetBlocker
{
    NoDriverResidue,
    CleanupNotAttempted,
    ResidueStillPresentAfterReboot,
    RevivalReportNotViewed,
}
