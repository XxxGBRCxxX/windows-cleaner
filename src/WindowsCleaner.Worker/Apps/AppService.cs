using System.Diagnostics;
using System.Runtime.InteropServices;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Rules;

namespace WindowsCleaner.Worker.Apps;

/// <summary>
/// 「默认应用」与「浏览器初始页」的桥。
///
/// 两个老实话写在这里：
///   1. Win10/11 起默认程序不允许程序化修改（UserChoice 有哈希锁），所以只读 + 给入口；
///   2. 浏览器初始页只在浏览器没运行时才改，改前备份 Preferences。
/// </summary>
public static class AppService
{
    /// <summary>默认应用清单（只读）。</summary>
    public static object Defaults()
    {
        var items = DefaultApps.Read();
        return new
        {
            items,
            browser = DefaultApps.CurrentBrowserName(),
            note = "Windows 不允许程序直接改默认程序（UserChoice 有哈希锁），所以要改请点「打开默认应用设置」，在系统界面里选。",
        };
    }

    /// <summary>各浏览器配置文件的初始页现状。</summary>
    public static object BrowserStartups()
    {
        var profiles = BrowserStartupManager.Read();
        var risky = profiles.Count(p => p.StartupUrls.Count > 0 && !BrowserStartupManager.IsTrustedHomepage(p.StartupUrls[0]));
        return new
        {
            profiles,
            risky,
            note = profiles.Count == 0
                ? "没有找到可读的浏览器配置（可能没装，或者用的是本工具不认识的浏览器）。"
                : "启动页被改是常见的手段：装个软件，浏览器一开就自动跳到某个导航站。这里能看清是谁在改，也能一键改回空白页。",
        };
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr ShellExecuteW(IntPtr hwnd, string operation, string file, string? parameters,
        string? directory, int showCmd);

    /// <summary>把某个浏览器配置的启动页改回空白页。</summary>
    public static (bool Ok, string Message) ResetBrowser(string? browser, string? profileDir)
    {
        if (string.IsNullOrWhiteSpace(browser) || string.IsNullOrWhiteSpace(profileDir))
            return (false, "参数不完整。");

        var entry = BrowserStartupManager.Read()
            .FirstOrDefault(p => p.Browser == browser && p.ProfileDir.Equals(profileDir, StringComparison.OrdinalIgnoreCase));

        if (entry is null) return (false, "找不到这个浏览器配置（可能刚被删了）。");
        return BrowserStartupManager.ResetToBlank(entry);
    }

    /// <summary>
    /// 打开系统设置页 / 网址 / 目录。只放行三类目标：
    /// <c>ms-settings:</c>、<c>http(s)://</c>，以及已存在的本地路径。
    /// 别的（尤其是任意命令）一律拒绝——这个通道不能让上层随便执行东西。
    /// </summary>
    public static (bool Ok, string Message) OpenShell(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return (false, "没有要打开的目标。");
        var t = target.Trim();

        var isSettings = t.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase)
                         || t.StartsWith("ms-settings\\", StringComparison.OrdinalIgnoreCase);
        var isUrl = t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var isPath = File.Exists(t) || Directory.Exists(t);

        if (!isSettings && !isUrl && !isPath)
            return (false, "只允许打开系统设置页、网址或已存在的路径，拒绝：" + t);

        try
        {
            // 用 ShellExecuteW 而不是 Process.Start：
            // 后者的 UseShellExecute 会带上当前工作目录，工作目录拿不到权限时
            // 连 ms-settings: 这种协议都会报「拒绝访问」（实测踩过）。
            // 目录走 Shell 接口（避免提权进程里 explorer.exe 0xc0000142），网址/设置页走 ShellExecute
            if (isPath && Directory.Exists(t))
            {
                var opened = WindowsCleaner.Core.Util.FolderOpener.Reveal(t);
                if (!opened.Ok) return (false, opened.Message);
                ActivityLog.Info("apps", "打开目录：" + t);
                return (true, "已打开：" + t);
            }

            var rc = ShellExecuteW(IntPtr.Zero, "open", t, null, null, 1);

            // 返回值 <= 32 都是错误码
            if (rc.ToInt64() <= 32)
                return (false, "打开失败（ShellExecute 返回 " + rc.ToInt64() + "）");

            ActivityLog.Info("apps", "打开：" + t);
            return (true, "已打开：" + t);
        }
        catch (Exception ex)
        {
            return (false, "打开失败：" + ex.Message);
        }
    }
}
