namespace WindowsCleaner.Core.Elevation;

/// <summary>
/// 提权执行器支持的操作名。每个名字都是「一个原子动作」，
/// 不做批量、不做串行编排——编排留在 Worker，出问题时才好回退。
/// </summary>
public static class ElevatorOps
{
    public const string RegExport = "reg.export";
    public const string RegDeleteValue = "reg.deleteValue";
    public const string ServiceStop = "service.stop";
    public const string ServiceDelete = "service.delete";
    public const string DriverDelete = "driver.delete";
    public const string TaskExport = "task.export";
    public const string TaskDelete = "task.delete";

    /// <summary>禁用一个计划任务（可逆：再启用即可）。</summary>
    public const string TaskDisable = "task.disable";

    /// <summary>重新启用一个计划任务。</summary>
    public const string TaskEnable = "task.enable";

    /// <summary>修改计划任务要启动的程序与参数（只改动作，不动触发器）。</summary>
    public const string TaskChangeAction = "task.changeAction";
    public const string WmiDelete = "wmi.delete";
    public const string DirRename = "dir.rename";
    public const string DirMove = "dir.move";
    public const string TaskCacheScan = "scan.taskcache";

    public static readonly string[] All =
    {
        RegExport, RegDeleteValue, ServiceStop, ServiceDelete, DriverDelete,
        TaskExport, TaskDelete, TaskDisable, TaskEnable, TaskChangeAction, WmiDelete, DirRename, DirMove, TaskCacheScan,
    };

    /// <summary>会改动系统状态的操作（必须在提权令牌下执行，并且要二次确认）。</summary>
    public static readonly HashSet<string> Destructive = new(StringComparer.OrdinalIgnoreCase)
    {
        RegDeleteValue, ServiceStop, ServiceDelete, DriverDelete, TaskDelete, TaskDisable, TaskEnable, TaskChangeAction, WmiDelete, DirRename, DirMove,
    };

    public static readonly HashSet<string> ReadOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        RegExport, TaskExport, TaskCacheScan,
    };

    public static string Describe(string op) => op switch
    {
        RegExport => "导出注册表项为 .reg 备份",
        RegDeleteValue => "删除一个注册表值（先导出备份）",
        ServiceStop => "停止一个服务",
        ServiceDelete => "删除一个服务（先导出注册表备份）",
        DriverDelete => "卸载一个驱动包",
        TaskExport => "导出计划任务 XML",
        TaskDelete => "删除一个计划任务（先导出 XML）",
        TaskDisable => "禁用一个计划任务",
        TaskEnable => "启用一个计划任务",
        TaskChangeAction => "修改计划任务的启动命令",
        WmiDelete => "删除一条 WMI 订阅",
        DirRename => "把一个目录改名（不删除）",
        DirMove => "把一个文件/目录移进隔离目录",
        TaskCacheScan => "直查 TaskCache 找深度隐藏任务",
        _ => op,
    };
}

/// <summary>一次提权请求。写进临时 JSON 文件，Elevator 读一次就删。</summary>
public sealed class ElevatorRequest
{
    public string RequestId { get; set; } = Guid.NewGuid().ToString("N");

    public string Op { get; set; } = "";

    /// <summary>一次性口令，Elevator 只接受格式合法且与文件名一致的请求。</summary>
    public string Token { get; set; } = "";

    public Dictionary<string, string> Args { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string Note { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>用户在界面上输入过的确认短语（重置类操作才需要）。</summary>
    public string? ConfirmPhrase { get; set; }
}

/// <summary>提权执行的结果。无论成败都写回来，UI 必须如实展示。</summary>
public sealed class ElevatorResult
{
    public string RequestId { get; set; } = "";

    public string Op { get; set; } = "";

    public bool Ok { get; set; }

    public string Message { get; set; } = "";

    public string? BackupPath { get; set; }

    public Dictionary<string, string> Details { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public DateTimeOffset FinishedAt { get; set; } = DateTimeOffset.Now;

    public bool ElevatorWasElevated { get; set; }

    public static ElevatorResult Fail(string requestId, string op, string message) =>
        new() { RequestId = requestId, Op = op, Ok = false, Message = message };

    public static ElevatorResult Success(string requestId, string op, string message) =>
        new() { RequestId = requestId, Op = op, Ok = true, Message = message };
}
