using System.Text.Json;
using System.Text.Json.Nodes;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Util;

namespace WindowsCleaner.Core.Rules;

/// <summary>一个浏览器配置文件的「初始页」现状。</summary>
public sealed record BrowserStartup(
    string Browser,
    string ProfileName,
    string ProfileDir,
    string? Homepage,
    List<string> StartupUrls,
    string StartupMode,
    bool Running,
    bool CanReset,
    string? Note);

/// <summary>
/// 浏览器初始页（启动页 / 主页）的读取与「改回空白页」。
///
/// 为什么只做这几个浏览器：Chromium 系（Chrome / Edge / Brave / Vivaldi / 360 / QQ）都用
/// `User Data\&lt;Profile&gt;\Preferences` 这一份 JSON，字段也一样；Firefox 用 prefs.js（JS 文本）。
/// 其余浏览器各写各的，硬猜只会把用户的配置写坏——所以只读、只给入口。
///
/// 写操作的边界（很重要）：
///   · 只在浏览器**没在运行**时写（运行中写会被它退出时覆盖，等于白改）；
///   · 写之前先把 Preferences 备份到 backups 目录；
///   · 只动 session.restore_on_startup / session.startup_urls / homepage 三个字段，
///     其余 JSON 原样保留（用 JsonNode 局部修改，不重新序列化整个对象）。
/// </summary>
public static class BrowserStartupManager
{
    private sealed record Target(string Browser, string UserDataDir, bool IsChromium, string ExeNames, string NewTabUrl);

    private static IEnumerable<Target> Targets()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        yield return new("Google Chrome", Path.Combine(local, "Google", "Chrome", "User Data"), true, "chrome", "chrome://newtab");
        yield return new("Microsoft Edge", Path.Combine(local, "Microsoft", "Edge", "User Data"), true, "msedge", "edge://newtab");
        yield return new("Brave", Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"), true, "brave", "brave://newtab");
        yield return new("Vivaldi", Path.Combine(local, "Vivaldi", "User Data"), true, "vivaldi", "vivaldi://newtab");
        yield return new("360 安全浏览器", Path.Combine(local, "360Chrome", "Chrome", "User Data"), true, "360chrome", "chrome://newtab");
        yield return new("QQ 浏览器", Path.Combine(local, "Tencent", "QQBrowser", "User Data"), true, "qqbrowser", "chrome://newtab");
        yield return new("Mozilla Firefox", Path.Combine(roaming, "Mozilla", "Firefox", "Profiles"), false, "firefox", "about:blank");
    }

    public static List<BrowserStartup> Read()
    {
        var list = new List<BrowserStartup>();
        foreach (var target in Targets())
        {
            if (!Directory.Exists(target.UserDataDir)) continue;
            var running = IsRunning(target.ExeNames);
            try
            {
                if (target.IsChromium)
                {
                    foreach (var profile in Directory.EnumerateDirectories(target.UserDataDir))
                    {
                        var name = Path.GetFileName(profile);
                        if (!name.Equals("Default", StringComparison.OrdinalIgnoreCase) &&
                            !name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase)) continue;

                        var prefs = Path.Combine(profile, "Preferences");
                        if (!File.Exists(prefs)) continue;

                        var entry = ReadChromium(target, name, profile, prefs, running);
                        if (entry is not null) list.Add(entry);
                    }
                }
                else
                {
                    foreach (var profile in Directory.EnumerateDirectories(target.UserDataDir))
                    {
                        var prefs = Path.Combine(profile, "prefs.js");
                        if (!File.Exists(prefs)) continue;
                        var entry = ReadFirefox(target, profile, prefs, running);
                        if (entry is not null) list.Add(entry);
                    }
                }
            }
            catch (Exception ex)
            {
                list.Add(new BrowserStartup(target.Browser, "（读取失败）", target.UserDataDir, null,
                    new List<string>(), "未知", running, false, ex.Message));
            }
        }
        return list;
    }

    private static BrowserStartup? ReadChromium(Target target, string profileName, string profileDir, string prefsPath, bool running)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(prefsPath));
        var root = doc.RootElement;

        string? homepage = null;
        if (root.TryGetProperty("homepage", out var hp) && hp.ValueKind == JsonValueKind.String)
            homepage = hp.GetString();

        var urls = new List<string>();
        var mode = "打开新标签页";
        if (root.TryGetProperty("session", out var session))
        {
            if (session.TryGetProperty("startup_urls", out var su) && su.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in su.EnumerateArray())
                {
                    if (u.ValueKind == JsonValueKind.String && u.GetString() is { Length: > 0 } s) urls.Add(s);
                }
            }

            if (session.TryGetProperty("restore_on_startup", out var ros) && ros.TryGetInt32(out var code))
            {
                mode = code switch
                {
                    1 => "打开新标签页",
                    4 => "打开指定网页",
                    5 => "继续上次的页面",
                    _ => "未知（" + code + "）",
                };
            }
        }

        var note = urls.Count > 0 && !IsTrustedHomepage(urls[0])
            ? "启动页不是常见网站，如果是被人改的，可以点「改回空白页」"
            : null;

        return new BrowserStartup(target.Browser, profileName, profileDir, homepage, urls, mode, running,
            CanReset: !running, note);
    }

    private static BrowserStartup? ReadFirefox(Target target, string profileDir, string prefsPath, bool running)
    {
        string? homepage = null;
        var page = "";
        foreach (var line in File.ReadLines(prefsPath))
        {
            if (line.Contains("browser.startup.homepage", StringComparison.Ordinal) && line.Contains("user_pref", StringComparison.Ordinal))
            {
                var start = line.IndexOf('"');
                var end = line.LastIndexOf('"');
                if (start >= 0 && end > start) homepage = line.Substring(start + 1, end - start - 1);
            }
            else if (line.Contains("browser.startup.page", StringComparison.Ordinal) && line.Contains("user_pref", StringComparison.Ordinal))
            {
                var idx = line.LastIndexOf(',');
                if (idx > 0) page = line[(idx + 1)..].Trim(' ', ')', ';');
            }
        }

        if (homepage is null && page.Length == 0) return null;

        var mode = page switch
        {
            "0" => "空白页",
            "1" => "主页",
            "3" => "继续上次的页面",
            "" => "默认（主页）",
            _ => "未知（" + page + "）",
        };

        return new BrowserStartup(target.Browser, Path.GetFileName(profileDir), profileDir, homepage,
            homepage is null ? new List<string>() : new List<string> { homepage }, mode, running,
            CanReset: false, "Firefox 的配置是脚本文件，本工具只读不改；要改请打开浏览器设置");
    }

    /// <summary>把 chromium 系的启动页改回空白页（先备份，且浏览器必须在运行之外）。</summary>
    public static (bool Ok, string Message) ResetToBlank(BrowserStartup entry)
    {
        if (!entry.CanReset)
        {
            return (false, entry.Running
                ? "这个浏览器正在运行。请先完全退出浏览器（含后台），否则改了会被覆盖。"
                : "这个浏览器的配置本工具不支持修改，请打开它的设置页改。");
        }

        var prefsPath = Path.Combine(entry.ProfileDir, "Preferences");
        if (!File.Exists(prefsPath)) return (false, "找不到配置文件：" + prefsPath);

        try
        {
            AppPaths.EnsureAll();
            var backup = Path.Combine(AppPaths.BackupsDir,
                "browser-" + SafeName(entry.Browser) + "-" + AppPaths.Stamp() + "-Preferences.json");
            File.Copy(prefsPath, backup, overwrite: true);

            var node = JsonNode.Parse(File.ReadAllText(prefsPath));
            if (node is not JsonObject obj) return (false, "配置文件格式不认识，已放弃修改（备份在 " + backup + "）");

            var session = obj["session"] as JsonObject;
            if (session is null)
            {
                session = new JsonObject();
                obj["session"] = session;
            }

            session["restore_on_startup"] = 1;      // 1 = 打开新标签页
            session["startup_urls"] = new JsonArray(); // 清空被强制打开的网页

            obj["homepage"] = NewTabOf(entry.Browser);
            obj["homepage_is_newtabpage"] = true;

            var json = obj.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
            File.WriteAllText(prefsPath, json, new System.Text.UTF8Encoding(false));

            ActivityLog.Audit("browser", $"把 {entry.Browser}（{entry.ProfileName}）的启动页改回空白页，备份：{backup}");
            return (true, "已改回空白页。原配置备份在：" + backup +
                          "\r\n下次打开浏览器会看到新标签页；如果它又变回来，说明还有东西在改它——到「复活链检查」看看。");
        }
        catch (Exception ex)
        {
            return (false, "修改失败：" + ex.Message);
        }
    }

    private static string NewTabOf(string browser) => browser switch
    {
        "Microsoft Edge" => "edge://newtab",
        "Brave" => "brave://newtab",
        "Vivaldi" => "vivaldi://newtab",
        _ => "chrome://newtab",
    };

    /// <summary>常见的「正常」主页：空白页、搜索引擎、门户。不是就提示一下，不擅自改。</summary>
    public static bool IsTrustedHomepage(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return true;
        var u = url.Trim().ToLowerInvariant();
        if (u.StartsWith("about:") || u.StartsWith("chrome://") || u.StartsWith("edge://") ||
            u.StartsWith("brave://") || u.StartsWith("vivaldi://")) return true;

        string[] trusted =
        {
            "baidu.com", "google.com", "bing.com", "so.com", "sogou.com", "360.cn", "hao123.com",
            "qq.com", "163.com", "sina.com.cn", "zhihu.com", "taobao.com", "jd.com", "bilibili.com",
            "github.com", "microsoft.com", "msn.com", "wikipedia.org", "youtube.com",
        };
        return trusted.Any(t => u.Contains(t, StringComparison.Ordinal));
    }

    private static bool IsRunning(string exeNames) =>
        Core.Wmi.ProcessCatalog.Snapshot()
            .Any(p => p.Name.Equals(exeNames + ".exe", StringComparison.OrdinalIgnoreCase));

    private static string SafeName(string raw)
    {
        var text = new string(raw.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
        return text.Length == 0 ? "browser" : (text.Length > 40 ? text[..40] : text);
    }
}
