namespace WindowsCleaner.Core.Util;

/// <summary>
/// 工程自己的目录布局。所有落盘位置都从这里取，测试可以用环境变量重定向。
/// </summary>
public static class AppPaths
{
    private const string EnvOverride = "WINDOWSCLEANER_HOME";

    /// <summary>%LOCALAPPDATA%\WindowsCleaner（可用 WINDOWSCLEANER_HOME 覆盖）。</summary>
    public static string Root { get; } = ResolveRoot();

    public static string LogsDir => Path.Combine(Root, "logs");
    public static string StateDir => Path.Combine(Root, "state");
    public static string ElevDir => Path.Combine(Root, "elev");
    public static string SessionsDir => Path.Combine(Root, "sessions");
    public static string ReportsDir => Path.Combine(Root, "reports");
    public static string BackupsDir => Path.Combine(Root, "backups");
    public static string QuarantineDir => Path.Combine(Root, "quarantine");
    public static string ScansDir => Path.Combine(Root, "scans");

    public static string StateFile => Path.Combine(StateDir, "appstate.json");

    /// <summary>
    /// 「切回标准用户」时旧进程写下的 pid：explorer.exe 只接受一个路径参数，
    /// 第二个参数会被丢掉，所以不能靠命令行把 pid 传过去。
    /// </summary>
    public static string HandoffFile => Path.Combine(StateDir, "handoff.pid");

    /// <summary>卸载流程的持久化会话（重启后要继续复查，所以必须落盘）。</summary>
    public static string SessionFile(string sessionId) => Path.Combine(SessionsDir, sessionId + ".json");

    private static string ResolveRoot()
    {
        var over = Environment.GetEnvironmentVariable(EnvOverride)
                   ?? Environment.GetEnvironmentVariable("POPUPTRACE_HOME"); // 老名字仍然认，方便旧脚本
        if (!string.IsNullOrWhiteSpace(over)) return Path.GetFullPath(over);

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = Path.Combine(local, "WindowsCleaner");

        // 改名之前叫 PopupTrace：老用户的数据目录整目录搬过来，
        // 别让日志 / 备份 / 待复查记录凭空消失。
        try
        {
            var legacy = Path.Combine(local, "PopupTrace");
            if (!Directory.Exists(root) && Directory.Exists(legacy))
            {
                Directory.Move(legacy, root);
            }
        }
        catch (Exception)
        {
            // 搬不动（被占用 / 权限不足）就继续用新目录，不影响启动。
        }

        return root;
    }

    public static void EnsureAll()
    {
        foreach (var dir in new[] { Root, LogsDir, StateDir, ElevDir, SessionsDir, ReportsDir, BackupsDir, ScansDir })
        {
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 目录建不出来不能把进程带崩：日志会记一条，UI 会显示「日志目录不可用」。
            }
        }
    }

    /// <summary>时间戳后缀，文件名安全（不含冒号）。</summary>
    public static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss");
}
