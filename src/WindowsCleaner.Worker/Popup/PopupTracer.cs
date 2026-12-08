using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Signature;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Win32;
using WindowsCleaner.Core.Wmi;
using WindowsCleaner.Worker.Scan;

namespace WindowsCleaner.Worker.Popup;

/// <summary>弹窗溯源的结果（任务书 3.1 的 6 步输出）。</summary>
public sealed class WindowsCleanerResult
{
    public bool Ok { get; set; }

    public string Message { get; set; } = "";

    public long Hwnd { get; set; }

    public string WindowClass { get; set; } = "";

    public string WindowTitle { get; set; } = "";

    public int Pid { get; set; }

    public string Name { get; set; } = "";

    public string? Path { get; set; }

    public string? CommandLine { get; set; }

    public SignatureInfo? Signature { get; set; }

    /// <summary>向上追到的进程链（第 0 个是弹窗进程本身）。</summary>
    public List<ProcessNode> Tree { get; set; } = new();

    /// <summary>能把这个弹窗拉起来的持久化项（来自上一次扫描报告）。</summary>
    public List<TraceItem> Links { get; set; } = new();

    public TraceItem? Item { get; set; }

    /// <summary>true 表示「这是浏览器的通知通道」，处置方向是撤销站点/扩展权限。</summary>
    public bool IsBrowserNotification { get; set; }

    /// <summary>true 表示这是 Windows 自己的通知（ShellExperienceHost 等）。</summary>
    public bool IsSystemNotification { get; set; }

    public string? BrowserHint { get; set; }

    public bool LimitedByElevation { get; set; }

    public string? ElevationNote { get; set; }

    /// <summary>UWP 外壳进程（ApplicationFrameHost）的 PID，剥壳前的那个。</summary>
    public int? Evidence_UwpHostPid { get; set; }

    public long ElapsedMs { get; set; }
}

/// <summary>
/// 弹窗溯源（任务书 3.1）。**只读**：不注入、不修改、不结束进程。
/// 窗口 → PID → 进程信息 → 父进程链 → 签名 → 关联的持久化项 → 浏览器/系统通知分流。
/// </summary>
public static class WindowsCleanerr
{
    private static readonly string[] BrowserProcesses =
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "360chrome", "360se",
        "qqbrowser", "sogouexplorer", "liebao", "maxthon", "chromium",
    };

    private static readonly string[] SystemNotificationHosts =
    {
        "shellexperiencehost", "startmenuexperiencehost", "searchhost", "textinputhost",
        "sihost", "explorer", "systemsettings", "windows.ui.core.corewindow",
    };

    public static async Task<WindowsCleanerResult> TraceAsync(long hwndValue, ScanReport? lastReport, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = new WindowsCleanerResult { Hwnd = hwndValue };

        var hwnd = new IntPtr(hwndValue);
        if (hwndValue == 0 || !WindowNative.IsWindow(hwnd))
        {
            result.Message = "没有拿到有效的窗口句柄（可能点在了桌面上，或者窗口刚好关了）。";
            return result;
        }

        result.WindowClass = WindowNative.ClassNameOf(hwnd);
        result.WindowTitle = WindowNative.TitleOf(hwnd);

        var pid = (int)WindowNative.PidOf(hwnd);
        if (pid <= 0)
        {
            result.Message = "这个窗口属于系统会话，拿不到进程号。";
            return result;
        }

        // UWP：ApplicationFrameWindow 属于 ApplicationFrameHost.exe，
        // 真正那个应用在子窗口里。不剥这一层，用户会看到「设置」的弹窗来自 ApplicationFrameHost。
        if (result.WindowClass.Equals("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
        {
            var inner = FindUwpChildPid(hwnd, pid);
            if (inner is > 0 and var innerPid)
            {
                result.Evidence_UwpHostPid = pid;
                pid = innerPid;
            }
        }

        result.Pid = pid;
        var process = ProcessCatalog.Find(pid) ?? ProcessCatalog.Snapshot(allowCache: false).FirstOrDefault(p => p.Pid == pid);
        if (process is null)
        {
            result.Message = "进程 " + pid + " 查不到（可能已经退出）。";
            return result;
        }

        result.Name = process.Name;
        result.Path = process.Path;
        result.CommandLine = process.CommandLine;

        // 拿不到完整信息时，把「权限不足」这条话说清楚，不装作查到了。
        if (string.IsNullOrEmpty(process.Path))
        {
            result.LimitedByElevation = true;
            result.ElevationNote = "读不到这个进程的完整路径与命令行（它可能以更高权限运行）。下面的结论只基于可见部分。";
        }

        result.Signature = SignatureChecker.Check(process.Path);

        BuildTree(result, process, ct);

        // 浏览器通知分流（任务书 3.1 第 5 步）。
        var lowerName = (process.Name ?? "").ToLowerInvariant();
        var className = result.WindowClass;
        result.IsBrowserNotification = className.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase)
                                      || BrowserProcesses.Any(b => lowerName.StartsWith(b, StringComparison.Ordinal))
                                      || className.Contains("MozillaWindowClass", StringComparison.OrdinalIgnoreCase);

        var systemish = SystemNotificationHosts.Any(s => lowerName.StartsWith(s, StringComparison.Ordinal))
                        || className.Contains("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase);
        result.IsSystemNotification = systemish && !result.IsBrowserNotification;

        if (result.IsBrowserNotification)
        {
            result.BrowserHint = "这个窗口是浏览器的通知通道（网页通知或扩展通知），不是独立程序弹的窗。" +
                                 "要让它不再弹，应该撤销「站点通知权限」或停用相应扩展，而不是卸载浏览器。";
        }
        else if (result.IsSystemNotification)
        {
            result.BrowserHint = "这个窗口是 Windows 自己的通知宿主，真正发通知的是它代为显示的应用。" +
                                 "请到「设置 → 系统 → 通知」里按应用逐个关掉。";
        }

        result.Links = FindLinks(process, lastReport);

        var input = new RiskInput
        {
            Category = TraceCategory.PopupSource,
            Path = process.Path,
            CommandLine = process.CommandLine,
            Signature = result.Signature,
            DisplayName = process.Name,
        };

        var item = new TraceItem
        {
            Id = ScanContext.MakeId(TraceCategory.PopupSource, (process.Path ?? "") + "|" + pid),
            Category = TraceCategory.PopupSource,
            DisplayName = process.Name + "（PID " + pid + "）",
            ExecutablePath = process.Path,
            CommandLine = process.CommandLine,
            Signature = result.Signature,
            PersistenceChain = result.Tree.Select(n => n.Name + "(" + n.Pid + ")").ToList(),
            IsReversible = true,
        };
        item.Evidence["窗口类名"] = result.WindowClass;
        item.Evidence["窗口标题"] = result.WindowTitle;
        item.Evidence["PID"] = pid.ToString();
        if (!string.IsNullOrEmpty(process.CommandLine)) item.Evidence["命令行"] = process.CommandLine;
        if (result.Links.Count > 0) item.Evidence["关联持久化项"] = result.Links.Count.ToString();

        var evaluated = RiskEngine.Evaluate(input);
        item.Risk = evaluated.Level;
        item.RiskReasons = evaluated.Reasons;
        if (result.IsBrowserNotification)
        {
            item.RiskReasons.Add("这是浏览器通知通道：撤销站点权限即可");
            item.Detail = result.BrowserHint;
            if (item.Risk > RiskLevel.Medium) item.Risk = RiskLevel.Medium;
        }
        else if (result.IsSystemNotification)
        {
            item.RiskReasons.Add("这是系统通知宿主：真正发通知的是它代为显示的应用");
            item.Detail = result.BrowserHint;
            if (item.Risk > RiskLevel.Medium) item.Risk = RiskLevel.Medium;
        }
        else
        {
            item.Detail = "这个进程就是弹窗的直接来源。看它的路径、签名与父进程链判断是谁把它拉起来的。";
        }

        result.Item = item;
        result.Ok = true;
        result.Message = $"抓到窗口「{Trim(result.WindowTitle, 40)}」，来自 {process.Name}（PID {pid}）。";
        sw.Stop();
        result.ElapsedMs = sw.ElapsedMilliseconds;
        return result;
    }

    private static void BuildTree(WindowsCleanerResult result, ProcInfo process, CancellationToken ct)
    {
        var seen = new HashSet<int>();
        var current = process;
        for (var depth = 0; depth < 8 && current is not null; depth++)
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(current.Pid)) break;

            var sig = depth == 0 ? result.Signature : SignatureChecker.Check(current.Path);
            var node = new ProcessNode
            {
                Pid = current.Pid,
                Name = string.IsNullOrEmpty(current.Name) ? "pid-" + current.Pid : current.Name,
                ExecutablePath = current.Path,
                CommandLine = current.CommandLine,
                SignatureStatus = sig?.Status ?? SignatureStatus.Unknown,
                SignerCommonName = sig?.SignerCommonName ?? "",
                ParentPid = current.ParentPid,
                StartedAt = current.StartedAt,
            };

            // 父进程链本身就是「谁把它拉起来的」的证据，所以父进程也顺便探一次能不能挂起。
            if (depth > 0)
            {
                var (handle, error) = ProcessNative.TryOpenForClose(current.Pid);
                if (handle is null)
                {
                    node.IsProtected = true;
                    node.ProtectionReason = "打开被拒绝（Win32 错误 " + error + "）";
                }
                else
                {
                    handle.Dispose();
                }
            }

            result.Tree.Add(node);
            if (current.ParentPid <= 4) break;
            current = ProcessCatalog.Find(current.ParentPid);
        }
    }

    /// <summary>在最近一次扫描报告里找「能把这个进程拉起来」的项。</summary>
    public static List<TraceItem> FindLinks(ProcInfo process, ScanReport? report)
    {
        if (report is null) return new List<TraceItem>();
        var path = process.Path ?? "";
        var name = process.Name ?? "";
        if (path.Length == 0 && name.Length == 0) return new List<TraceItem>();

        return report.Items.Where(item =>
        {
            if (item.Category == TraceCategory.PopupSource) return false;
            if (!string.IsNullOrEmpty(item.ExecutablePath) &&
                string.Equals(item.ExecutablePath, path, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrEmpty(item.CommandLine) && path.Length > 0 &&
                item.CommandLine.Contains(path, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrEmpty(item.DisplayName) && name.Length > 0 &&
                item.DisplayName.Contains(Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }).Take(20).ToList();
    }

    private static string Trim(string text, int max) =>
        string.IsNullOrEmpty(text) ? "" : (text.Length <= max ? text : text[..max] + "…");

    /// <summary>UWP 外壳窗口里找真正的应用进程（子窗口里 pid 不同的那个）。</summary>
    private static int FindUwpChildPid(IntPtr parent, int hostPid)
    {
        var found = 0;
        try
        {
            WindowNative.EnumChildWindows(parent, (child, lparam) =>
            {
                var childPid = (int)WindowNative.PidOf(child);
                if (childPid > 0 && childPid != hostPid)
                {
                    found = childPid;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception)
        {
            return 0;
        }
        return found;
    }
}
