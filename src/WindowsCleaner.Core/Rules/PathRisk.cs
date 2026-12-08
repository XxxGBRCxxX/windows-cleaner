namespace WindowsCleaner.Core.Rules;

/// <summary>路径落点分类。风险引擎的第一权重就来自它。</summary>
public enum PathFamily
{
    Unknown,
    System,          // %SystemRoot%\System32 / SysWOW64 / WinSxS / servicing
    ProgramFiles,    // Program Files、Program Files (x86)
    WindowsOther,    // Windows 根下其它位置（含 Windows\Temp → 单独一类）
    WindowsTemp,
    ProgramData,
    AppData,         // Roaming / Local / LocalLow
    UserTemp,
    UserProfile,     // Desktop / Documents / Downloads / 其它用户目录
    Other,
}

/// <summary>路径判定：纯字符串逻辑，不碰文件系统（存在性检查在别处）。</summary>
public static class PathRisk
{
    public static string SystemRoot =>
        Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";

    public static string System32 => Path.Combine(SystemRoot, "System32");

    public static string ProgramFiles =>
        Environment.GetEnvironmentVariable("ProgramFiles") ?? @"C:\Program Files";

    public static PathFamily Family(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return PathFamily.Unknown;

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return PathFamily.Unknown;
        }

        if (Under(full, Path.Combine(SystemRoot, "System32"))
            || Under(full, Path.Combine(SystemRoot, "SysWOW64"))
            || Under(full, Path.Combine(SystemRoot, "WinSxS"))
            || Under(full, Path.Combine(SystemRoot, "servicing")))
            return PathFamily.System;

        if (Under(full, Path.Combine(SystemRoot, "Temp"))) return PathFamily.WindowsTemp;

        if (Under(full, SystemRoot)) return PathFamily.WindowsOther;

        if (Under(full, ProgramFiles)
            || Under(full, Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)")
            || Under(full, Environment.GetEnvironmentVariable("ProgramW6432") ?? ProgramFiles))
            return PathFamily.ProgramFiles;

        var programData = Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData";
        if (Under(full, programData)) return PathFamily.ProgramData;

        // 任意用户的 AppData：按路径结构判断（不是只认当前用户，
        // 否则扫到别的账户目录时会一律判成「其它位置」而漏掉风险）。
        var usersRoot = UsersRoot();
        if (usersRoot.Length > 0 && Under(full, usersRoot))
        {
            var rest = full[(usersRoot.Length + 1)..];
            var segments = rest.Split('\\');
            if (segments.Length >= 3 && segments[1].Equals("AppData", StringComparison.OrdinalIgnoreCase))
            {
                var branch = segments[2];
                if (branch.Equals("Local", StringComparison.OrdinalIgnoreCase)
                    || branch.Equals("Roaming", StringComparison.OrdinalIgnoreCase)
                    || branch.Equals("LocalLow", StringComparison.OrdinalIgnoreCase))
                {
                    var lower = full.ToLowerInvariant();
                    if (lower.Contains(@"\temp\", StringComparison.Ordinal) || lower.EndsWith(@"\temp", StringComparison.Ordinal))
                        return PathFamily.UserTemp;
                    if (lower.Contains(@"\tmp\", StringComparison.Ordinal) || lower.EndsWith(@"\tmp", StringComparison.Ordinal))
                        return PathFamily.UserTemp;
                    return PathFamily.AppData;
                }
            }
            return PathFamily.UserProfile;
        }

        return PathFamily.Other;
    }

    /// <summary>用户目录的父目录（通常是 C:\Users）。</summary>
    public static string UsersRoot()
    {
        try
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrEmpty(profile) ? "" : (Path.GetDirectoryName(profile) ?? "");
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>该位置是否「普通用户可写」——流氓软件 90% 落在这里。</summary>
    public static bool IsUserWritable(PathFamily family) => family switch
    {
        PathFamily.AppData => true,
        PathFamily.UserTemp => true,
        PathFamily.UserProfile => true,
        PathFamily.ProgramData => true,
        PathFamily.WindowsTemp => true,
        _ => false,
    };

    public static string Describe(PathFamily family) => family switch
    {
        PathFamily.System => "系统目录",
        PathFamily.ProgramFiles => "程序安装目录",
        PathFamily.WindowsOther => "Windows 目录内非系统位置",
        PathFamily.WindowsTemp => "Windows 临时目录",
        PathFamily.ProgramData => "ProgramData",
        PathFamily.AppData => "用户 AppData 目录",
        PathFamily.UserTemp => "临时文件目录",
        PathFamily.UserProfile => "用户个人目录",
        PathFamily.Other => "其它位置",
        _ => "路径未知",
    };

    /// <summary>该路径是否属于「服务二进制不该出现的目录」（任务书 3.2.4）。</summary>
    public static bool IsSuspiciousServicePath(string? imagePath) => Family(imagePath) switch
    {
        PathFamily.AppData => true,
        PathFamily.UserTemp => true,
        PathFamily.UserProfile => true,
        PathFamily.ProgramData => true,
        PathFamily.WindowsTemp => true,
        _ => false,
    };

    public static bool Under(string fullPath, string root)
    {
        if (string.IsNullOrEmpty(root)) return false;
        var r = root.TrimEnd('\\') + "\\";
        return fullPath.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>可执行文件的「目录」签名展示用：同目录同签名是互拉检测的一条线索。</summary>
    public static string? DirectoryOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.GetDirectoryName(Path.GetFullPath(path));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
