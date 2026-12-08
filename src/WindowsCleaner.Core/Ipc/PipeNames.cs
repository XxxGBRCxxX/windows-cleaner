using System.Security.Principal;
using System.Text;

namespace WindowsCleaner.Core.Ipc;

/// <summary>
/// 管道名。用「当前用户 SID 的哈希」做中段，保证：
/// 1）不同用户之间不会撞名（PipeOptions.CurrentUserOnly 也会拒绝别人的连接）；
/// 2）UI 重启后仍能连上已经在跑的 Worker（不需要靠临时文件传名字）。
/// </summary>
public static class PipeNames
{
    public const string ProtocolVersion = "1";

    public static string UserTag { get; } = ComputeUserTag();

    public static string WorkerPipe => "WindowsCleaner.Worker.v" + ProtocolVersion + "." + UserTag;

    public static string WorkerMutex => @"Local\WindowsCleaner.Worker.Mutex." + UserTag;

    private static string ComputeUserTag()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value ?? Environment.UserName;
            var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sid));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }
        catch (Exception)
        {
            return Environment.UserName.ToLowerInvariant().Replace(' ', '_');
        }
    }
}
