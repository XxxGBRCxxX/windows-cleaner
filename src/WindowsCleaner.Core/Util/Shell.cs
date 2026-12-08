using System.Diagnostics;
using System.Text;

namespace WindowsCleaner.Core.Util;

/// <summary>一次外部命令的执行结果（保留原始字节，编码判定在下面自己做）。</summary>
public sealed record ShellResult(
    string Exe,
    string Args,
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut,
    long ElapsedMs)
{
    public bool Ok => !TimedOut && ExitCode == 0;

    public string Combined => (StdOut + (StdErr.Length > 0 ? Environment.NewLine + "[stderr] " + StdErr : "")).Trim();
}

/// <summary>
/// 外部命令执行器（schtasks / sc / reg / pnputil / driverquery）。
/// 关键点：**保留原始字节再自己解码**。schtasks 在中文系统上可能写 UTF-8 也可能写 GBK，
/// 用 ProcessStartInfo.StandardOutputEncoding 只能赌一种，赌错就是一堆问号。
/// </summary>
public static class Shell
{
    private static bool _codePagesReady;

    public static async Task<ShellResult> RunAsync(string exe, string args, int timeoutMs = 30_000, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process is null) return new ShellResult(exe, args, -1, "", "进程没起来", false, sw.ElapsedMilliseconds);

            var outTask = ReadAllBytesAsync(process.StandardOutput.BaseStream, ct);
            var errTask = ReadAllBytesAsync(process.StandardError.BaseStream, ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var waitTask = process.WaitForExitAsync(timeoutCts.Token);
            var finished = await Task.WhenAny(waitTask, Task.Delay(timeoutMs, CancellationToken.None)).ConfigureAwait(false);
            var timedOut = finished != waitTask;
            if (timedOut)
            {
                timeoutCts.Cancel();
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // 已经退了。
                }
            }

            var outBytes = await SafeAwait(outTask).ConfigureAwait(false);
            var errBytes = await SafeAwait(errTask).ConfigureAwait(false);

            var exit = timedOut ? -1 : SafeExitCode(process);
            sw.Stop();
            return new ShellResult(exe, args, exit, Decode(outBytes), Decode(errBytes), timedOut, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ShellResult(exe, args, -1, "", ex.Message, false, sw.ElapsedMilliseconds);
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static int SafeExitCode(Process p)
    {
        try
        {
            return p.ExitCode;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static async Task<byte[]> SafeAwait(Task<byte[]> task)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            return Array.Empty<byte>();
        }
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        try
        {
            await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 超时被杀时读一半是正常的，把已读到的交出去。
        }
        return ms.ToArray();
    }

    /// <summary>先当 UTF-8 严格解；解不出来再按 GBK（936）解；都不行最后按 Latin1 兜底。</summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes.Length == 0) return "";

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // 不是合法 UTF-8：多半是中文系统的 GBK 输出。
        }

        try
        {
            if (!_codePagesReady)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                _codePagesReady = true;
            }
            return Encoding.GetEncoding(936).GetString(bytes);
        }
        catch (Exception)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }
}
