namespace WindowsCleaner.Core.Rules;

/// <summary>进程的大类，用来在界面上打标签。</summary>
public enum ProcessKind
{
    Unknown,
    System,
    Shell,
    Chat,
    Game,
    Launcher,
    Music,
    Browser,
    Runtime,
    Security,
    DevTool,
    Cloud,
    Download,
    Office,
    ThisTool,
}

/// <summary>一个进程的「人话标签」。</summary>
public sealed record KnownProcess(
    string FriendlyName,
    ProcessKind Kind,
    string Badge,
    bool SystemLike,
    string? Note = null)
{
    public static readonly KnownProcess Unknown = new("", ProcessKind.Unknown, "", false);

    public bool IsKnown => Kind != ProcessKind.Unknown;
}

/// <summary>
/// 常用进程对照表。目的不是「查杀」，而是让一个普通用户看见
/// <c>steamwebhelper.exe</c> / <c>PCL.exe</c> / <c>javaw.exe</c> 时知道那是什么，
/// 不至于把 Steam 当病毒、把 PCL 启动器当木马。
///
/// 判定只看 exe 文件名（大小写不敏感），不看路径——同一款软件常装在多个位置。
/// 表里没有的一律 <see cref="ProcessKind.Unknown"/>，不猜。
/// </summary>
public static class KnownProcesses
{
    private sealed record Entry(string Exe, string Friendly, ProcessKind Kind, string Badge, string? Note);

    private static readonly Entry[] Table =
    {
        // ── 系统 / 外壳
        new("explorer.exe", "文件浏览器（桌面与任务栏）", ProcessKind.Shell, "桌面", "这是 Windows 的桌面外壳，不是浏览器"),
        new("svchost.exe", "系统后台服务的宿主", ProcessKind.System, "系统", null),
        new("lsass.exe", "登录与密码安全服务", ProcessKind.System, "系统", "系统核心，结束会导致立刻重启"),
        new("csrss.exe", "系统运行基础", ProcessKind.System, "系统", null),
        new("winlogon.exe", "登录界面", ProcessKind.System, "系统", null),
        new("wininit.exe", "系统初始化", ProcessKind.System, "系统", null),
        new("services.exe", "服务管理", ProcessKind.System, "系统", null),
        new("smss.exe", "会话管理", ProcessKind.System, "系统", null),
        new("dwm.exe", "窗口合成（画面显示）", ProcessKind.System, "系统", "结束会黑屏/闪屏"),
        new("fontdrvhost.exe", "字体渲染", ProcessKind.System, "系统", null),
        new("ctfmon.exe", "输入法与文字服务", ProcessKind.System, "系统", null),
        new("sihost.exe", "外壳基础服务", ProcessKind.System, "系统", null),
        new("taskhostw.exe", "后台任务宿主", ProcessKind.System, "系统", null),
        new("runtimebroker.exe", "应用权限代理", ProcessKind.System, "系统", null),
        new("searchhost.exe", "开始菜单搜索", ProcessKind.System, "系统", null),
        new("searchindexer.exe", "文件搜索索引", ProcessKind.System, "系统", null),
        new("shellexperiencehost.exe", "系统通知与音量面板", ProcessKind.System, "系统", null),
        new("startmenuexperiencehost.exe", "开始菜单", ProcessKind.System, "系统", null),
        new("textinputhost.exe", "触屏/手写输入", ProcessKind.System, "系统", null),
        new("registry", "注册表（内核）", ProcessKind.System, "系统", null),
        new("memory compression", "内存压缩", ProcessKind.System, "系统", null),
        new("system", "系统内核", ProcessKind.System, "系统", "不是普通程序，任何工具都不该动它"),

        // ── 安全软件
        new("msmpeng.exe", "Windows Defender 实时保护", ProcessKind.Security, "安全", null),
        new("mpdefendercoreservice.exe", "Windows Defender 核心服务", ProcessKind.Security, "安全", null),
        new("nissrv.exe", "Windows Defender 网络检查", ProcessKind.Security, "安全", null),
        new("securityhealthservice.exe", "Windows 安全中心", ProcessKind.Security, "安全", null),
        new("360tray.exe", "360 安全卫士托盘", ProcessKind.Security, "安全", null),
        new("huoronghipsdaemon.exe", "火绒安全", ProcessKind.Security, "安全", null),
        new("sguard64.exe", "腾讯游戏反作弊（ACE）", ProcessKind.Security, "反作弊", "游戏反作弊常驻组件，退出游戏后一般会自己走"),
        new("ace-tray.exe", "腾讯 ACE 反作弊托盘", ProcessKind.Security, "反作弊", null),

        // ── 游戏平台 / 启动器
        new("steam.exe", "Steam 游戏平台", ProcessKind.Game, "游戏平台", null),
        new("steamwebhelper.exe", "Steam 内置网页组件", ProcessKind.Game, "游戏平台", "Steam 的一部分，关掉它 Steam 界面会白屏"),
        new("steamservice.exe", "Steam 服务", ProcessKind.Game, "游戏平台", null),
        new("gameoverlayui.exe", "Steam 游戏内浮层", ProcessKind.Game, "游戏平台", null),
        new("wegame.exe", "WeGame 游戏平台", ProcessKind.Game, "游戏平台", null),
        new("wegamehelper.exe", "WeGame 助手", ProcessKind.Game, "游戏平台", null),
        new("tencentdl.exe", "WeGame 下载组件", ProcessKind.Game, "游戏平台", null),
        new("epicgameslauncher.exe", "Epic 游戏平台", ProcessKind.Game, "游戏平台", null),
        new("battle.net.exe", "暴雪战网", ProcessKind.Game, "游戏平台", null),
        new("ubisoftconnect.exe", "育碧游戏平台", ProcessKind.Game, "游戏平台", null),
        new("eadesktop.exe", "EA 游戏平台", ProcessKind.Game, "游戏平台", null),
        new("riotclientservices.exe", "拳头游戏客户端", ProcessKind.Game, "游戏平台", null),
        new("pcl.exe", "PCL 我的世界启动器", ProcessKind.Launcher, "游戏启动器", "Minecraft 第三方启动器，不是病毒"),
        new("pcl2.exe", "PCL2 我的世界启动器", ProcessKind.Launcher, "游戏启动器", null),
        new("hmcl.exe", "HMCL 我的世界启动器", ProcessKind.Launcher, "游戏启动器", null),
        new("minecraft.exe", "我的世界（Java 版）", ProcessKind.Game, "游戏", null),

        // ── 聊天 / 社交
        new("qq.exe", "QQ", ProcessKind.Chat, "聊天", null),
        new("qqprotect.exe", "QQ 安全组件", ProcessKind.Chat, "聊天", null),
        new("qqexternal.exe", "QQ 外部组件", ProcessKind.Chat, "聊天", null),
        new("wechat.exe", "微信", ProcessKind.Chat, "聊天", null),
        new("weixin.exe", "微信（新版）", ProcessKind.Chat, "聊天", null),
        new("wechatappex.exe", "微信小程序 / 内置浏览器", ProcessKind.Chat, "聊天", "一个目录里出现多个是正常的，微信就这德行"),
        new("dingtalk.exe", "钉钉", ProcessKind.Chat, "办公", null),
        new("wework.exe", "企业微信", ProcessKind.Chat, "办公", null),
        new("telegram.exe", "Telegram", ProcessKind.Chat, "聊天", null),
        new("discord.exe", "Discord", ProcessKind.Chat, "聊天", null),

        // ── 音乐 / 视频
        new("cloudmusic.exe", "网易云音乐", ProcessKind.Music, "音乐", null),
        new("neteasecloudmusic.exe", "网易云音乐", ProcessKind.Music, "音乐", null),
        new("qqmusic.exe", "QQ 音乐", ProcessKind.Music, "音乐", null),
        new("kugou.exe", "酷狗音乐", ProcessKind.Music, "音乐", null),
        new("spotify.exe", "Spotify", ProcessKind.Music, "音乐", null),
        new("potplayermini64.exe", "PotPlayer 播放器", ProcessKind.Music, "播放器", null),
        new("vlc.exe", "VLC 播放器", ProcessKind.Music, "播放器", null),

        // ── 浏览器
        new("chrome.exe", "Google Chrome", ProcessKind.Browser, "浏览器", "一个浏览器开很多个进程是正常的"),
        new("msedge.exe", "Microsoft Edge", ProcessKind.Browser, "浏览器", null),
        new("firefox.exe", "Firefox", ProcessKind.Browser, "浏览器", null),
        new("brave.exe", "Brave", ProcessKind.Browser, "浏览器", null),
        new("opera.exe", "Opera", ProcessKind.Browser, "浏览器", null),
        new("360chrome.exe", "360 浏览器", ProcessKind.Browser, "浏览器", null),
        new("360se.exe", "360 安全浏览器", ProcessKind.Browser, "浏览器", null),
        new("qqbrowser.exe", "QQ 浏览器", ProcessKind.Browser, "浏览器", null),
        new("sogouexplorer.exe", "搜狗浏览器", ProcessKind.Browser, "浏览器", null),
        new("vivaldi.exe", "Vivaldi", ProcessKind.Browser, "浏览器", null),

        // ── 运行时 / 开发工具
        new("java.exe", "Java 运行时", ProcessKind.Runtime, "运行时", "很多游戏（尤其我的世界）靠它运行"),
        new("javaw.exe", "Java 运行时（无窗口）", ProcessKind.Runtime, "运行时", "我的世界、IDE 常用它，不是病毒"),
        new("javaws.exe", "Java Web Start", ProcessKind.Runtime, "运行时", null),
        new("python.exe", "Python", ProcessKind.Runtime, "运行时", null),
        new("pythonw.exe", "Python（无窗口）", ProcessKind.Runtime, "运行时", null),
        new("node.exe", "Node.js", ProcessKind.Runtime, "运行时", null),
        new("dotnet.exe", ".NET 运行时", ProcessKind.Runtime, "运行时", null),
        new("code.exe", "VS Code 编辑器", ProcessKind.DevTool, "开发", null),
        new("devenv.exe", "Visual Studio", ProcessKind.DevTool, "开发", null),
        new("idea64.exe", "IntelliJ IDEA", ProcessKind.DevTool, "开发", null),
        new("pycharm64.exe", "PyCharm", ProcessKind.DevTool, "开发", null),
        new("studio64.exe", "Android Studio", ProcessKind.DevTool, "开发", null),
        new("git.exe", "Git", ProcessKind.DevTool, "开发", null),
        new("cmd.exe", "命令提示符", ProcessKind.DevTool, "命令行", null),
        new("powershell.exe", "PowerShell", ProcessKind.DevTool, "命令行", null),
        new("pwsh.exe", "PowerShell 7", ProcessKind.DevTool, "命令行", null),
        new("windowsterminal.exe", "Windows 终端", ProcessKind.DevTool, "命令行", null),
        new("wt.exe", "Windows 终端", ProcessKind.DevTool, "命令行", null),

        // ── 云同步 / 下载 / 办公
        new("onedrive.exe", "OneDrive 云同步", ProcessKind.Cloud, "云同步", null),
        new("dropbox.exe", "Dropbox", ProcessKind.Cloud, "云同步", null),
        new("baidunetdisk.exe", "百度网盘", ProcessKind.Cloud, "云盘", null),
        new("aliyundrive.exe", "阿里云盘", ProcessKind.Cloud, "云盘", null),
        new("thunder.exe", "迅雷", ProcessKind.Download, "下载", null),
        new("qbittorrent.exe", "qBittorrent", ProcessKind.Download, "下载", null),
        new("wps.exe", "WPS Office", ProcessKind.Office, "办公", null),
        new("et.exe", "WPS 表格", ProcessKind.Office, "办公", null),
        new("wpp.exe", "WPS 演示", ProcessKind.Office, "办公", null),
        new("winword.exe", "Word", ProcessKind.Office, "办公", null),
        new("excel.exe", "Excel", ProcessKind.Office, "办公", null),
        new("notepad.exe", "记事本", ProcessKind.Office, "办公", null),

        // ── 本工具自己
        new("windowscleaner.exe", "WindowsCleaner（界面）", ProcessKind.ThisTool, "本工具", null),
        new("windowscleanerworker.exe", "WindowsCleaner（后台扫描）", ProcessKind.ThisTool, "本工具", null),
        new("windowscleanerelevator.exe", "WindowsCleaner（提权执行器）", ProcessKind.ThisTool, "本工具", null),
        new("windowscleaner.exe", "WindowsCleaner（单文件）", ProcessKind.ThisTool, "本工具", null),
    };

    private static readonly Dictionary<string, Entry> Lookup =
        Table.GroupBy(e => e.Exe, StringComparer.OrdinalIgnoreCase)
             .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>按 exe 名（或带路径的名字）查标签；查不到返回 Unknown，不猜。</summary>
    public static KnownProcess Describe(string? exeNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(exeNameOrPath)) return KnownProcess.Unknown;
        var name = exeNameOrPath.Trim();
        var slash = name.LastIndexOfAny(new[] { '\\', '/' });
        if (slash >= 0) name = name[(slash + 1)..];

        if (!Lookup.TryGetValue(name, out var entry)) return KnownProcess.Unknown;
        var systemLike = entry.Kind == ProcessKind.System;
        return new KnownProcess(entry.Friendly, entry.Kind, entry.Badge, systemLike, entry.Note);
    }

    /// <summary>是不是本工具自己的进程。</summary>
    public static bool IsThisTool(string? name) => Describe(name).Kind == ProcessKind.ThisTool;

    /// <summary>设置页「常用进程对照」用：按类别分组。</summary>
    public static IReadOnlyList<(string Category, IReadOnlyList<(string Exe, string Friendly)> Items)> ByCategory()
    {
        var order = new[]
        {
            ProcessKind.ThisTool, ProcessKind.System, ProcessKind.Shell, ProcessKind.Security,
            ProcessKind.Chat, ProcessKind.Game, ProcessKind.Launcher, ProcessKind.Music,
            ProcessKind.Browser, ProcessKind.Runtime, ProcessKind.DevTool,
            ProcessKind.Cloud, ProcessKind.Download, ProcessKind.Office,
        };

        return order.Select(kind => (
            Category: CategoryName(kind),
            Items: (IReadOnlyList<(string, string)>)Table
                .Where(e => e.Kind == kind)
                .Select(e => (e.Exe, e.Friendly))
                .OrderBy(x => x.Exe, StringComparer.OrdinalIgnoreCase)
                .ToList()))
            .Where(g => g.Items.Count > 0)
            .ToList();
    }

    public static string CategoryName(ProcessKind kind) => kind switch
    {
        ProcessKind.System => "系统",
        ProcessKind.Shell => "桌面与外壳",
        ProcessKind.Chat => "聊天与办公沟通",
        ProcessKind.Game => "游戏与游戏平台",
        ProcessKind.Launcher => "游戏启动器",
        ProcessKind.Music => "音乐与播放器",
        ProcessKind.Browser => "浏览器",
        ProcessKind.Runtime => "运行环境",
        ProcessKind.Security => "安全软件",
        ProcessKind.DevTool => "开发工具",
        ProcessKind.Cloud => "云同步 / 网盘",
        ProcessKind.Download => "下载工具",
        ProcessKind.Office => "办公软件",
        ProcessKind.ThisTool => "本工具",
        _ => "未标注",
    };
}
