using System.Diagnostics;
using System.Text;
using System.Xml.Linq;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Win32;

namespace WindowsCleaner.Worker.Scan;

/// <summary>
/// 计划任务枚举（任务书 3.2.2）。数据来源是任务计划服务的 COM 接口
/// （Schedule.Service，等价于 PowerShell 的 Get-ScheduledTask），
/// 用 <c>GetTasks(TASK_ENUM_HIDDEN)</c> 连隐藏任务一起取，再解析每个任务的定义 XML。
///
/// 为什么不用 schtasks：本机上从非交互进程里调 schtasks 一律报「系统找不到指定的路径」，
/// 而从交互式 shell 里调是好的——依赖一个说不清触发条件的命令行工具不如直接用 COM。
/// schtasks 只作为 COM 不可用时的兜底，并且失败原因会原样写进报告。
///
/// TaskCache 的 SD / Index 深度检查需要管理员（非管理员连 Tree 键都打不开），
/// 所以这里只标 NeedsElevation，真正的直查在 WindowsCleanerElevator 的 scan.taskcache 操作里。
/// </summary>
public sealed class ScheduledTaskScan : IScanProbe
{
    public string Name => "计划任务";

    public async Task<ProbeResult> RunAsync(ScanContext ctx, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var items = new List<TraceItem>();

        var (tasks, source, error) = TaskServiceReader.ReadAll();
        if (tasks.Count == 0)
        {
            // 兜底：COM 不行就试 schtasks，两条路都失败才报错。
            var (ok, output) = await ScanShell.RunCheckedAsync(ScanShell.Schtasks, "/query /xml ONE", ct, 40_000).ConfigureAwait(false);
            if (!ok)
            {
                return ProbeResult.Failed(Name,
                    "任务计划服务读不到任务（" + error + "）；schtasks 兜底也失败：" + output.Trim(), sw.ElapsedMilliseconds);
            }

            var parsed = ParseSchTasksDocument(output);
            if (parsed.Count == 0)
                return ProbeResult.Failed(Name, "schtasks 返回的内容里没有任务定义", sw.ElapsedMilliseconds);
            tasks = parsed;
            source = "schtasks /query /xml ONE";
        }

        var currentSid = Token.UserSid;

        foreach (var (uri, xml) in tasks)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                XDocument doc;
                try
                {
                    doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
                }
                catch (Exception ex)
                {
                    items.Add(Unparsable(uri, "任务定义 XML 解析失败：" + ex.Message));
                    continue;
                }

                var root = doc.Root;
                if (root is null)
                {
                    items.Add(Unparsable(uri, "任务定义是空的"));
                    continue;
                }

                CollectTask(ctx, root, uri, currentSid, items);
            }
            catch (Exception ex)
            {
                items.Add(Unparsable(uri, "解析这个任务时出错：" + ex.Message));
            }
        }

        sw.Stop();
        var detail = $"共读到 {tasks.Count} 个任务（来源：{source}）";
        if (!ctx.Elevated)
            detail += "；TaskCache 的 SD / Index 深度检查需要管理员，本次没有做";
        return new ProbeResult
        {
            Name = Name,
            State = ctx.Elevated ? ProbeState.Ok : ProbeState.Partial,
            Items = items,
            Detail = detail,
            ElapsedMs = sw.ElapsedMilliseconds,
            RequiresElevation = !ctx.Elevated,
        };
    }

    private static TraceItem Unparsable(string uri, string message) => new()
    {
        Id = ScanContext.MakeId(TraceCategory.ScheduledTask, "parse|" + uri),
        Category = TraceCategory.ScheduledTask,
        DisplayName = uri,
        Risk = RiskLevel.Info,
        SourceKey = uri,
        Detail = message,
    };

    /// <summary>把 schtasks 的合订文档拆成「任务名 → 单个任务 XML」。</summary>
    private static List<(string Uri, string Xml)> ParseSchTasksDocument(string output)
    {
        var list = new List<(string Uri, string Xml)>();
        var start = output.IndexOf('<');
        if (start < 0) return list;
        XDocument doc;
        try
        {
            doc = XDocument.Parse(output[start..]);
        }
        catch (Exception)
        {
            return list;
        }

        foreach (var task in doc.Descendants().Where(e => e.Name.LocalName == "Task"))
        {
            var uri = task.Descendants().FirstOrDefault(e => e.Name.LocalName == "URI")?.Value ?? "";
            if (uri.Length == 0) continue;
            list.Add((uri, task.ToString(SaveOptions.DisableFormatting)));
        }
        return list;
    }

    private static void CollectTask(ScanContext ctx, XElement task, string uri, string currentSid, List<TraceItem> items)
    {
        var path = uri[..(uri.LastIndexOf('\\') + 1)];
        if (path.Length == 0) path = "\\";

        var hidden = string.Equals(Local(task, "Hidden")?.Value, "true", StringComparison.OrdinalIgnoreCase);
        var enabled = !string.Equals(Local(task, "Enabled")?.Value, "false", StringComparison.OrdinalIgnoreCase);
        var author = Local(task, "Author")?.Value ?? "";
        var userId = Local(task, "UserId")?.Value ?? "";
        var runLevel = Local(task, "RunLevel")?.Value ?? "";

        var actions = task.Descendants().Where(e => e.Name.LocalName == "Exec").ToList();
        var comHandlers = task.Descendants().Where(e => e.Name.LocalName == "ComHandler").ToList();

        if (actions.Count == 0 && comHandlers.Count == 0)
        {
            var item = ctx.Item(TraceCategory.ScheduledTask, uri, uri);
            item.PersistenceChain.Add("计划任务 " + uri + "（没有可取的动作定义）");
            item.Evidence["隐藏"] = hidden ? "是" : "否";
            item.Detail = "这个任务没有任何动作（或动作是 COM 处理器，读不到命令行）";
            item.Removal = null;
            items.Add(ctx.Finalize(item, new RiskInput { TaskHidden = hidden, TaskPath = path }));
            return;
        }

        foreach (var com in comHandlers)
        {
            var classId = Local(com, "ClassId")?.Value ?? "";
            var item = ctx.Item(TraceCategory.ScheduledTask, uri + "（COM 处理器）", uri + "|com|" + classId);
            item.PersistenceChain.Add("计划任务 " + uri + " → COM 处理器 " + classId);
            item.Evidence["ClassId"] = classId;
            item.Evidence["隐藏"] = hidden ? "是" : "否";
            item.Evidence["启用"] = enabled ? "是" : "否";
            item.Evidence["运行身份"] = userId;
            item.Detail = "任务动作是 COM 处理器，看不到具体命令行；需要按 ClassId 查对应的 DLL（本工具只报告，不处置）";
            item.Removal = null;
            items.Add(ctx.Finalize(item, new RiskInput { TaskHidden = hidden, TaskPath = path }));
        }

        for (var i = 0; i < actions.Count; i++)
        {
            var exec = actions[i];
            var command = Local(exec, "Command")?.Value ?? "";
            var arguments = Local(exec, "Arguments")?.Value ?? "";
            var workDir = Local(exec, "WorkingDirectory")?.Value ?? "";
            if (string.IsNullOrWhiteSpace(command) && string.IsNullOrWhiteSpace(arguments)) continue;

            var (exe, _) = CmdLine.Split(command);
            var exePath = exe ?? CmdLine.DeepResolveExe((command + " " + arguments).Trim());
            var suffix = actions.Count > 1 ? "（动作 " + (i + 1) + "）" : "";
            var sourceKey = uri + "|" + i;
            var item = ctx.Item(TraceCategory.ScheduledTask, uri + suffix, sourceKey, exePath, (command + " " + arguments).Trim());
            item.Signature = ctx.Deep ? ctx.Signature(exePath) : null;
            item.PersistenceChain.Add("计划任务 " + uri + suffix);
            if (!string.IsNullOrEmpty(command)) item.PersistenceChain.Add("命令：" + command);
            if (!string.IsNullOrEmpty(arguments)) item.PersistenceChain.Add("参数：" + arguments);
            item.Evidence["任务全名"] = uri;
            item.Evidence["隐藏"] = hidden ? "是" : "否";
            item.Evidence["启用"] = enabled ? "是" : "否";
            item.Evidence["运行身份"] = userId;
            if (!string.IsNullOrEmpty(runLevel)) item.Evidence["权限级别"] = runLevel;
            if (!string.IsNullOrEmpty(author)) item.Evidence["作者"] = author;
            if (!string.IsNullOrEmpty(workDir)) item.Evidence["工作目录"] = workDir;
            if (!string.IsNullOrEmpty(command)) item.Evidence["命令"] = command;
            if (!string.IsNullOrEmpty(arguments)) item.Evidence["参数"] = arguments;

            var triggerCount = task.Descendants().Count(e => e.Name.LocalName.StartsWith("Trigger", StringComparison.Ordinal));
            item.Evidence["触发器数量"] = triggerCount.ToString();

            var missing = exePath is null || !File.Exists(exePath);
            if (missing) item.Evidence["可执行文件"] = "不存在（残留任务）";

            var input = new RiskInput
            {
                Path = exePath,
                CommandLine = command + " " + arguments,
                Signature = item.Signature,
                TaskHidden = hidden,
                TaskPath = path,
                TargetMissing = missing,
                Publisher = author,
            };

            if (string.Equals(runLevel, "HighestAvailable", StringComparison.OrdinalIgnoreCase))
            {
                input.ExtraScore += 10;
                input.ExtraReasons.Add("任务以最高权限运行");
            }

            if (!enabled) input.ExtraReasons.Add("任务当前是禁用状态");

            if (CriticalWhiteList.IsMicrosoftTaskPath(path))
            {
                item.Removal = null;
                item.Detail = "这是 Windows 自带的计划任务（\\Microsoft\\ 下），只报告，不提供处置动作。";
            }
            else
            {
                item.Removal = new RemovalAction
                {
                    Kind = RemovalKind.DeleteScheduledTask,
                    Target = uri,
                    RequiresElevation = !string.Equals(userId, currentSid, StringComparison.OrdinalIgnoreCase),
                    IsReversible = true,
                    Description = "先导出任务 XML 备份，再删除计划任务",
                };
                if (hidden)
                    item.Detail = "这个任务在任务计划程序界面里默认是隐藏的，但系统仍会按触发器执行它。";
            }

            items.Add(ctx.Finalize(item, input));
        }
    }

    private static XElement? Local(XElement root, string localName) =>
        root.Descendants().FirstOrDefault(e => e.Name.LocalName == localName);
}

/// <summary>
/// 用 COM 的 Schedule.Service 读全部任务（含隐藏）。返回「任务全名 → 定义 XML」。
/// 失败时返回错误原话，不抛异常——扫描报告需要如实写「为什么没读到」。
/// </summary>
internal static class TaskServiceReader
{
    public static (List<(string Uri, string Xml)> Tasks, string Source, string Error) ReadAll()
    {
        var list = new List<(string Uri, string Xml)>();
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return (list, "COM", "系统里没有注册 Schedule.Service");

            dynamic? service = Activator.CreateInstance(type);
            if (service is null) return (list, "COM", "创建 Schedule.Service 实例失败");

            service.Connect();
            dynamic root = service.GetFolder("\\");

            // 必须递归遍历所有子文件夹：根文件夹里只有十几个任务，
            // 「\\Microsoft\\...」下才是大多数。TASK_ENUM_HIDDEN = 1 让隐藏任务也出现。
            var queue = new Queue<dynamic>();
            queue.Enqueue(root);
            var guard = 0;
            while (queue.Count > 0 && guard++ < 5000)
            {
                dynamic folder = queue.Dequeue();

                dynamic tasks;
                try
                {
                    tasks = folder.GetTasks(1);
                }
                catch (Exception)
                {
                    continue;
                }

                var count = (int)tasks.Count;
                for (var i = 1; i <= count; i++)
                {
                    try
                    {
                        dynamic? task = tasks.Item(i);
                        if (task is null) continue;
                        var uri = (string)task.Path;
                        var xml = (string)task.Xml;
                        if (string.IsNullOrWhiteSpace(uri) || string.IsNullOrWhiteSpace(xml)) continue;
                        list.Add((uri, xml));
                    }
                    catch (Exception)
                    {
                        // 单个任务读不到就跳过，不能因为一个坏任务让整张表空掉。
                    }
                }

                try
                {
                    dynamic subFolders = folder.GetFolders(0);
                    var folderCount = (int)subFolders.Count;
                    for (var i = 1; i <= folderCount; i++)
                    {
                        try
                        {
                            dynamic? sub = subFolders.Item(i);
                            if (sub is not null) queue.Enqueue(sub);
                        }
                        catch (Exception)
                        {
                            // 子文件夹读不到就跳过。
                        }
                    }
                }
                catch (Exception)
                {
                    // 没有子文件夹。
                }
            }

            return (list, "任务计划服务 COM（递归含隐藏任务）", "");
        }
        catch (Exception ex)
        {
            return (list, "COM", ex.Message);
        }
    }
}
