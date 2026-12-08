using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WindowsCleaner.Core.Util;

/// <summary>
/// 「打开文件所在位置」——不再把 explorer.exe 当子进程启动。
///
/// 为什么必须换：从提权进程（或受限令牌的进程）里 <c>Process.Start("explorer.exe")</c>
/// 会被 Windows 拒绝初始化，弹的是这一句：
///   「应用程序无法正常启动(0xc0000142)。请单击"确定"关闭应用程序。」
/// 0xc0000142 = STATUS_DLL_INIT_FAILED，explorer 在自己的初始化阶段就退出了。
///
/// 正确做法是走 Shell 接口 <c>SHOpenFolderAndSelectItems</c>：
/// 它不是「起一个新 explorer」，而是**请已经在运行的那个资源管理器**去打开并选中，
/// 所以提权不提权都能用，也不会多出一个 explorer 进程。
/// </summary>
public static class FolderOpener
{
    private const int SFalse = 1;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr[]? apidl, uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr ShellExecuteW(IntPtr hwnd, string operation, string file, string? parameters,
        string? directory, int showCmd);

    /// <summary>打开文件所在文件夹并选中它；传目录就直接打开；文件没了就退到父目录。</summary>
    public static (bool Ok, string Message) Reveal(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return (false, "没有路径可以打开。");

        var full = path;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            // 路径怪就按原样试。
        }

        // ① 文件：打开父目录并选中它
        if (File.Exists(full))
        {
            var parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent) && SelectInFolder(parent, full))
                return (true, "已在资源管理器里打开并选中：" + full);
        }

        // ② 目录：直接打开它
        if (Directory.Exists(full))
        {
            if (OpenFolder(full)) return (true, "已打开文件夹：" + full);
        }

        // ③ 文件已经不在了：退到父目录，至少让用户看到现场
        if (!File.Exists(full) && !Directory.Exists(full))
        {
            var parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            {
                if (OpenFolder(parent)) return (true, "这个位置已经不在了，改打开它原来的目录：" + parent);
            }
        }

        // ④ 老系统兜底：ShellExecute 让外壳自己处理（不是 Process.Start，避免 0xc0000142）
        if (File.Exists(full))
        {
            var rc = ShellExecuteW(IntPtr.Zero, "open", "explorer.exe", "/select,\"" + full + "\"", null, 1);
            if (rc.ToInt64() > 32) return (true, "已在资源管理器里打开并选中：" + full);
        }
        else if (Directory.Exists(full))
        {
            var rc = ShellExecuteW(IntPtr.Zero, "open", full, null, null, 1);
            if (rc.ToInt64() > 32) return (true, "已打开文件夹：" + full);
        }

        return (false, "打不开这个位置（可能已经被删掉了）：" + full);
    }

    /// <summary>在指定目录里选中某个文件（SHOpenFolderAndSelectItems）。</summary>
    private static bool SelectInFolder(string folder, string file)
    {
        var folderPidl = IntPtr.Zero;
        var filePidl = IntPtr.Zero;
        try
        {
            if (SHParseDisplayName(folder, IntPtr.Zero, out folderPidl, 0, out _) != 0 || folderPidl == IntPtr.Zero)
                return false;
            if (SHParseDisplayName(file, IntPtr.Zero, out filePidl, 0, out _) != 0 || filePidl == IntPtr.Zero)
                return false;

            var hr = SHOpenFolderAndSelectItems(folderPidl, 1, new[] { filePidl }, 0);
            return hr == 0;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (filePidl != IntPtr.Zero) ILFree(filePidl);
            if (folderPidl != IntPtr.Zero) ILFree(folderPidl);
        }
    }

    /// <summary>只打开一个目录（不选中任何东西）。</summary>
    private static bool OpenFolder(string folder)
    {
        var pidl = IntPtr.Zero;
        try
        {
            if (SHParseDisplayName(folder, IntPtr.Zero, out pidl, 0, out _) != 0 || pidl == IntPtr.Zero)
                return false;

            // cidl = 0 表示「不选中任何项」，就是单纯打开这个目录
            var hr = SHOpenFolderAndSelectItems(pidl, 0, null, 0);
            return hr == 0;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (pidl != IntPtr.Zero) ILFree(pidl);
        }
    }

    /// <summary>直接打开一个网址 / 系统设置页（同样走 ShellExecute，不起子进程）。</summary>
    public static (bool Ok, string Message) OpenTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return (false, "没有目标。");
        try
        {
            var rc = ShellExecuteW(IntPtr.Zero, "open", target, null, null, 1);
            return rc.ToInt64() > 32 ? (true, "已打开：" + target) : (false, "打开失败（" + rc.ToInt64() + "）：" + target);
        }
        catch (Exception ex)
        {
            return (false, "打开失败：" + ex.Message);
        }
    }
}
