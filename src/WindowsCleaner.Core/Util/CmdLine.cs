using System.Text.RegularExpressions;

namespace WindowsCleaner.Core.Util;

/// <summary>
/// 命令行解析。注册表启动项、计划任务动作、服务 ImagePath 全都只是一行字符串，
/// 「真正的可执行文件是谁」必须靠这一份解析，不能各写一套。
/// 纯逻辑、零 Windows 依赖，便于单测。
/// </summary>
public static partial class CmdLine
{
    [GeneratedRegex(@"\s-+enc(odedcommand)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex EncodedSwitchRegex();

    [GeneratedRegex(@"frombase64string", RegexOptions.IgnoreCase)]
    private static partial Regex FromBase64Regex();

    /// <summary>
    /// 把一行命令拆成「可执行文件路径」与「剩余参数」。
    /// 处理：引号包裹、不带引号但路径含空格（逐个候选前缀尝试存在性）、环境变量、
    /// rundll32 的 dll 形式、以及裸命令名（如 explorer.exe）落到系统目录。
    /// </summary>
    public static (string? ExePath, string Args) Split(string? commandLine)
    {
        var raw = (commandLine ?? string.Empty).Trim();
        if (raw.Length == 0) return (null, string.Empty);

        if (raw[0] == '"')
        {
            var end = raw.IndexOf('"', 1);
            if (end > 0)
            {
                var quoted = raw.Substring(1, end - 1);
                return (Normalize(quoted), raw[(end + 1)..].Trim());
            }
            // 只有开引号没有闭引号：退回按空格切。
        }

        // 不带引号：先按空格逐段累加，取「最长且真实存在」的前缀。
        // 必须取最长的那个：本机就真有一个叫 D:\DeepSeek 的文件，
        // 取第一个存在的会把 "C:\Program Files\..." 切错。
        var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var acc = string.Empty;
        var bestIndex = -1;
        string? bestPath = null;
        for (var i = 0; i < parts.Length; i++)
        {
            acc = acc.Length == 0 ? parts[i] : acc + " " + parts[i];
            var candidate = Normalize(acc);
            if (candidate is not null && FileExistsSafe(candidate))
            {
                bestIndex = i;
                bestPath = candidate;
            }
        }
        if (bestIndex >= 0 && bestPath is not null)
        {
            return (bestPath, string.Join(' ', parts.Skip(bestIndex + 1)));
        }

        // 都不存在：如果第一个词像可执行文件，就认第一个词（文件可能已被删）。
        var first = Normalize(parts[0]);
        if (first is not null && LooksLikeExecutable(first))
        {
            return (first, string.Join(' ', parts.Skip(1)));
        }

        // 最后兜底：整串当一个裸命令（例如 cmd /c 后面还有一层）。
        return (null, raw);
    }

    public static bool LooksLikeExecutable(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".com", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".scr", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>展开 %VAR% 与 %SystemRoot%\System32 这类前缀；不展开 ~ 与 %USERPROFILE% 之外的壳变量。</summary>
    public static string ExpandEnv(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains('%')) return value;
        try
        {
            return Environment.ExpandEnvironmentVariables(value);
        }
        catch (ArgumentException)
        {
            return value;
        }
    }

    /// <summary>
    /// 规范化一个 exe 路径：展开环境变量、去掉引号、去首尾空白；
    /// 裸文件名（无目录）补 %SystemRoot%\System32；仍不存在则原样返回（保留可解释性）。
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var p = ExpandEnv(path.Trim().Trim('"').Trim());
        if (p.Length == 0) return null;

        if (p.StartsWith(@"\??\")) p = p[4..];
        if (p.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            p = Environment.GetEnvironmentVariable("SystemRoot") + p[11..];

        p = p.Replace('/', '\\');

        var hasDir = p.Contains('\\');
        if (!hasDir)
        {
            var sys = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), p);
            if (FileExistsSafe(sys)) return sys;
            var sysWow = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "SysWOW64", p);
            if (FileExistsSafe(sysWow)) return sysWow;
            return sys;
        }

        // 相对路径（很少见，但 ImagePath 里真有）以 Windows 目录为基准。
        if (!Path.IsPathRooted(p))
        {
            var win = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
            var candidate = Path.Combine(win, p);
            if (FileExistsSafe(candidate)) return candidate;
        }

        return p;
    }

    /// <summary>是否带「编码后的命令」特征——这是无文件落地的典型标志。</summary>
    public static bool LooksEncoded(string? args)
    {
        if (string.IsNullOrWhiteSpace(args)) return false;
        return EncodedSwitchRegex().IsMatch(args) || FromBase64Regex().IsMatch(args);
    }

    /// <summary>从 rundll32 风格命令行里抠出 dll 路径（"rundll32.exe C:\x\a.dll,Entry"）。</summary>
    public static string? RundllDll(string? commandLine)
    {
        var (exe, args) = Split(commandLine);
        if (exe is null || !exe.EndsWith("rundll32.exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (string.IsNullOrWhiteSpace(args)) return null;
        var first = args.Split(',')[0].Trim().Trim('"');
        if (first.Length == 0) return null;
        return Normalize(first);
    }

    /// <summary>登录脚本/启动项里常见的外层封装，逐层剥到真正的可执行文件。</summary>
    public static string? DeepResolveExe(string? commandLine, int maxDepth = 3)
    {
        var current = commandLine;
        string? lastExe = null;
        for (var depth = 0; depth < maxDepth && !string.IsNullOrWhiteSpace(current); depth++)
        {
            var (exe, args) = Split(current);
            if (exe is null) return lastExe;
            lastExe = exe;
            var name = Path.GetFileName(exe);
            if (!IsWrapper(name)) return exe;

            // cmd /c "..." 这类：开关在真正的目标前面，要跳过 /c、-Command 这些。
            var next = FirstPathArgument(args);
            if (next is null) return exe;
            current = next;
        }
        return lastExe;
    }

    private static bool IsWrapper(string name) =>
        name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("wscript.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("cscript.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("mshta.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>从参数串里找第一个「像路径」的参数，跳过 /c、-Command、^ 这类开关。</summary>
    public static string? FirstPathArgument(string? args)
    {
        if (string.IsNullOrWhiteSpace(args)) return null;
        var text = args.Trim();

        // 逐个 token 扫描，带引号的整体取出。
        var index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
            if (index >= text.Length) break;

            string token;
            if (text[index] == '"')
            {
                var end = text.IndexOf('"', index + 1);
                if (end < 0)
                {
                    token = text[(index + 1)..];
                    index = text.Length;
                }
                else
                {
                    token = text.Substring(index + 1, end - index - 1);
                    index = end + 1;
                }

                if (token.Length > 0) return token;
                continue;
            }

            var start = index;
            while (index < text.Length && !char.IsWhiteSpace(text[index])) index++;
            token = text[start..index];
            if (token.Length == 0) continue;
            if (token.StartsWith('/') || token.StartsWith('-') || token.StartsWith('^') || token.StartsWith('\'')) continue;
            if (token.Contains('\\') || token.Contains(':') || LooksLikeExecutable(token)) return token;
        }
        return null;
    }

    private static bool FileExistsSafe(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
