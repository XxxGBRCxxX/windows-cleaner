using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Signature;
using WindowsCleaner.Core.Win32;
using WindowsCleaner.Core.Wmi;

namespace WindowsCleaner.Worker;

/// <summary>
/// WindowsCleanerWorker 的入口。三种运行形态：
/// 1）默认：常驻，用命名管道等 UI 的请求（正常产品形态）；
/// 2）<c>--scan quick|deep --out 文件</c>：无界面扫一次并把报告写成 JSON（自检/排错用）；
/// 3）<c>--selftest …</c>：逐项验证底层能力（签名、WMI、任务枚举），不写任何东西。
/// 它自己永远不提权；需要管理员的动作一律交给 WindowsCleanerElevator。
/// </summary>
public static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            return await DispatchAsync(args).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Worker 异常退出：" + ex);
            return 2;
        }
    }

    /// <summary>供单文件 exe 的角色分派调用（--worker）。</summary>
    public static Task<int> RunAsync(string[] args) => DispatchAsync(args);
    private static async Task<int> DispatchAsync(string[] args)
    {
        var mode = ArgValue(args, "--mode") ?? "";
        if (args.Length > 0 && args[0] == "--selftest") return SelfTest(args);
        if (mode == "scan") return ScanOnce(args);

        var pipe = ArgValue(args, "--pipe") ?? Core.Ipc.PipeNames.WorkerPipe;
        return await WorkerServer.RunAsync(pipe, args).ConfigureAwait(false);
    }

    private static int SelfTest(string[] args)
    {
        var what = args.Length > 1 ? args[1].ToLowerInvariant() : "all";
        Console.WriteLine("Worker 自检：" + what);

        if (what is "sig" or "signature" or "all")
        {
            var targets = args.Length > 2
                ? args[2..]
                : new[]
                {
                    Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                    Path.Combine(Environment.SystemDirectory, "ping.exe"),
                    Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                    Environment.ProcessPath ?? "",
                };

            foreach (var target in targets.Where(t => !string.IsNullOrWhiteSpace(t)))
            {
                var info = SignatureChecker.Check(target);
                Console.WriteLine(JsonUtil.Serialize(new
                {
                    file = Path.GetFileName(target),
                    path = target,
                    status = info.Status.ToString(),
                    signer = info.SignerCommonName,
                    hr = "0x" + info.HResult.ToString("X8"),
                    catalog = info.Status == Core.Models.SignatureStatus.ValidCatalog,
                }));
            }
        }

        if (what is "cat" or "catalog")
        {
            var target = args.Length > 2 ? args[2] : Path.Combine(Environment.SystemDirectory, "notepad.exe");
            var detailed = SignatureChecker.VerifyCatalogDetailed(target);
            foreach (var line in detailed.Trace) Console.WriteLine("  trace: " + line);
            Console.WriteLine(JsonUtil.Serialize(new { file = target, result = "0x" + detailed.Result.ToString("X8"), catalog = detailed.CatalogFile }));
        }

        if (what is "cmd")
        {
            var exe = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
            Console.WriteLine("exe=" + exe + " exists=" + File.Exists(exe));
            foreach (var (label, file, commandLine) in new[]
            {
                ("A 默认", exe, "/query /xml ONE"),
                ("B 重定向 stdin", exe, "/query /xml ONE|stdin"),
                ("C cmd 包一层", Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c schtasks /query /xml ONE"),
                ("D 工作目录为 system32", exe, "/query /xml ONE|wd"),
                ("E 不加 CreateNoWindow", exe, "/query /xml ONE|show"),
            })
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = file,
                    Arguments = commandLine.Replace("|stdin", "").Replace("|wd", "").Replace("|show", ""),
                    UseShellExecute = false,
                    CreateNoWindow = !commandLine.Contains("|show"),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = commandLine.Contains("|stdin"),
                };
                if (commandLine.Contains("|wd")) psi.WorkingDirectory = Environment.SystemDirectory;

                var p = System.Diagnostics.Process.Start(psi);
                if (psi.RedirectStandardInput) p!.StandardInput.Close();
                var o = p!.StandardOutput.ReadToEnd();
                var e = p.StandardError.ReadToEnd();
                p.WaitForExit();
                Console.WriteLine($"{label}: exit={p.ExitCode} outLen={o.Length} err={e.Replace("\r", " ").Replace("\n", " ").Trim()}");
            }
        }

        if (what is "pipe")
        {
            var names = new[] { "atsvc", "W32TIME_ALT", "lsarpc", "samr", "epmapper", "winreg" };
            foreach (var name in names)
            {
                var exists = false;
                try
                {
                    exists = Directory.GetFiles(@"\\.\pipe\").Any(p => p.EndsWith("\\" + name, StringComparison.OrdinalIgnoreCase));
                }
                catch (Exception)
                {
                    exists = false;
                }

                var connected = "n/a";
                try
                {
                    using var client = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut);
                    client.Connect(300);
                    connected = "ok";
                }
                catch (Exception ex)
                {
                    connected = ex.GetType().Name + ": " + ex.Message;
                }
                Console.WriteLine($"{name}: visible={exists} connect={connected}");
            }

            try
            {
                var serverName = "WindowsCleaner.SelfTest." + Environment.ProcessId;
                using var server = new System.IO.Pipes.NamedPipeServerStream(serverName, System.IO.Pipes.PipeDirection.InOut, 1, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
                var accept = server.WaitForConnectionAsync();
                using var client = new System.IO.Pipes.NamedPipeClientStream(".", serverName, System.IO.Pipes.PipeDirection.InOut);
                client.Connect(1000);
                accept.GetAwaiter().GetResult();
                Console.WriteLine("自建命名管道：可用（IPC 设计成立）");
            }
            catch (Exception ex)
            {
                Console.WriteLine("自建命名管道失败：" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        if (what is "childtask")
        {
            void Show(string label, string args)
            {
                var ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                var r = Core.Util.Shell.RunAsync(ps, args, 60000, CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine($"{label}: exit={r.ExitCode} ms={r.ElapsedMs} out=[{r.StdOut.Trim()}] err=[{r.StdErr.Trim()}]");
            }
            Show("子进程 powershell 数任务", "-NoProfile -NonInteractive -Command \"(Get-ScheduledTask).Count\"");
            Show("子进程 schtasks", "-NoProfile -NonInteractive -Command \"(schtasks /query /fo csv /nh | Measure-Object).Count\"");
        }

        if (what is "cmd2")
        {
            Console.WriteLine($"TEMP={Environment.GetEnvironmentVariable("TEMP")} TMP={Environment.GetEnvironmentVariable("TMP")}");
            Console.WriteLine($"SystemRoot={Environment.GetEnvironmentVariable("SystemRoot")} windir={Environment.GetEnvironmentVariable("windir")}");
            Console.WriteLine($"PATH len={Environment.GetEnvironmentVariable("PATH")?.Length} session={Token.SessionId}");
            void Show(string label, string file, string args)
            {
                var r = Core.Util.Shell.RunAsync(file, args, 20000, CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine($"{label}: exit={r.ExitCode} out={r.StdOut.Length} err={r.StdErr.Trim()}");
            }
            Show("csv 查询", Path.Combine(Environment.SystemDirectory, "schtasks.exe"), "/query /fo csv /nh");
            Show("单任务 xml", Path.Combine(Environment.SystemDirectory, "schtasks.exe"), @"/query /tn \NahimicTask32 /xml");
            Show("cmd echo", Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c echo hi");
            Show("sc query", Path.Combine(Environment.SystemDirectory, "sc.exe"), "query wuauserv");
            Show("reg export", Path.Combine(Environment.SystemDirectory, "reg.exe"), @"query HKCU\Software /v foo");
        }

        if (what is "wmiscan")
        {
            var probe = new Scan.WmiSubscriptionScan();
            var result = probe.RunAsync(new Scan.ScanContext(true, Token.IsElevated), CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine($"state={result.State} detail=[{result.Detail}] items={result.Items.Count}");
        }

        if (what is "wmi2")
        {
            try
            {
                var scope = new System.Management.ManagementScope(@"root\subscription");
                scope.Connect();
                using var searcher = new System.Management.ManagementObjectSearcher(scope, new System.Management.ObjectQuery("SELECT * FROM __EventFilter"));
                using var r = searcher.Get();
                Console.WriteLine("scope+ObjectQuery => " + r.Count);
            }
            catch (Exception ex)
            {
                Console.WriteLine("scope+ObjectQuery FAIL " + ex.GetType().Name + ": [" + ex.Message + "]");
            }
        }

        if (what is "wmi")
        {
            foreach (var cls in new[] { "__EventFilter", "CommandLineEventConsumer", "ActiveScriptEventConsumer", "LogFileEventConsumer", "NTEventLogEventConsumer", "SMTPEventConsumer", "__FilterToConsumerBinding" })
            {
                try
                {
                    using var searcher = new System.Management.ManagementObjectSearcher(@"root\subscription", "SELECT * FROM " + cls);
                    using var r = searcher.Get();
                    Console.WriteLine(cls + " => " + r.Count);
                }
                catch (Exception ex)
                {
                    Console.WriteLine(cls + " => FAIL " + ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        if (what is "trace")
        {
            // 用法：
            //   --selftest trace <pid>         按进程名找它最大的可见窗口再溯源
            //   --selftest trace hwnd <handle> 直接对指定窗口溯源
            //   --selftest windows             列出当前有可见窗口的进程（排错用）
            var arg2 = args.Length > 2 ? args[2] : "";
            var arg3 = args.Length > 3 ? args[3] : "";

            IntPtr hwnd = IntPtr.Zero;
            if (arg2.Equals("hwnd", StringComparison.OrdinalIgnoreCase))
            {
                if (!long.TryParse(arg3, out var handle) || handle == 0)
                {
                    Console.WriteLine("用法：--selftest trace hwnd <handle>");
                    return 1;
                }
                hwnd = new IntPtr(handle);
                var described = WindowFinder.Describe(handle);
                var info = described is null
                    ? "不是有效窗口"
                    : described.ClassName + " / " + described.Title + " pid=" + described.Pid;
                Console.WriteLine("hwnd=" + handle + " info=" + info);
            }
            else
            {
                if (!int.TryParse(arg2, out var pid))
                {
                    Console.WriteLine("用法：--selftest trace <pid> | --selftest trace hwnd <handle>");
                    return 1;
                }

                var found = WindowFinder.FindForPid(pid);
                if (found is null)
                {
                    Console.WriteLine($"pid={pid} 没有可见的顶层窗口，无法溯源（系统会把无窗口的进程隐藏起来）");
                    return 1;
                }
                hwnd = new IntPtr(found.Hwnd);
                Console.WriteLine($"pid={pid} hwnd={found.Hwnd} class={found.ClassName} title={found.Title} size={found.Width}x{found.Height}");
            }

            var result = Popup.WindowsCleanerr.TraceAsync(hwnd.ToInt64(), null, CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine(JsonUtil.Serialize(new
            {
                ok = result.Ok,
                message = result.Message,
                pid = result.Pid,
                name = result.Name,
                path = result.Path,
                signature = result.Signature?.StatusText,
                signer = result.Signature?.SignerCommonName,
                windowClass = result.WindowClass,
                windowTitle = result.WindowTitle,
                chain = result.Tree.Select(n => n.Pid + ":" + n.Name).ToList(),
                isBrowserNotification = result.IsBrowserNotification,
                isSystemNotification = result.IsSystemNotification,
                elapsedMs = result.ElapsedMs,
            }));
        }

        if (what is "windows")
        {
            Console.WriteLine(WindowFinder.Dump());
        }

        if (what is "procstat")
        {
            // 采样两次：CPU / IO 速率必须两次采样才有值，这里连点也算验证了一把「—」的呈现逻辑。
            Console.WriteLine("连接表探测：" + Environment.NewLine + Core.Win32.NetTable.Probe());
            var (first, note1, baseline1) = Processes.ProcessStatsService.Sample();
            Console.WriteLine($"[第一次] {first.Count} 个进程，有基线={baseline1}，说明=[{note1}]");
            System.Threading.Thread.Sleep(2200);
            var (second, note2, baseline2) = Processes.ProcessStatsService.Sample();
            Console.WriteLine($"[第二次] {second.Count} 个进程，有基线={baseline2}，说明=[{note2}]");

            var top = second
                .Where(r => !r.IsSystem)
                .OrderByDescending(r => r.CpuPercent)
                .ThenByDescending(r => r.MemoryMb)
                .Take(8)
                .ToList();

            foreach (var row in top)
            {
                Console.WriteLine($"  {row.DisplayName,-40} CPU {row.CpuText,-6} 内存 {row.MemoryText,-9} " +
                                  $"磁盘/IO {row.IoText,-9} 网络 {row.NetText,-12} 可结束={row.CanKill} " +
                                  (string.IsNullOrEmpty(row.InstallName) ? "" : "软件=" + row.InstallName));
            }

            var (connMap, connNote) = Core.Win32.NetTable.Snapshot();
            Console.WriteLine($"connection map: pids={connMap.Count} note=[{connNote}]");
            foreach (var kv in connMap.OrderByDescending(k => k.Value.Total).Take(6))
            {
                var name = second.FirstOrDefault(r => r.Pid == kv.Key)?.Name ?? "(not in snapshot)";
                Console.WriteLine($"  pid {kv.Key,-7} est={kv.Value.Established,-4} listen={kv.Value.Listening,-4} udp={kv.Value.Udp,-4} {name}");
            }
            var withConn = second.Count(r => r.Connections > 0);
            var withIo = second.Count(r => r.IoReadKbPerSec > 0);
            var withInstall = second.Count(r => !string.IsNullOrEmpty(r.InstallName));
            Console.WriteLine($"统计：有连接 {withConn} 个 / 有 IO {withIo} 个 / 能对上已安装程序 {withInstall} 个");
        }

        if (what is "reveal")
        {
            var target = args.Length > 2 ? args[2] : System.Environment.ProcessPath ?? "";
            Console.WriteLine("目标：" + target);
            var (ok, message) = Core.Util.FolderOpener.Reveal(target);
            Console.WriteLine("结果：" + ok + "　" + message);
        }

        if (what is "apps")
        {
            var defaults = Core.Rules.DefaultApps.Read();
            Console.WriteLine("默认应用：");
            foreach (var item in defaults)
                Console.WriteLine($"  {item.FriendlyKind,-16} → {item.AppName ?? "（未设置）",-28} [{item.ProgId}]");
            Console.WriteLine("默认浏览器：" + Core.Rules.DefaultApps.CurrentBrowserName());

            var startups = Core.Rules.BrowserStartupManager.Read();
            Console.WriteLine($"浏览器初始页：{startups.Count} 个配置");
            foreach (var s in startups)
                Console.WriteLine($"  {s.Browser,-20} {s.ProfileName,-10} {s.StartupMode,-12} 运行中={s.Running,-5} 可改={s.CanReset,-5} 启动页=[{string.Join(" , ", s.StartupUrls)}]");
            var risky = startups.Count(s => s.StartupUrls.Count > 0 && !Core.Rules.BrowserStartupManager.IsTrustedHomepage(s.StartupUrls[0]));
            Console.WriteLine("被改过的可疑启动页：" + risky + " 个");
        }

        if (what is "proc" or "all")
        {
            var snapshot = ProcessCatalog.Snapshot(allowCache: false);
            Console.WriteLine(JsonUtil.Serialize(new
            {
                probe = "process",
                count = snapshot.Count,
                withCommandLine = snapshot.Count(p => !string.IsNullOrEmpty(p.CommandLine)),
                error = ProcessCatalog.LastError,
            }));
        }

        if (what is "token" or "all")
        {
            Console.WriteLine(JsonUtil.Serialize(new
            {
                probe = "token",
                elevated = Token.IsElevated,
                user = Token.UserName,
                session = Token.SessionId,
            }));
        }

        return 0;
    }

    private static int ScanOnce(string[] args)
    {
        var kind = ArgValue(args, "--kind") ?? "deep";
        var outPath = ArgValue(args, "--out");
        var report = Scan.ScanEngine.RunAsync(kind, CancellationToken.None).GetAwaiter().GetResult();

        Console.WriteLine(report.SummaryText);
        foreach (var probe in report.Probes)
        {
            Console.WriteLine($"  [{probe.StateText}] {probe.Name}：{probe.ItemCount} 条，{probe.ElapsedMs} 毫秒，{probe.Detail}");
        }
        if (report.ScopeWarning.Length > 0) Console.WriteLine("  注意：" + report.ScopeWarning);

        foreach (var group in report.Items.Where(i => i.Risk >= Core.Models.RiskLevel.Medium).Take(40))
        {
            Console.WriteLine($"  {group.RiskText} | {group.CategoryText} | {group.DisplayName} | {group.ExecutablePath}");
            foreach (var reason in group.RiskReasons.Take(3)) Console.WriteLine("      · " + reason);
        }

        if (!string.IsNullOrWhiteSpace(outPath))
        {
            JsonUtil.WriteAtomic(outPath, report);
            Console.WriteLine("完整报告：" + outPath);
        }
        return 0;
    }

    internal static string? ArgValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }
        return null;
    }
}
