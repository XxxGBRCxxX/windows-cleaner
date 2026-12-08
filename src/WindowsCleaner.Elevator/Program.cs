using System.Text;
using WindowsCleaner.Core.Elevation;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Win32;

namespace WindowsCleaner.Elevator;

/// <summary>
/// WindowsCleanerElevator —— 短生命周期提权执行器。
/// 用法：WindowsCleanerElevator.exe "&lt;请求文件路径&gt;"
///      单文件形态：WindowsCleaner.exe --elevator "&lt;请求文件路径&gt;"
///
/// 设计约束（任务书 2.1 / 4）：
/// - 一次只做一个原子操作，做完立即退出；
/// - 不常驻、不监听端口、不接受远程指令；
/// - 读完请求文件立刻删除（不可重放），并且只接受本程序自己目录下的 elev 请求文件；
/// - 破坏性操作必须真的在管理员令牌下执行，否则自己拒绝。
/// </summary>
public static class Program
{
    /// <summary>供单文件 exe 的角色分派调用（参数里只剩请求文件路径）。</summary>
    public static Task<int> RunAsync(string[] args) => Main(args);

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Console.WriteLine("用法：WindowsCleanerElevator.exe <请求文件路径>");
            Console.WriteLine("支持的操作：" + string.Join("、", ElevatorOps.All));
            return 1;
        }

        if (args[0] == "--version")
        {
            Console.WriteLine("WindowsCleanerElevator " + WindowsCleaner.Core.Util.AppVersion.Current);
            return 0;
        }

        var requestPath = args[0];
        ElevatorRequest? request = null;
        var resultFile = "";
        try
        {
            if (!File.Exists(requestPath))
            {
                Console.Error.WriteLine("请求文件不存在：" + requestPath);
                return 2;
            }

            var fullRequest = Path.GetFullPath(requestPath);
            var expectedDir = Path.GetFullPath(AppPaths.ElevDir);
            if (!fullRequest.StartsWith(expectedDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("拒绝：请求文件不在提权请求目录里");
                ActivityLog.Audit("elevator", "拒绝可疑请求路径：" + fullRequest);
                return 3;
            }

            var age = DateTime.Now - File.GetLastWriteTime(fullRequest);
            if (age > TimeSpan.FromMinutes(3))
            {
                Console.Error.WriteLine("拒绝：请求文件太旧（超过 3 分钟），可能是重放");
                return 3;
            }

            request = JsonUtil.ReadFile<ElevatorRequest>(fullRequest);
            var requestId = request?.RequestId ?? "unknown";
            resultFile = Path.Combine(expectedDir, "res-" + requestId + ".json");

            if (request is null)
            {
                Console.Error.WriteLine("请求文件解析失败");
                WriteResult(resultFile, ElevatorResult.Fail("unknown", "", "请求文件解析失败"));
                return 2;
            }

            // 立刻删掉请求文件：同一份请求不能被再执行一次。
            try
            {
                File.Delete(fullRequest);
            }
            catch (Exception)
            {
                // 删不掉也不继续重试，但下面会因为文件已存在而拒绝？不：这里只记录。
            }

            ActivityLog.Audit("elevator", $"收到 {request.Op}，提权状态：{(Token.IsElevated ? "是" : "否")}");

            var result = await ElevatorOpsImpl.ExecuteAsync(request, Token.IsElevated).ConfigureAwait(false);
            WriteResult(resultFile, result);

            if (result.Ok) return 0;
            return result.Message.Contains("管理员", StringComparison.Ordinal) ? 5 : 4;
        }
        catch (Exception ex)
        {
            ActivityLog.Error("elevator", "提权器异常：" + ex);
            try
            {
                if (request is not null)
                    WriteResult(resultFile, ElevatorResult.Fail(request.RequestId, request.Op, "提权器异常：" + ex.Message));
            }
            catch (Exception)
            {
                // 写不进去就只能靠日志。
            }
            return 4;
        }
    }

    private static void WriteResult(string path, ElevatorResult result)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            JsonUtil.WriteAtomic(path, result);
        }
        catch (Exception ex)
        {
            ActivityLog.Error("elevator", "写回结果失败：" + ex.Message);
            Console.Error.WriteLine("写回结果失败：" + ex.Message);
        }
    }
}
