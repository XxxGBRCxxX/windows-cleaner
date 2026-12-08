using System.Diagnostics;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Win32;
using WindowsCleaner.Core.Wmi;

namespace WindowsCleaner.Worker.Processes;

/// <summary>进程列表里的一行（UI 直接绑定）。</summary>
public sealed class ProcessRow
{
    public int Pid { get; set; }

    public int ParentPid { get; set; }

    public string Name { get; set; } = "";

    public string? Path { get; set; }

    /// <summary>人话标签（Steam / 微信 / 文件浏览器 / 本工具…），认不出来是空串。</summary>
    public string Friendly { get; set; } = "";

    /// <summary>短徽标（游戏平台 / 聊天 / 系统 / 本工具…）。</summary>
    public string Badge { get; set; } = "";

    public string Kind { get; set; } = "Unknown";

    public bool IsKnown { get; set; }

    public bool IsThisTool { get; set; }

    public bool CanKill { get; set; }

    /// <summary>不能结束时的原因（人话）。</summary>
    public string? KillBlockReason { get; set; }

    /// <summary>能结束但要提醒的话（例如本工具自己的进程）。</summary>
    public string? KillWarning { get; set; }

    public string DisplayName => string.IsNullOrEmpty(Friendly) ? Name : Friendly + "（" + Name + "）";
}

/// <summary>
/// 进程列表 / 强制结束 / 打开所在文件夹。
///
/// 强制结束是**用户明确点按钮**才执行的动作，Worker 这边还会再做一遍准入判断
/// （不信任 UI 传上来的判断结果），并且必须带 confirmed=true。
/// </summary>
public static class ProcessService
{
    public static (List<ProcessRow> Rows, string Note) List(int max = 400)
    {
        var snapshot = ProcessCatalog.Snapshot(allowCache: false);
        var rows = new List<ProcessRow>();
        var note = "";

        foreach (var process in snapshot.OrderBy(p => p.Pid))
        {
            if (rows.Count >= max) break;

            var path = process.Path;
            // WMI 里没有镜像路径（被安全策略限制）时，退回直接查，不然一律显示"未知程序"。
            if (string.IsNullOrWhiteSpace(path) && process.Pid > 4)
                path = ProcessNative.QueryImagePath(process.Pid);

            var decision = ForceKillPolicy.Evaluate(process.Pid, process.Name, path);
            var known = decision.Known;

            rows.Add(new ProcessRow
            {
                Pid = process.Pid,
                ParentPid = process.ParentPid,
                Name = process.Name,
                Path = path,
                Friendly = known.IsKnown ? known.FriendlyName : "",
                Badge = known.Badge,
                Kind = known.Kind.ToString(),
                IsKnown = known.IsKnown,
                IsThisTool = decision.IsThisTool,
                CanKill = decision.Allowed,
                KillBlockReason = decision.Allowed ? null : decision.Reason,
                KillWarning = decision.Warning,
            });
        }

        if (rows.Count == 0) note = "一个进程都没读到（可能被安全策略限制）。";
        else if (rows.Count >= max) note = "进程太多，只列了前 " + max + " 个。";

        return (rows, note);
    }

    /// <summary>强制结束。返回给人看的结果。</summary>
    public static async Task<(bool Ok, string Message)> KillAsync(int pid, bool confirmed, CancellationToken ct)
    {
        if (!confirmed)
            return (false, "没有拿到二次确认，不执行。");

        var live = ProcessCatalog.Find(pid);
        if (live is null)
            return (false, "这个进程已经退出了（或者读不到它）。");

        // 不信任 UI 传来的名字/路径：用进程目录+直接查询重新取一遍。
        var path = string.IsNullOrWhiteSpace(live.Path) ? ProcessNative.QueryImagePath(pid) : live.Path;
        var decision = ForceKillPolicy.Evaluate(pid, live.Name, path);
        if (!decision.Allowed)
        {
            ActivityLog.Audit("kill", $"拒绝强制结束 {live.Name}({pid})：{decision.Reason}");
            return (false, "不能结束这个进程：" + decision.Reason);
        }

        var (handle, error) = ProcessNative.TryOpenForTerminate(pid);
        if (handle is null)
        {
            ActivityLog.Audit("kill", $"打开 {live.Name}({pid}) 失败，Win32 错误 {error}");
            return (false, "打不开这个进程（Win32 错误 " + error + "），它可能受保护。受保护的进程建议重启后处理。");
        }

        using (handle)
        {
            var terminated = ProcessNative.Terminate(handle);
            if (!terminated)
            {
                return (false, "系统拒绝了结束请求（进程可能受保护或被安全软件拦着）。");
            }

            var exited = ProcessNative.WaitExit(handle, 3000);
            if (!exited)
            {
                return (false, "结束命令已经发出，但进程 3 秒内没有退出——它可能是受保护进程。");
            }
        }

        ProcessCatalog.Invalidate();
        ActivityLog.Audit("kill", $"强制结束 {live.Name}({pid}) 成功" + (decision.IsThisTool ? "（是本工具自己的进程）" : ""));

        var message = "已强制结束 " + live.Name + "（PID " + pid + "）。";
        if (decision.IsThisTool) message += " 注意：这是本工具自己的进程。";
        if (!string.IsNullOrEmpty(decision.Warning)) message += "\r\n" + decision.Warning;
        message += "\r\n提醒：强制结束只是关掉这一次。如果它有启动项/计划任务/服务，重启后还会回来——到「复活链检查」看看谁在拉它。";
        await Task.CompletedTask.ConfigureAwait(false);
        return (true, message);
    }

    /// <summary>
    /// 打开文件所在的文件夹并选中它（目录就直接打开）。
    /// 走 Shell 接口 SHOpenFolderAndSelectItems，不再把 explorer.exe 当子进程启动 ——
    /// 后者在提权/受限进程里必挂，报的是「应用程序无法正常启动(0xc0000142)」。
    /// </summary>
    public static (bool Ok, string Message) Reveal(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return (false, "没有路径可以打开。");
        return WindowsCleaner.Core.Util.FolderOpener.Reveal(path);
    }}
