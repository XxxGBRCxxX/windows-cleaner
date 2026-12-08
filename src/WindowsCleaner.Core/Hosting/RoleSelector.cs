namespace WindowsCleaner.Core.Hosting;

/// <summary>一个 exe 里的三种角色。</summary>
public enum AppRole
{
    /// <summary>常驻界面（默认）。</summary>
    Ui,

    /// <summary>常驻后台：扫描、分析、关闭时序。</summary>
    Worker,

    /// <summary>短生命周期提权执行器（一次性，做完就退）。</summary>
    Elevator,
}

/// <summary>解析结果：角色 + 去掉角色开关后的参数。</summary>
public sealed record RoleSelection(AppRole Role, string[] Remaining, string? PipeName)
{
    /// <summary>是不是「自己拉起自己」的子进程（用于日志与单实例判断）。</summary>
    public bool IsChild => Role != AppRole.Ui;
}

/// <summary>
/// 角色选择。单文件发布后整个产品只有一个 exe，
/// 三进程架构靠「同一个 exe 用不同参数再拉起自己」来实现：
///
///   WindowsCleaner.exe                  → 界面（标准用户常驻）
///   WindowsCleaner.exe --worker --pipe X → 后台（标准用户常驻，由界面拉起）
///   WindowsCleaner.exe --elevator req.json → 提权器（由后台用 runas 拉起，做完就退）
///
/// 为什么不做成真正的单进程：提权必须发生在**另一个进程**里。
/// 把提权代码塞进界面进程，要么整界面都提权（常驻高权限，攻击面变大），
/// 要么根本提不了权。所以「单文件」与「单进程」是两件事，这里只合并文件。
/// </summary>
public static class RoleSelector
{
    public const string WorkerSwitch = "--worker";
    public const string ElevatorSwitch = "--elevator";
    public const string PipeSwitch = "--pipe";
    public const string SelfTestSwitch = "--selftest";

    public static RoleSelection Parse(string[] args)
    {
        args ??= Array.Empty<string>();

        if (Find(args, ElevatorSwitch) is { } elevatorIndex)
        {
            // 提权器的第一个参数是请求文件路径（Elevator 的 Program 只认这个）。
            var remaining = args.Where((_, i) => i != elevatorIndex).ToArray();
            return new RoleSelection(AppRole.Elevator, remaining, null);
        }

        var workerIndex = IndexOf(args, WorkerSwitch);
        if (workerIndex >= 0)
        {
            var remaining = Remove(args, workerIndex);
            return new RoleSelection(AppRole.Worker, remaining, ValueOf(remaining, PipeSwitch));
        }

        // 便利：`WindowsCleaner.exe --selftest sig` 直接进后台的诊断分支，
        // 不用每次都记得加 --worker。
        if (IndexOf(args, SelfTestSwitch) >= 0)
        {
            return new RoleSelection(AppRole.Worker, args, ValueOf(args, PipeSwitch));
        }

        return new RoleSelection(AppRole.Ui, args, ValueOf(args, PipeSwitch));
    }

    /// <summary>给日志用的一行描述。</summary>
    public static string Describe(RoleSelection selection) => selection.Role switch
    {
        AppRole.Worker => "worker（后台）",
        AppRole.Elevator => "elevator（提权器）",
        _ => "ui（界面）",
    };

    private static int IndexOf(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    private static int? Find(string[] args, string name)
    {
        var index = IndexOf(args, name);
        return index < 0 ? null : index;
    }

    private static string[] Remove(string[] args, int index) =>
        args.Where((_, i) => i != index).ToArray();

    /// <summary>取 `--开关 值` 里的值；没有就返回 null。</summary>
    public static string? ValueOf(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }
        return null;
    }
}
