using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;

namespace WindowsCleaner.Worker.Scan;

/// <summary>
/// 浏览器通知分流（任务书 3.1 第 5 步）。弹窗如果是浏览器的通知气泡，
/// 真正该撤销的是「站点通知权限」或「扩展」，而不是把浏览器当病毒删掉。
/// 这里做两件事：
/// 1）列出装了「通知权限」的扩展（Chrome 系的 manifest.json）；
/// 2）给出每个浏览器撤销站点通知的确切路径。
/// 站点级的授权记录在各浏览器的 Preferences 里、且格式随版本变化，本工具不硬解析，
/// 而是把入口指给用户——这比猜错要好。
/// </summary>
public sealed class BrowserNotificationScan : IScanProbe
{
    public string Name => "浏览器通知来源";

    private sealed record Browser(string Name, string UserDataDir, string SettingsHint);

    public Task<ProbeResult> RunAsync(ScanContext ctx, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var items = new List<TraceItem>();
        var problems = new List<string>();

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        var browsers = new[]
        {
            new Browser("Google Chrome", Path.Combine(local, "Google", "Chrome", "User Data"),
                "chrome://settings/content/notifications"),
            new Browser("Microsoft Edge", Path.Combine(local, "Microsoft", "Edge", "User Data"),
                "edge://settings/content/notifications"),
            new Browser("Brave", Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"),
                "brave://settings/content/notifications"),
            new Browser("Vivaldi", Path.Combine(local, "Vivaldi", "User Data"),
                "vivaldi://settings/content/notifications"),
            new Browser("360 安全浏览器", Path.Combine(local, "360Chrome", "Chrome", "User Data"),
                "在浏览器设置 → 高级 → 网站设置 → 通知 里撤销"),
            new Browser("QQ 浏览器", Path.Combine(local, "Tencent", "QQBrowser", "User Data"),
                "在浏览器设置 → 高级 → 网站设置 → 通知 里撤销"),
            new Browser("Opera", Path.Combine(roaming, "Opera Software", "Opera Stable"),
                "opera://settings/content/notifications"),
        };

        foreach (var browser in browsers)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(browser.UserDataDir)) continue;

            try
            {
                var profiles = Directory.EnumerateDirectories(browser.UserDataDir)
                    .Where(d => Path.GetFileName(d).Equals("Default", StringComparison.OrdinalIgnoreCase)
                                || Path.GetFileName(d).StartsWith("Profile ", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (var profile in profiles)
                {
                    var extensionsDir = Path.Combine(profile, "Extensions");
                    if (!Directory.Exists(extensionsDir)) continue;

                    foreach (var extDir in Directory.EnumerateDirectories(extensionsDir))
                    {
                        var extensionId = Path.GetFileName(extDir);
                        var versionDir = Directory.EnumerateDirectories(extDir).OrderByDescending(d => d).FirstOrDefault();
                        if (versionDir is null) continue;
                        var manifestPath = Path.Combine(versionDir, "manifest.json");
                        if (!File.Exists(manifestPath)) continue;

                        var manifest = ReadManifest(manifestPath);
                        if (manifest is null) continue;
                        if (!manifest.Value.HasNotifications) continue;

                        var name = manifest.Value.Name;
                        var sourceKey = "browser-ext|" + browser.Name + "|" + Path.GetFileName(profile) + "|" + extensionId;
                        var item = ctx.Item(TraceCategory.BrowserNotification,
                            $"{browser.Name} 扩展：{name}", sourceKey, null, null);
                        item.PersistenceChain.Add(browser.Name + " → " + Path.GetFileName(profile) + " → 扩展 " + extensionId);
                        item.Evidence["浏览器"] = browser.Name;
                        item.Evidence["配置文件"] = Path.GetFileName(profile);
                        item.Evidence["扩展 ID"] = extensionId;
                        item.Evidence["扩展目录"] = versionDir;
                        item.Evidence["权限"] = "notifications";
                        if (!string.IsNullOrEmpty(manifest.Value.Version)) item.Evidence["扩展版本"] = manifest.Value.Version!;
                        item.Detail = "这个扩展有通知权限，可以自己弹通知。如果弹窗长着浏览器的样子，先查它。" +
                                      "撤销方式：打开 " + browser.SettingsHint + " 或到扩展管理里停用它。";
                        item.Removal = null;
                        items.Add(ctx.Finalize(item, new RiskInput { CommandLine = name }));
                    }
                }

                // 每个装了扩展的浏览器给一条「去哪撤销站点通知」的提示条目。
                var hintKey = "browser-site|" + browser.Name;
                var hint = ctx.Item(TraceCategory.BrowserNotification,
                    $"{browser.Name}：站点通知权限入口", hintKey, null, null);
                hint.PersistenceChain.Add(browser.Name + " 的通知设置");
                hint.Evidence["浏览器"] = browser.Name;
                hint.Evidence["数据目录"] = browser.UserDataDir;
                hint.Evidence["撤销站点通知"] = browser.SettingsHint;
                hint.Detail = "浏览器的网页通知不是浏览器本身在弹，是某个站点获得了通知权限。到 " + browser.SettingsHint +
                              " 里逐条撤销，比卸载浏览器有效得多。";
                hint.Risk = RiskLevel.Info;
                hint.RiskReasons.Add("浏览器通知通道：撤销站点权限即可，不需要动浏览器本身");
                hint.Removal = null;
                items.Add(hint);
            }
            catch (UnauthorizedAccessException)
            {
                problems.Add(browser.Name + " 的扩展目录没有读权限");
            }
            catch (Exception ex)
            {
                problems.Add(browser.Name + " 扫描失败：" + ex.Message);
            }
        }

        // Windows 通知设置里注册的 toast 来源（浏览器与应用的 AUMID），作为补充证据。
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Notifications\Settings");
            if (key is not null)
            {
                foreach (var aumid in key.GetSubKeyNames())
                {
                    using var sub = key.OpenSubKey(aumid);
                    var enabled = sub?.GetValue("Enabled") as int?;
                    var sourceKey = "toast|" + aumid;
                    var item = ctx.Item(TraceCategory.BrowserNotification, "Windows 通知来源：" + Shorten(aumid), sourceKey);
                    item.PersistenceChain.Add("Windows 通知设置 → " + aumid);
                    item.Evidence["AUMID"] = aumid;
                    item.Evidence["全局开关"] = enabled is null ? "（未设置）" : (enabled == 1 ? "开" : "关");
                    item.Detail = "这是注册到 Windows 通知中心的来源之一。如果是它弹的窗，撤销入口在「设置 → 系统 → 通知」。";
                    item.Risk = RiskLevel.Info;
                    item.RiskReasons.Add("Windows 通知来源（只报告）");
                    item.Removal = null;
                    items.Add(item);
                }
            }
        }
        catch (Exception ex)
        {
            problems.Add("读通知设置失败：" + ex.Message);
        }

        sw.Stop();
        return Task.FromResult(problems.Count > 0
            ? ProbeResult.Partial(Name, items, string.Join("；", problems), sw.ElapsedMilliseconds)
            : ProbeResult.Ok(Name, items, sw.ElapsedMilliseconds));
    }

    private static string Shorten(string aumid)
    {
        var idx = aumid.IndexOf('!');
        var head = idx > 0 ? aumid[..idx] : aumid;
        var parts = head.Split('.');
        var name = parts.Length > 1 ? string.Join('.', parts.Take(parts.Length - 1)) : head;
        return name.Length > 60 ? name[..60] + "…" : name;
    }

    private static (string Name, string? Version, bool HasNotifications)? ReadManifest(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
            var version = root.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;

            var hasNotifications = false;
            if (root.TryGetProperty("permissions", out var perms) && perms.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in perms.EnumerateArray())
                {
                    if (p.ValueKind == JsonValueKind.String &&
                        string.Equals(p.GetString(), "notifications", StringComparison.OrdinalIgnoreCase))
                    {
                        hasNotifications = true;
                        break;
                    }
                }
            }

            if (name.StartsWith("__MSG_", StringComparison.Ordinal))
                name = ResolveMessage(path, name[6..].TrimEnd('_', ' ', '@')) ?? name;

            return (name, version, hasNotifications);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>manifest 里的 __MSG_xxx__ 是本地化键，去 _locales 找中文优先、英文其次。</summary>
    private static string? ResolveMessage(string manifestPath, string key)
    {
        var dir = Path.GetDirectoryName(manifestPath);
        if (dir is null) return null;
        var localesDir = Path.Combine(dir, "_locales");
        if (!Directory.Exists(localesDir)) return null;

        foreach (var loc in new[] { "zh_CN", "zh", "en" })
        {
            var file = Path.Combine(localesDir, loc, "messages.json");
            if (!File.Exists(file)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty(key, out var entry) &&
                    entry.TryGetProperty("message", out var msg))
                {
                    return msg.GetString();
                }
            }
            catch (Exception)
            {
                // 换下一个语言。
            }
        }
        return null;
    }
}
