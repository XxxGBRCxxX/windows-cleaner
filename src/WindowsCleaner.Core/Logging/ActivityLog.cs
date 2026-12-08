using System.Collections.Concurrent;
using System.Text;
using WindowsCleaner.Core.Util;

namespace WindowsCleaner.Core.Logging;

/// <summary>
/// 操作日志（交付物 7）：扫描结果、用户确认、执行动作、备份路径全部落在
/// %LOCALAPPDATA%\WindowsCleaner\logs\action-YYYYMMDD.log，一行一条，字段用 " | " 分隔。
/// 进程内保留最近 2000 行供 UI 直接看，不去反复读盘。
/// </summary>
public static class ActivityLog
{
    private static readonly object FileLock = new();
    private static readonly ConcurrentQueue<string> Ring = new();
    private const int RingLimit = 2000;

    public static string CurrentFile => Path.Combine(AppPaths.LogsDir, "action-" + DateTime.Now.ToString("yyyyMMdd") + ".log");

    public static void Info(string source, string message) => Write("INFO", source, message);

    public static void Warn(string source, string message) => Write("WARN", source, message);

    public static void Error(string source, string message) => Write("ERROR", source, message);

    /// <summary>用户点了「确认」这类关键动作必须留痕，便于事后复盘「是谁按的」。</summary>
    public static void Audit(string source, string message) => Write("AUDIT", source, message);

    public static void Write(string level, string source, string message)
    {
        var flat = message.Replace("\r", " ").Replace("\n", " ");
        if (ShouldThrottle(level, source, flat)) return;

        var line = string.Join(" | ",
            DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
            level,
            source,
            flat);
        Ring.Enqueue(line);
        while (Ring.Count > RingLimit && Ring.TryDequeue(out _)) { }
        try
        {
            lock (FileLock)
            {
                Directory.CreateDirectory(AppPaths.LogsDir);
                File.AppendAllText(CurrentFile, line + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 日志写不进去绝不能影响主流程：ring 里还有一份，UI 能看到。
        }
    }

    private static readonly object ThrottleLock = new();
    private static string _lastKey = "";
    private static DateTime _lastAt = DateTime.MinValue;
    private static int _suppressed;

    /// <summary>
    /// 同一条消息 3 秒内只写一次。WPF 的布局异常会在一秒内抛几十次完全相同的消息，
    /// 不拦就会把日志文件秒填满，真正的信息反而被埋掉。
    /// AUDIT / ERROR 一律不节流：审计记录（「用户确认删除了 X」）必须一条不少，
    /// 过去两条文字相同的审计会被吞掉第二条。
    /// </summary>
    private static bool ShouldThrottle(string level, string source, string message)
    {
        if (level is "AUDIT" or "ERROR") return false;

        var key = level + "\u0001" + source + "\u0001" + message;
        lock (ThrottleLock)
        {
            var now = DateTime.UtcNow;
            if (key == _lastKey && now - _lastAt < TimeSpan.FromSeconds(3))
            {
                _suppressed++;
                return true;
            }

            _suppressed = 0;
            _lastKey = key;
            _lastAt = now;
            return false;
        }
    }

    public static IReadOnlyList<string> Tail(int count)
    {
        var all = Ring.ToArray();
        if (count <= 0 || count >= all.Length) return all;
        return all[(all.Length - count)..];
    }

    public static string TailText(int count) => string.Join(Environment.NewLine, Tail(count));

    /// <summary>读磁盘日志尾部（UI 重启后仍能看历史）。</summary>
    public static string TailFileText(int maxLines)
    {
        try
        {
            if (!File.Exists(CurrentFile)) return "";
            using var fs = new FileStream(CurrentFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var queue = new Queue<string>();
            while (reader.ReadLine() is { } line)
            {
                queue.Enqueue(line);
                if (queue.Count > maxLines) queue.Dequeue();
            }
            return string.Join(Environment.NewLine, queue);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "日志文件读不出来：" + ex.Message;
        }
    }
}
