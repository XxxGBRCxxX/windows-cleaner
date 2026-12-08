using System.Text;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Util;

namespace WindowsCleaner.Worker.Reset;

/// <summary>备份清单里的一条。</summary>
public sealed class BackupItem
{
    public string Category { get; set; } = "";

    public string Path { get; set; } = "";

    public string Note { get; set; } = "";

    public bool Exists { get; set; }

    /// <summary>用户需要自己勾选确认的项（本工具不替用户复制）。</summary>
    public bool NeedsUserAction { get; set; } = true;

    public long? SizeBytes { get; set; }

    public string SizeText => SizeBytes is null ? "" : Human(SizeBytes.Value);

    public static string Human(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString(unit == 0 ? "0" : "0.0") + " " + units[unit];
    }
}

public sealed class BackupChecklist
{
    public List<BackupItem> Items { get; set; } = new();

    public List<string> InstalledApps { get; set; } = new();

    public DateTimeOffset GeneratedAt { get; set; } = DateTimeOffset.Now;

    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 重置前备份清单");
        sb.AppendLine();
        sb.AppendLine("> 这份清单由「WindowsCleaner」生成。**工具不会自动复制任何文件**，");
        sb.AppendLine("> 每一步都需要你自己确认并完成。");
        sb.AppendLine();
        sb.AppendLine("生成时间：" + GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine();

        foreach (var group in Items.GroupBy(i => i.Category))
        {
            sb.AppendLine("## " + group.Key);
            sb.AppendLine();
            foreach (var item in group)
            {
                sb.AppendLine($"- [ ] `{item.Path}`");
                if (!string.IsNullOrEmpty(item.Note)) sb.AppendLine("      " + item.Note);
                if (item.SizeBytes is not null) sb.AppendLine("      大致占用：" + item.SizeText);
                if (!item.Exists) sb.AppendLine("      （这个位置当前不存在）");
            }
            sb.AppendLine();
        }

        if (InstalledApps.Count > 0)
        {
            sb.AppendLine("## 已安装软件（重置后需要重装）");
            sb.AppendLine();
            foreach (var app in InstalledApps) sb.AppendLine("- [ ] " + app);
            sb.AppendLine();
        }

        sb.AppendLine("## 重置会丢失什么（逐条列清）");
        sb.AppendLine();
        sb.AppendLine("- 所有已安装的应用（包括微信、QQ、浏览器等，需要重装）");
        sb.AppendLine("- 用户 AppData / LocalAppData 里的应用配置与本地数据（聊天记录若在 AppData 会一起丢）");
        sb.AppendLine("- ProgramData 里的应用数据与授权文件");
        sb.AppendLine("- 所有第三方驱动（打印机、显卡之外的专用驱动需要重装）");
        sb.AppendLine("- 浏览器配置、书签、密码（未导出的话）");
        sb.AppendLine("- 系统设置与已加入的域/账户配置");
        sb.AppendLine();
        sb.AppendLine("注意：Windows 的「保留我的文件」也会移除应用与驱动，");
        sb.AppendLine("旧数据只会残留在 C:\\Windows.old 里，而且不是所有 AppData 都能保住。");
        return sb.ToString();
    }

    public string ToPlainText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("重置前备份清单（" + GeneratedAt.ToString("yyyy-MM-dd HH:mm") + "）");
        foreach (var group in Items.GroupBy(i => i.Category))
        {
            sb.AppendLine();
            sb.AppendLine("[" + group.Key + "]");
            foreach (var item in group) sb.AppendLine("  - " + item.Path + (item.Exists ? "" : "（不存在）"));
        }
        if (InstalledApps.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[已安装软件]");
            foreach (var app in InstalledApps) sb.AppendLine("  - " + app);
        }
        return sb.ToString();
    }
}

/// <summary>
/// 备份清单生成（任务书 3.6.2）。**只列清单、只算大小，绝不复制文件**。
/// AppData 里的目录按大小排序取前若干个，避免把几百个缓存目录全倒给用户。
/// </summary>
public static class BackupChecklistBuilder
{
    private static readonly string[] SkipDirNames =
    {
        "Temp", "tmp", "Cache", "cache", "Caches", "Crashpad", "Code Cache", "GPUCache",
        "CacheStorage", "Service Worker", "logs", "Logs", "Microsoft", "Packages",
        "D3DSCache", "NVIDIA", "AMD", "Intel", "Programs", "ConnectedDevicesPlatform",
        "Comms", "PlaceholderTileLogoFolder", "Publishers", "VirtualStore",
    };

    public static BackupChecklist Build(ScanReport? lastReport = null, int maxPerRoot = 20)
    {
        var checklist = new BackupChecklist();

        AddRoot(checklist, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "应用配置（Roaming）", maxPerRoot);
        AddRoot(checklist, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "应用配置（Local）", maxPerRoot);

        // 微信 / QQ 的聊天数据目录（这两个丢了最要命，单独列）。
        foreach (var (path, note) in WeChatQqCandidates())
        {
            checklist.Items.Add(new BackupItem
            {
                Category = "微信 / QQ 聊天数据",
                Path = path,
                Note = note,
                Exists = SafeExists(path),
                SizeBytes = SafeSize(path),
            });
        }

        foreach (var (path, note) in BrowserDataCandidates())
        {
            checklist.Items.Add(new BackupItem
            {
                Category = "浏览器数据（书签 / 密码需要自己导出）",
                Path = path,
                Note = note,
                Exists = SafeExists(path),
            });
        }

        foreach (var folder in new[]
        {
            Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic,
        })
        {
            var path = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (folder == Environment.SpecialFolder.UserProfile)
                path = Path.Combine(path, "Downloads");
            checklist.Items.Add(new BackupItem
            {
                Category = "标准文件夹",
                Path = path,
                Note = "整个文件夹复制到移动硬盘或网盘",
                Exists = SafeExists(path),
                SizeBytes = SafeSize(path),
            });
        }

        if (lastReport is not null)
        {
            checklist.InstalledApps = lastReport.Items
                .Where(i => i.Category == TraceCategory.UninstallEntry)
                .Select(i => i.DisplayName + (i.Evidence.GetValueOrDefault("版本") is { Length: > 0 } v ? " " + v : ""))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.CurrentCulture)
                .ToList();
        }

        return checklist;
    }

    private static void AddRoot(BackupChecklist checklist, string root, string category, int max)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        try
        {
            var dirs = Directory.EnumerateDirectories(root)
                .Where(d => !SkipDirNames.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
                .Select(d => (Path: d, Size: SafeSize(d) ?? 0))
                .OrderByDescending(x => x.Size)
                .Take(max)
                .ToList();

            foreach (var (path, size) in dirs)
            {
                checklist.Items.Add(new BackupItem
                {
                    Category = category,
                    Path = path,
                    Note = "应用配置目录；备份前请先退出对应程序",
                    Exists = true,
                    SizeBytes = size,
                });
            }
        }
        catch (Exception)
        {
            // 列不出来就算了，清单少几项比崩掉好。
        }
    }

    private static IEnumerable<(string Path, string Note)> WeChatQqCandidates()
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        yield return (Path.Combine(docs, "WeChat Files"), "微信 PC 版聊天记录（FileStorage / MsgAttach 都在里面）");
        yield return (Path.Combine(docs, "Tencent Files"), "QQ 聊天记录与接收的文件");
        yield return (Path.Combine(docs, "xwechat_files"), "新版微信（4.x）的聊天记录目录");
        yield return (Path.Combine(roaming, "Tencent", "WeChat"), "微信配置（不含聊天记录）");
        yield return (Path.Combine(local, "Tencent", "WeChat"), "微信本地缓存");
    }

    private static IEnumerable<(string Path, string Note)> BrowserDataCandidates()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return (Path.Combine(local, "Google", "Chrome", "User Data"), "Chrome：书签与密码请用浏览器自带导出，直接复制目录不一定能用");
        yield return (Path.Combine(local, "Microsoft", "Edge", "User Data"), "Edge：同上，先导出书签与密码");
        yield return (Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"), "Brave");
        yield return (Path.Combine(roaming, "Mozilla", "Firefox", "Profiles"), "Firefox 配置目录（书签/密码在 key4.db 与 logins.json 里，建议用导出功能）");
        yield return (Path.Combine(roaming, "Opera Software", "Opera Stable"), "Opera");
    }

    private static bool SafeExists(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>算目录大小，带时间与文件数上限，避免在几万个小文件上卡住界面。</summary>
    private static long? SafeSize(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            if (!Directory.Exists(path)) return null;

            long total = 0;
            var count = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                if (sw.ElapsedMilliseconds > 1500 || count++ > 20000) break;
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (Exception)
                {
                    // 单个文件读不到就跳过。
                }
            }
            return total;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
