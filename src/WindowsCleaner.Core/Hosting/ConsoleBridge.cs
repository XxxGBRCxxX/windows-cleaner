using System.Runtime.InteropServices;

namespace WindowsCleaner.Core.Hosting;

/// <summary>
/// 单文件发布后，界面是 WinExe（没有控制台），
/// 但 `WindowsCleaner.exe --selftest sig` 这种诊断用法需要把结果打到当前终端。
/// 做法是 AttachConsole 到父进程；没有父控制台（比如从资源管理器双击）就静默跳过。
/// </summary>
public static class ConsoleBridge
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    private static bool _attached;

    /// <summary>尝试附着到父进程的控制台。返回是否成功（失败不报错）。</summary>
    public static bool TryAttachToParent()
    {
        if (_attached) return true;
        try
        {
            _attached = AttachConsole(AttachParentProcess);
            if (_attached)
            {
                // 附着之后 stdout 还没指向新控制台，重新打开一次。
                var stdout = Console.OpenStandardOutput();
                var writer = new StreamWriter(stdout) { AutoFlush = true };
                Console.SetOut(writer);
                var stderr = Console.OpenStandardError();
                Console.SetError(new StreamWriter(stderr) { AutoFlush = true });

                // 控制台默认是系统代码页（中文机器是 GBK），我们写的是 UTF-8：
                // 不设这一句，中文诊断信息会变成乱码。
                try
                {
                    Console.OutputEncoding = System.Text.Encoding.UTF8;
                }
                catch (Exception)
                {
                    // 某些终端不允许改编码，乱码总比没有输出强。
                }
            }
        }
        catch (Exception)
        {
            _attached = false;
        }
        return _attached;
    }
}
