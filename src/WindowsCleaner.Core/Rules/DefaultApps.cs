using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace WindowsCleaner.Core.Rules;

/// <summary>一项「默认应用」的现状。</summary>
public sealed record DefaultAssociation(
    string Kind,
    string FriendlyKind,
    string? ProgId,
    string? AppName,
    string? Command,
    bool IsBrowser);

/// <summary>
/// 读「默认应用」（浏览器 / 邮件 / 音乐 / 视频 / 图片 等）。
///
/// 只读，不改：Win10/11 起**默认程序不允许程序化修改**（微软为了防止劫持，从 1803 起把
/// UserChoice 用哈希锁住了）。所以本工具的做法是——看清现状、告诉你现在是谁，
/// 要改就点按钮去 Windows 自己的「默认应用」页面改。这是唯一不违规也不折腾用户的路。
/// </summary>
public static class DefaultApps
{
    private static readonly (string Kind, string Friendly, bool IsUrl)[] Targets =
    {
        ("http", "网页（浏览器）", true),
        ("https", "加密网页（浏览器）", true),
        ("mailto", "邮件", true),
        (".mp3", "音乐", false),
        (".mp4", "视频", false),
        (".jpg", "图片", false),
        (".pdf", "PDF 文档", false),
    };

    public static List<DefaultAssociation> Read()
    {
        var list = new List<DefaultAssociation>();
        foreach (var (kind, friendly, isUrl) in Targets)
        {
            var progId = ReadProgId(kind, isUrl);
            var (appName, command) = ResolveApp(progId);
            list.Add(new DefaultAssociation(kind, friendly, progId,
                string.IsNullOrWhiteSpace(appName) ? FriendlyFromProgId(progId) : appName,
                command, isUrl && kind.StartsWith("http", StringComparison.OrdinalIgnoreCase)));
        }
        return list;
    }

    /// <summary>当前默认浏览器（中文名，取不到就是 ProgId 或「未设置」）。</summary>
    public static string CurrentBrowserName()
    {
        var entry = Read().FirstOrDefault(a => a.Kind == "http");
        if (entry is null || string.IsNullOrWhiteSpace(entry.ProgId)) return "未设置";
        return string.IsNullOrWhiteSpace(entry.AppName) ? entry.ProgId! : entry.AppName!;
    }

    private static string? ReadProgId(string kind, bool isUrl)
    {
        try
        {
            var path = isUrl
                ? $@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\{kind}\UserChoice"
                : $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{kind}\UserChoice";
            using var key = Registry.CurrentUser.OpenSubKey(path);
            var progId = key?.GetValue("ProgId") as string;
            return string.IsNullOrWhiteSpace(progId) ? null : progId;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>ProgId → 程序名 + 打开命令。值都在 HKCR 下，读不到就返回空。</summary>
    private static (string? AppName, string? Command) ResolveApp(string? progId)
    {
        if (string.IsNullOrWhiteSpace(progId)) return (null, null);
        try
        {
            using var progKey = Registry.ClassesRoot.OpenSubKey(progId);
            if (progKey is null) return (null, null);

            string? name = null;
            using (var app = progKey.OpenSubKey("Application"))
            {
                name = app?.GetValue("ApplicationName") as string;
                if (string.IsNullOrWhiteSpace(name)) name = app?.GetValue("FriendlyAppName") as string;
            }

            string? command = null;
            using (var open = progKey.OpenSubKey(@"shell\open\command"))
            {
                command = open?.GetValue(null) as string;
            }

            if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(command))
            {
                var (exe, _) = Core.Util.CmdLine.Split(command);
                if (!string.IsNullOrEmpty(exe)) name = Path.GetFileNameWithoutExtension(exe);
            }

            return (Clean(name), command);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }


    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

    /// <summary>
    /// UWP 应用的 ProgId 名常常是间接字符串（形如 <c>@{Microsoft.ZuneMusic_...?ms-resource://...}</c>），
    /// 直接显示会是一坨乱码。先用 SHLoadIndirectString 解析；解析不出来就显示「（系统应用）」，
    /// 绝不把 @{...} 原样端给用户。
    /// </summary>
    private static string? Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return name;
        var text = name.Trim();
        if (!text.StartsWith("@", StringComparison.Ordinal)) return text;

        try
        {
            var buffer = new StringBuilder(512);
            var hr = SHLoadIndirectString(text, buffer, buffer.Capacity, IntPtr.Zero);
            if (hr == 0)
            {
                var resolved = buffer.ToString();
                if (!string.IsNullOrWhiteSpace(resolved)) return resolved;
            }
        }
        catch (Exception)
        {
            // 解析失败走下面的兜底。
        }

        return "（系统应用）";
    }

    /// <summary>常见 ProgId 的中文/友好名（读不到 ApplicationName 时兜底）。</summary>
    private static string? FriendlyFromProgId(string? progId)
    {
        if (string.IsNullOrWhiteSpace(progId)) return null;
        var id = progId.ToLowerInvariant();
        if (id.Contains("chrome")) return "Google Chrome";
        if (id.Contains("edge") || id.Contains("msedge")) return "Microsoft Edge";
        if (id.Contains("firefox")) return "Mozilla Firefox";
        if (id.Contains("brave")) return "Brave";
        if (id.Contains("opera")) return "Opera";
        if (id.Contains("vivaldi")) return "Vivaldi";
        if (id.Contains("360") || id.Contains("qihoo")) return "360 浏览器";
        if (id.Contains("qqbrowser") || id.Contains("tencent")) return "QQ 浏览器";
        if (id.Contains("sogou")) return "搜狗浏览器";
        if (id.Contains("thunder")) return "迅雷";
        if (id.Contains("wps")) return "WPS";
        if (id.Contains("photos")) return "照片";
        if (id.Contains("zune") || id.Contains("media")) return "媒体播放器";
        return progId;
    }
}
