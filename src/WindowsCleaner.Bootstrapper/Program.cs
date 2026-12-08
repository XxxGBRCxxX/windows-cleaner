using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace WindowsCleaner.Bootstrapper
{
    /// <summary>
    /// WindowsCleaner 启动器（.NET Framework 4.8，Windows 10/11 自带，无需安装）。
    ///
    /// 它解决的问题：
    ///   自包含单文件（63 MB）启动时必须把 WPF 原生库解包到 %TEMP%\.net\ 下，
    ///   %TEMP% 一旦不可写（安全策略 / 清理工具 / 漫游配置异常），进程在进 Main 之前就死掉，
    ///   报的还是 "Failure processing application bundle" 这种看不懂的话。
    ///
    /// 这里换个做法：应用本身以「框架依赖单文件」发布（不需要解包），由启动器把它内嵌进自己，
    /// 运行时解包到 <c>%LOCALAPPDATA%\WindowsCleaner\app\&lt;payload hash&gt;\</c>——这个位置一定可写。
    ///
    /// 顺带解决第二个要求：目标机器没装 .NET 8 桌面运行时时，
    /// 启动器自己（net48）照样能弹窗，直接给微软官方下载链接，而不是让用户对着
    /// "You must install .NET" 的英文报错发呆。
    ///
    /// 命令行：
    ///   （无参数）        检查环境 → 解包 → 启动应用
    ///   --check-runtime   只检查运行时：退出码 0=有，3=缺（给脚本/安装包用，不弹窗）
    ///   --extract-only    只解包不启动（排错用）
    ///   其余参数          原样传给应用
    /// </summary>
    internal static class Program
    {
        private const string DownloadUrl = "https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0";
        private const string RuntimeName = ".NET 8 桌面运行时";

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr ShellExecuteW(IntPtr hwnd, string operation, string file, string parameters,
            string directory, int showCmd);

        private const uint MbYesNo = 0x00000004;
        private const uint MbIconWarning = 0x00000030;
        private const uint MbIconError = 0x00000010;
        private const uint MbIconInformation = 0x00000040;

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                var checkOnly = HasFlag(args, "--check-runtime");
                var extractOnly = HasFlag(args, "--extract-only");

                if (!HasDesktopRuntime())
                {
                    if (checkOnly) return 3;
                    return ReportMissingRuntime();
                }

                if (checkOnly)
                {
                    Console.WriteLine("ok");
                    return 0;
                }

                string appPath;
                string message;
                if (!TryInstallPayload(out appPath, out message))
                {
                    MessageBoxW(IntPtr.Zero,
                        "无法准备程序文件：\r\n\r\n" + message + "\r\n\r\n" +
                        "可以尝试：\r\n" +
                        "· 确认磁盘没满、%LOCALAPPDATA% 能写\r\n" +
                        "· 把本文件放到别的目录再试\r\n" +
                        "· 如果杀毒软件在拦，添加信任后再试",
                        "WindowsCleaner", MbIconError);
                    return 4;
                }

                if (extractOnly)
                {
                    MessageBoxW(IntPtr.Zero, "已解包到：\r\n" + appPath, "WindowsCleaner", MbIconInformation);
                    return 0;
                }

                return Launch(appPath, args);
            }
            catch (Exception ex)
            {
                MessageBoxW(IntPtr.Zero, "启动器出错：\r\n" + ex.Message, "WindowsCleaner", MbIconError);
                return 5;
            }
        }

        // ── 运行时检测
        /// <summary>
        /// 判断有没有 .NET 8 桌面运行时。
        /// 先看 %ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App\8.*（最可靠），
        /// 再看 DOTNET_ROOT；都没有就认为缺。
        /// </summary>
        private static bool HasDesktopRuntime()
        {
            // 自测用：临时假装没装运行时，好验证「缺运行时」那条路（不弹窗时配合 --check-runtime）。
            if (Environment.GetEnvironmentVariable("WINDOWSCLEANER_FAKE_NO_RUNTIME") == "1") return false;

            var roots = new[]
            {
                Environment.GetEnvironmentVariable("DOTNET_ROOT"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet"),
            };

            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                try
                {
                    var shared = Path.Combine(root, "shared", "Microsoft.WindowsDesktop.App");
                    if (!Directory.Exists(shared)) continue;

                    foreach (var version in Directory.GetDirectories(shared))
                    {
                        var name = Path.GetFileName(version);
                        if (name.StartsWith("8.", StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                catch (Exception)
                {
                    // 某个目录读不到就换下一个。
                }
            }

            return false;
        }

        private static int ReportMissingRuntime()
        {
            var text =
                "这台电脑还没装 " + RuntimeName + "。\r\n\r\n" +
                "WindowsCleaner 是用 .NET 8 写的，需要这个运行时（微软官方、约 55 MB，装一次就行）。\r\n\r\n" +
                "点「是」打开微软官方下载页（zh-cn），下载安装「桌面运行时 / Desktop Runtime x64」，\r\n" +
                "装完再双击本程序即可，不需要重装任何东西。\r\n\r\n" +
                "点「否」就退出。";

            var result = MessageBoxW(IntPtr.Zero, text, "WindowsCleaner · 缺少运行时", MbYesNo | MbIconWarning);
            if (result == 6) // IDYES
            {
                try
                {
                    ShellExecuteW(IntPtr.Zero, "open", DownloadUrl, null, null, 1);
                }
                catch (Exception)
                {
                    // 打不开浏览器就算了，用户已经看到提示。
                }
            }

            return 3;
        }

        // ── 解包载荷
        /// <summary>
        /// 把内嵌的应用写到 %LOCALAPPDATA%\WindowsCleaner\app\&lt;hash&gt;\WindowsCleaner.App.exe。
        /// 目录名用载荷的 SHA256 前 16 位：升级后自然换目录，旧目录留着不影响，
        /// 也不会出现「新启动器配旧应用」这种错位。
        /// </summary>
        private static bool TryInstallPayload(out string appPath, out string message)
        {
            appPath = "";
            message = "";

            byte[] payload = ReadPayload(out message);
            if (payload == null) return false;

            string hash;
            string fullHash;
            using (var sha = SHA256.Create())
            {
                fullHash = BitConverter.ToString(sha.ComputeHash(payload)).Replace("-", "").ToLowerInvariant();
                hash = fullHash.Substring(0, 16);
            }

            // 候选落点，逐个试：本地 AppData → 本地 AppData 根下（避开可能被改过 ACL 的子目录）
            // → 漫游 AppData → 启动器所在目录（便携） → 临时目录（最后的兜底）。
            // 每一步都真的试着建目录 + 写临时文件，写不动就换下一个，不靠猜。
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var selfDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var temp = Path.GetTempPath();

            var candidates = new List<string>
            {
                Path.Combine(localAppData, "WindowsCleaner", "app", hash),
                Path.Combine(localAppData, "WindowsCleaner-app", hash),
                Path.Combine(roaming, "WindowsCleaner", "app", hash),
            };
            if (!string.IsNullOrEmpty(selfDir)) candidates.Add(Path.Combine(selfDir, "app", hash));
            if (!string.IsNullOrEmpty(temp)) candidates.Add(Path.Combine(temp, "WindowsCleaner", "app", hash));

            var errors = new StringBuilder();
            foreach (var root in candidates)
            {
                var exe = Path.Combine(root, "WindowsCleaner.App.exe");
                try
                {
                    // 复用判据必须是「内容完全一致」，不能只看字节数：
                    // 解包目录在 %LOCALAPPDATA% 下，同用户任意进程都能把等长的恶意 exe 放进去，
                    // 启动器会照跑；而界面默认还会自动 runas —— 等于把提权入口交给本地攻击者。
                    if (File.Exists(exe))
                    {
                        var existing = File.ReadAllBytes(exe);
                        if (existing.Length == payload.Length)
                        {
                            using (var sha2 = SHA256.Create())
                            {
                                var actual = BitConverter.ToString(sha2.ComputeHash(existing)).Replace("-", "").ToLowerInvariant();
                                if (string.Equals(actual, fullHash, StringComparison.Ordinal))
                                {
                                    appPath = exe;
                                    return true;
                                }
                            }
                        }

                        // 内容不对：删掉重新解包（删不掉会走下面的写临时文件失败分支，如实报错）
                        try { File.Delete(exe); } catch (Exception) { }
                    }

                    Directory.CreateDirectory(root);

                    // 先写临时文件再改名：中途失败不会留下半截 exe 被误当成功。
                    var tmp = exe + ".tmp-" + Process.GetCurrentProcess().Id;
                    File.WriteAllBytes(tmp, payload);
                    if (File.Exists(exe)) File.Delete(exe);
                    File.Move(tmp, exe);

                    appPath = exe;
                    TryCleanupOldVersions(root);
                    return true;
                }
                catch (Exception ex)
                {
                    if (errors.Length > 0) errors.Append("\r\n");
                    errors.Append("· ").Append(root).Append(" → ").Append(ex.Message);
                }
            }

            message = "所有可写位置都试过了，都不行：" + errors;
            return false;
        }

        private static byte[] ReadPayload(out string message)
        {
            message = "";
            try
            {
                using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.bin"))
                {
                    if (stream == null)
                    {
                        message = "程序内部没有找到应用载荷（打包时漏了 -p:PayloadFile）。";
                        return null;
                    }

                    var buffer = new byte[stream.Length];
                    var read = 0;
                    while (read < buffer.Length)
                    {
                        var n = stream.Read(buffer, read, buffer.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    return buffer;
                }
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return null;
            }
        }

        /// <summary>清掉除当前版本外的旧解包目录（最多留 2 个，删不掉就算了）。</summary>
        private static void TryCleanupOldVersions(string currentExeRoot)
        {
            try
            {
                var parent = Path.GetDirectoryName(currentExeRoot);
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;

                var dirs = Directory.GetDirectories(parent);
                if (dirs.Length <= 2) return;

                Array.Sort(dirs, (a, b) => Directory.GetLastWriteTimeUtc(a).CompareTo(Directory.GetLastWriteTimeUtc(b)));
                for (var i = 0; i < dirs.Length - 2; i++)
                {
                    if (string.Equals(dirs[i], currentExeRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        Directory.Delete(dirs[i], true);
                    }
                    catch (Exception)
                    {
                        // 正在被占用（比如旧版本还在跑）就下次再说。
                    }
                }
            }
            catch (Exception)
            {
                // 清理失败不影响启动。
            }
        }

        // ── 启动
        private static int Launch(string exePath, string[] args)
        {
            // 启动前再看一眼是不是一个 PE 文件：上面已经做过 SHA256 校验，这里只是兜底，
            // 保证「不会因为我们自己的错误去执行一个非可执行的东西」。
            try
            {
                using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var head = new byte[2];
                    if (fs.Read(head, 0, 2) != 2 || head[0] != (byte)'M' || head[1] != (byte)'Z')
                    {
                        MessageBoxW(IntPtr.Zero, "程序文件校验失败：不是有效的可执行文件。\r\n\r\n" + exePath,
                            "WindowsCleaner", MbIconError);
                        return 7;
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBoxW(IntPtr.Zero, "程序文件读不出来：" + ex.Message + "\r\n\r\n可以手动运行：\r\n" + exePath,
                    "WindowsCleaner", MbIconError);
                return 7;
            }

            var arguments = BuildArguments(args);
            var info = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(exePath),
                UseShellExecute = false,
            };

            try
            {
                Process.Start(info);
                return 0;
            }
            catch (Exception ex)
            {
                MessageBoxW(IntPtr.Zero,
                    "启动失败：" + ex.Message + "\r\n\r\n可以手动运行：\r\n" + exePath,
                    "WindowsCleaner", MbIconError);
                return 6;
            }
        }

        /// <summary>原样传递参数，把含空格的参数重新加引号。</summary>
        private static string BuildArguments(string[] args)
        {
            if (args == null || args.Length == 0) return "";

            var sb = new StringBuilder();
            foreach (var arg in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                if (arg.IndexOf(' ') >= 0 || arg.IndexOf('"') >= 0)
                {
                    sb.Append('"').Append(arg.Replace("\"", "\\\"")).Append('"');
                }
                else
                {
                    sb.Append(arg);
                }
            }
            return sb.ToString();
        }

        private static bool HasFlag(string[] args, string flag)
        {
            if (args == null) return false;
            foreach (var arg in args)
            {
                if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }
}
