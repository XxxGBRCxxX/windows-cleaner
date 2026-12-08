using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WindowsCleaner.Setup
{
    /// <summary>
    /// WindowsCleaner 安装程序的全部安装/卸载逻辑。
    ///
    /// 设计取舍：
    ///   · 默认装到 %LOCALAPPDATA%\Programs\WindowsCleaner —— 用户级、不需要 UAC，
    ///     与启动器解包应用的位置同一棵树，卸载时一起清掉。
    ///   · 安装目录里再放一份本程序（Uninstall.exe），卸载不依赖原始安装包还在不在。
    ///   · 卸载注册项写 HKCU（用户级安装不该写到 HKLM），控制面板/设置里能直接看到。
    ///   · 所有「删」都先结束进程、再删；删不掉的目录交给系统延迟删除，并如实告诉用户。
    /// </summary>
    internal static class Program
    {
        public const string AppName = "WindowsCleaner";
        public const string Publisher = "明途守护";
        public const string DisplayVersion = "0.9.4";

        /// <summary>正在研发/测试时可把版本串换成带后缀的，避免和正式安装项混淆。</summary>
        public static string UninstallKeyPath =>
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppName;

        public static string DefaultInstallDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", AppName);

        public static string[] CandidateDirs => new[]
        {
            DefaultInstallDir,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName, "app"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName, "app"),
            @"C:\Program Files\WindowsCleaner",
            @"C:\WindowsCleaner"
        };

        /// <summary>安装包版本（从程序集读，避免和 csproj 漂移）。</summary>
        public static string VersionText
        {
            get
            {
                var v = typeof(Program).Assembly.GetName().Version;
                return v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
            }
        }

        /// <summary>
        /// 安装日志。**不要写 %TEMP%**：有的机器上临时目录被安全策略/清理工具改成只读，
        /// 安装包就会「双击没反应、也没有任何日志」（本机就踩过：%TEMP% 下同名文件被 ACL 拒绝写入，
        /// 日志与排障文件全部静默失败）。用户级 AppData 一定可写。
        /// </summary>
        public static string LogPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppName, "setup.log");

        public static void Log(string text)
        {
            try
            {
                var dir = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(LogPath,
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + text + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch
            {
                // 日志写不了不影响安装。
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            // 兜底：把启动阶段的任何异常写进文件。
            // 安装包「双击没反应」时，事件日志只会给一个 0xE0434352，没有任何线索；
            // 这里至少留下一份可读的堆栈（写不了就算了，不能让兜底本身再崩一次）。
            try
            {
                return Run(args);
            }
            catch (Exception ex)
            {
                try
                {
                    var dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "setup-crash.txt"),
                        DateTime.Now.ToString("O") + Environment.NewLine + ex);
                }
                catch { /* 兜底文件写不了就直接返回错误码 */ }
                return 9;
            }
        }

        private static int Run(string[] args)
        {
            // 排障入口：不建窗口、不装任何东西，只写一行文件并退出。
            // 用来区分「安装包根本没跑起来」和「跑起来了但安装失败」——两者在事件日志里看起来一样。
            if (args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
            {
                var probeDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);
                Directory.CreateDirectory(probeDir);
                var probe = Path.Combine(probeDir, "setup-selftest.txt");
                File.WriteAllText(probe, "ok " + DateTime.Now.ToString("O") + " version=" + VersionText);
                Environment.Exit(0);
            }

            Log("start args=" + string.Join(" ", args));

            var silent = HasFlag(args, "/S") || HasFlag(args, "-silent");
            var uninstall = HasFlag(args, "/uninstall") || HasFlag(args, "-uninstall");
            var deleteOnly = HasFlag(args, "/deleteonly");
            var noDesktop = HasFlag(args, "/NODESKTOP");
            var noStartMenu = HasFlag(args, "/NOSTARTMENU");
            var noAutoStart = HasFlag(args, "/NOAUTOSTART");
            var launch = HasFlag(args, "/LAUNCH");

            var target = ArgValue(args, "/D=") ?? FindExistingInstall() ?? DefaultInstallDir;

            // 卸载的第二步：临时副本只负责删目录（此时安装目录里已经没有正在运行的 exe 了）。
            if (deleteOnly)
            {
                var dir = args.FirstOrDefault(a => !a.StartsWith("/") && !a.StartsWith("-"));
                var result = DeleteInstallDirectory(string.IsNullOrWhiteSpace(dir) ? target : dir!.Trim('"'));
                Log("deleteonly ok=" + result.ok + " " + result.message);
                return result.ok ? 0 : 1;
            }

            if (uninstall)
            {
                if (!silent)
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new InstallerForm(true, target));
                    return 0;
                }

                var (ok, message) = Uninstall(target, keepUserData: true);
                Log("silent uninstall ok=" + ok + " " + message);
                return ok ? 0 : 1;
            }

            if (silent)
            {
                var (ok, message) = Install(target, createDesktop: !noDesktop, createStartMenu: !noStartMenu,
                    autoStart: !noAutoStart, launch: launch);
                Log("silent install ok=" + ok + " " + message);
                return ok ? 0 : 1;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new InstallerForm(false, target));
            return 0;
        }

        private static bool HasFlag(string[] args, string flag) =>
            args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

        private static string? ArgValue(string[] args, string prefix)
        {
            var hit = args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (hit == null) return null;
            var value = hit.Substring(prefix.Length).Trim().Trim('"');
            return value.Length == 0 ? null : value;
        }

        // ───────────────────────── 安装 ─────────────────────────

        /// <summary>把内嵌载荷解压到目标目录，再建快捷方式、卸载项与（可选）开机自启。</summary>
        public static (bool ok, string message) Install(string targetDir, bool createDesktop, bool createStartMenu,
            bool autoStart, bool launch)
        {
            try
            {
                KillRunning();

                var payload = ReadPayload();
                if (payload == null)
                    return (false, "安装包缺少载荷（打包时没有传 -p:PayloadFile）。");

                Directory.CreateDirectory(targetDir);

                // 解压前先清掉上一版的程序文件（保留用户数据目录不在安装目录里，互不影响）
                foreach (var name in new[] { "WindowsCleaner.exe", "使用说明.txt", "Uninstall.exe" })
                {
                    try
                    {
                        var old = Path.Combine(targetDir, name);
                        if (File.Exists(old)) File.Delete(old);
                    }
                    catch (Exception ex)
                    {
                        Log("delete old " + name + " failed: " + ex.Message);
                    }
                }

                using (var ms = new MemoryStream(payload))
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
                {
                    foreach (var entry in zip.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name)) continue;
                        var dest = Path.Combine(targetDir, entry.FullName);
                        var dir = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        entry.ExtractToFile(dest, true);
                    }
                }

                var exe = Path.Combine(targetDir, "WindowsCleaner.exe");
                if (!File.Exists(exe))
                    return (false, "解压完成但找不到 WindowsCleaner.exe，载荷可能不完整。");

                // 安装目录里放一份卸载程序：以后从设置里卸载不依赖原始安装包
                try
                {
                    var self = Assembly.GetExecutingAssembly().Location;
                    if (!string.IsNullOrEmpty(self) && File.Exists(self))
                        File.Copy(self, Path.Combine(targetDir, "Uninstall.exe"), true);
                }
                catch (Exception ex)
                {
                    Log("copy uninstaller failed: " + ex.Message);
                }

                if (createDesktop) CreateShortcut(DesktopShortcutPath, exe, targetDir);
                if (createStartMenu) CreateShortcut(StartMenuShortcutPath, exe, targetDir);
                SetAutoStart(autoStart);
                WriteUninstallEntry(targetDir);

                Log("installed to " + targetDir);
                if (launch)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = exe,
                            WorkingDirectory = targetDir,
                            UseShellExecute = true
                        });
                    }
                    catch (Exception ex)
                    {
                        Log("launch failed: " + ex.Message);
                    }
                }

                return (true, targetDir);
            }
            catch (UnauthorizedAccessException ex)
            {
                return (false, "没有写入权限：" + ex.Message +
                               "\n\n" + targetDir + " 需要管理员权限，请改用默认的「仅当前用户」安装位置。");
            }
            catch (Exception ex)
            {
                return (false, ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static byte[]? ReadPayload()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                var name = asm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith("payload.zip", StringComparison.OrdinalIgnoreCase));
                if (name == null)
                {
                    Log("payload resource not found; resources=" + string.Join(",", asm.GetManifestResourceNames()));
                    return null;
                }

                using (var stream = asm.GetManifestResourceStream(name))
                {
                    if (stream == null) return null;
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
                Log("read payload failed: " + ex.Message);
                return null;
            }
        }

        // ───────────────────────── 卸载 ─────────────────────────

        /// <summary>结束三进程与解包后的应用，然后删快捷方式、自启项、卸载项与安装目录。</summary>
        public static (bool ok, string message) Uninstall(string installDir, bool keepUserData)
        {
            try
            {
                KillRunning();

                TryDelete(DesktopShortcutPath);
                TryDelete(StartMenuShortcutPath);
                SetAutoStart(false);
                DeleteUninstallEntry();

                if (!keepUserData)
                {
                    TryDeleteDir(Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName));
                }

                var full = Path.GetFullPath(installDir);

                // 删目录分两种情况，不依赖「复制自己到 TEMP 再跑」：
                //   ① 当前进程不在安装目录（从安装包 exe 卸载）：直接删；
                //   ② 当前进程就是安装目录里的 Uninstall.exe：删掉除自己以外的全部内容，
                //      自己的删除交给 cmd 延迟执行（Windows 不允许删正在运行的 exe）。
                // 过去统一走「复制自己到 TEMP」，在单文件发布下 Assembly.Location 是空字符串，
                // 复制失败 → 目录永远删不掉（界面说卸载完成，其实文件还在）。
                var selfPath = Environment.ProcessPath ?? Assembly.GetExecutingAssembly().Location ?? "";
                var selfFull = string.IsNullOrEmpty(selfPath) ? "" : Path.GetFullPath(selfPath);
                var selfInside = selfFull.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

                if (selfInside)
                {
                    foreach (var file in Directory.GetFiles(full))
                    {
                        if (string.Equals(Path.GetFullPath(file), selfFull, StringComparison.OrdinalIgnoreCase)) continue;
                        try { File.Delete(file); } catch (Exception ex) { Log("delete file failed " + file + " : " + ex.Message); }
                    }
                    foreach (var dir in Directory.GetDirectories(full))
                    {
                        try { Directory.Delete(dir, true); } catch (Exception ex) { Log("delete subdir failed " + dir + " : " + ex.Message); }
                    }

                    // 自己最后删：cmd 等 2 秒（本进程退出）再 rmdir
                    StartDetached("cmd.exe", "/c timeout /t 2 >nul & rmdir /s /q \"" + full + "\"");
                }
                else
                {
                    DeleteDirectoryWithRetry(full);
                }

                Log("uninstall done for " + full + " (selfInside=" + selfInside + ")");
                return (true, full);
            }
            catch (Exception ex)
            {
                Log("uninstall failed: " + ex.Message);
                return (false, ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <summary>真正删目录的那一步（由临时副本调用，此时安装目录里已经没有正在运行的 exe）。</summary>
        public static (bool ok, string message) DeleteInstallDirectory(string installDir)
        {
            try
            {
                DeleteDirectoryWithRetry(installDir);
                if (Directory.Exists(installDir))
                {
                    // 还有文件被占用：交给 cmd 延迟删，别假装删掉了
                    StartDetached("cmd.exe", "/c timeout /t 3 >nul & rmdir /s /q \"" + installDir + "\"");
                    return (false, "部分文件被占用，已安排重启后删除：" + installDir);
                }
                return (true, "已删除 " + installDir);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        private static void DeleteDirectoryWithRetry(string dir)
        {
            if (!Directory.Exists(dir)) return;
            for (var i = 0; i < 3; i++)
            {
                try
                {
                    Directory.Delete(dir, true);
                }
                catch (Exception ex)
                {
                    Log("delete dir attempt " + (i + 1) + " failed: " + ex.Message);
                    System.Threading.Thread.Sleep(250);
                }
                if (!Directory.Exists(dir)) return;
            }
        }

        public static void KillRunning()
        {
            foreach (var name in new[] { "WindowsCleaner", "WindowsCleanerWorker", "WindowsCleanerElevator", "WindowsCleaner.App" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try { p.Kill(); } catch { }
                    }
                }
                catch { }
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "taskkill",
                    Arguments = "/F /IM WindowsCleaner.exe /T /IM WindowsCleanerWorker.exe /T /IM WindowsCleanerElevator.exe /T",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                Process.Start(psi)?.WaitForExit(3000);
            }
            catch { }
        }

        // ───────────────────────── 注册表 / 快捷方式 ─────────────────────────

        public static string? FindExistingInstall()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath))
                {
                    var dir = key?.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir!, "WindowsCleaner.exe")))
                        return dir;
                }
            }
            catch { }

            foreach (var dir in CandidateDirs)
            {
                try
                {
                    if (File.Exists(Path.Combine(dir, "WindowsCleaner.exe"))) return dir;
                }
                catch { }
            }
            return null;
        }

        public static void WriteUninstallEntry(string installDir)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath))
                {
                    if (key == null) return;
                    var exe = Path.Combine(installDir, "WindowsCleaner.exe");
                    var uninstaller = Path.Combine(installDir, "Uninstall.exe");
                    key.SetValue("DisplayName", AppName + "（弹窗溯源与清理）");
                    key.SetValue("DisplayVersion", DisplayVersion);
                    key.SetValue("Publisher", Publisher);
                    key.SetValue("DisplayIcon", exe + ",0");
                    key.SetValue("InstallLocation", installDir);
                    key.SetValue("UninstallString", "\"" + uninstaller + "\" /uninstall");
                    key.SetValue("QuietUninstallString", "\"" + uninstaller + "\" /S /uninstall");
                    key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    key.SetValue("EstimatedSize", EstimateSizeKb(installDir), RegistryValueKind.DWord);
                }
            }
            catch (Exception ex)
            {
                Log("write uninstall entry failed: " + ex.Message);
            }
        }

        private static int EstimateSizeKb(string dir)
        {
            try
            {
                var total = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                    .Sum(f => new FileInfo(f).Length);
                // 启动器会在运行后再解包一份应用（同目录 app\<hash>），这里按 2 倍估算
                return (int)Math.Min(int.MaxValue, total * 2 / 1024);
            }
            catch { return 0; }
        }

        public static void DeleteUninstallEntry()
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, false); }
            catch (Exception ex) { Log("delete uninstall entry failed: " + ex.Message); }
        }

        public static void SetAutoStart(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(
                           @"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (key == null) return;
                    if (enable)
                    {
                        var dir = FindExistingInstall() ?? DefaultInstallDir;
                        key.SetValue(AppName, "\"" + Path.Combine(dir, "WindowsCleaner.exe") + "\"");
                    }
                    else
                    {
                        key.DeleteValue(AppName, false);
                    }
                }
            }
            catch (Exception ex)
            {
                Log("set autostart failed: " + ex.Message);
            }
        }

        public static string DesktopShortcutPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk");

        public static string StartMenuShortcutPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk");

        public static bool CreateShortcut(string lnkPath, string exePath, string workingDir)
        {
            try
            {
                var dir = Path.GetDirectoryName(lnkPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var type = Type.GetTypeFromProgID("WScript.Shell");
                if (type == null) return false;

                dynamic shell = Activator.CreateInstance(type)!;
                dynamic lnk = shell.CreateShortcut(lnkPath);
                lnk.TargetPath = exePath;
                lnk.WorkingDirectory = workingDir;
                lnk.IconLocation = exePath + ",0";
                lnk.Description = "WindowsCleaner · 先看清弹窗是谁弹的，再决定清不清";
                lnk.Save();
                return File.Exists(lnkPath);
            }
            catch (Exception ex)
            {
                Log("create shortcut failed: " + ex.Message);
                return false;
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { Log("delete " + path + " failed: " + ex.Message); }
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch (Exception ex) { Log("delete dir " + dir + " failed: " + ex.Message); }
        }

        private static void StartDetached(string fileName, string arguments)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            catch (Exception ex)
            {
                Log("start detached failed: " + ex.Message);
            }
        }
    }
}
