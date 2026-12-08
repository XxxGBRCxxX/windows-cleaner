using System.Text.Json;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Win32;
using WindowsCleaner.Core.Wmi;
using WindowsCleaner.Worker.Analyze;
using WindowsCleaner.Worker.Close;
using WindowsCleaner.Worker.Popup;
using WindowsCleaner.Worker.Reset;
using WindowsCleaner.Worker.Revival;
using WindowsCleaner.Worker.Scan;
using WindowsCleaner.Worker.State;
using WindowsCleaner.Worker.Uninstall;

namespace WindowsCleaner.Worker;

/// <summary>
/// Worker 常驻形态：命名管道服务端 + 方法分派。
/// 它只做「算」和「读」；任何需要管理员权限的动作都转给 WindowsCleanerElevator。
/// </summary>
public static class WorkerServer
{
    private static ScanReport? _lastReport;
    private static string _postRebootSummary = "";

    public static async Task<int> RunAsync(string pipeName, string[] args)
    {
        using var mutex = new Mutex(true, PipeNames.WorkerMutex, out var created);
        if (!created)
        {
            // 已经有一个 Worker 在跑：直接退出，UI 会连上那个。
            Console.WriteLine("已经有一个 Worker 在运行。");
            return 0;
        }

        AppPaths.EnsureAll();
        ActivityLog.Info("worker", $"Worker 启动，管道 {pipeName}，提权状态 {Token.DescribeElevation()}");

        // 上次扫描的报告可以复用（UI 重启后不用等一次全量扫描）。
        _lastReport = LoadLastReport();

        var server = new PipeServer(pipeName, HandleAsync);
        server.Start();

        // 后台把「重启后复查」跑掉，不挡 UI 的连接。
        _ = Task.Run(async () =>
        {
            try
            {
                var summary = await UninstallFlow.RunPendingRechecksAsync(CancellationToken.None).ConfigureAwait(false);
                if (summary.Length > 0)
                {
                    _postRebootSummary = summary;
                    ActivityLog.Info("worker", "重启后复查结果已就绪");
                }
            }
            catch (Exception ex)
            {
                ActivityLog.Warn("worker", "重启后复查失败：" + ex.Message);
            }
        });

        var quit = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            quit.TrySetResult();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => quit.TrySetResult();

        Console.WriteLine("Worker 就绪：" + pipeName);
        await quit.Task.ConfigureAwait(false);

        await server.DisposeAsync().ConfigureAwait(false);
        ActivityLog.Info("worker", "Worker 退出");
        return 0;
    }

    private static ScanReport? LoadLastReport()
    {
        try
        {
            if (!Directory.Exists(AppPaths.ScansDir)) return null;
            var latest = new DirectoryInfo(AppPaths.ScansDir).GetFiles("scan-*.json")
                .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            return latest is null ? null : JsonUtil.ReadFile<ScanReport>(latest.FullName);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<PipeResponse> HandleAsync(PipeRequest request, CancellationToken ct)
    {
        try
        {
            switch (request.Method)
            {
                case WorkerMethods.Hello:
                    return PipeResponse.From(request.Id, new
                    {
                        // 版本号只从程序集读：过去这里写死 "0.9.0"，每升一版就再漂一次，
                        // 用户报障时报的是错的版本，根本判断不了跑的是哪一份。
                        version = WindowsCleaner.Core.Util.AppVersion.Current,
                        elevated = Token.IsElevated,
                        user = Token.UserName,
                        workerPid = Environment.ProcessId,
                        pipe = PipeNames.WorkerPipe,
                        postReboot = _postRebootSummary,
                        commandLineAvailable = ProcessCatalog.CommandLineAvailable,
                        lastScan = _lastReport?.SummaryText ?? "",
                    });

                case WorkerMethods.Scan:
                {
                    var kind = request.ReadPayload<ScanRequestDto>()?.Kind ?? "deep";
                    var report = await ScanEngine.RunAsync(kind, ct).ConfigureAwait(false);
                    _lastReport = report;
                    ResetGate.NoteScan(report);
                    return PipeResponse.From(request.Id, report);
                }

                case WorkerMethods.TracePopup:
                {
                    var hwnd = request.ReadPayload<HwndRequest>()?.Hwnd ?? 0;
                    var result = await WindowsCleanerr.TraceAsync(hwnd, _lastReport, ct).ConfigureAwait(false);
                    return PipeResponse.From(request.Id, result);
                }

                case WorkerMethods.Relations:
                {
                    var dto = request.ReadPayload<RelationRequest>() ?? new RelationRequest();
                    var ctx = new ScanContext(deep: true, elevated: Token.IsElevated) { Token = ct };
                    var staticRelations = await RelationAnalyzer.AnalyzeAsync(ctx, !dto.Dynamic, ct).ConfigureAwait(false);
                    ObservationReport? observation = null;
                    if (dto.Dynamic)
                    {
                        observation = await DynamicObserver.ObserveAsync(dto.Seconds <= 0 ? 15 : dto.Seconds, ct).ConfigureAwait(false);
                    }
                    return PipeResponse.From(request.Id, new RelationsPayload
                    {
                        Relations = staticRelations,
                        Observation = observation,
                        ObservationText = observation is null ? "" : DynamicObserver.Render(observation),
                    });
                }

                case WorkerMethods.CloseGroup:
                {
                    var dto = request.ReadPayload<CloseGroupRequest>();
                    if (dto is null) return PipeResponse.Fail(request.Id, "请求缺参数", "bad_request");
                    if (!dto.Confirmed)
                    {
                        return PipeResponse.Fail(request.Id,
                            "没有拿到用户的二次确认（勾选「我理解这只是临时关闭进程」），拒绝执行", "not_confirmed");
                    }

                    var targets = dto.Targets.Select(t => new CloseTarget(t.Pid, t.Name, t.Path)).ToList();
                    var sequence = new CloseSequence(new RealProcessOps());
                    var outcome = await sequence.RunAsync(dto.GroupId, targets, ct).ConfigureAwait(false);
                    AppStateStore.Update(state =>
                    {
                        state.LastCloseSummary = outcome.StatusText + "：" + outcome.Message;
                        state.LastCloseAt = DateTimeOffset.Now;
                    });
                    ActivityLog.Audit("close", $"同时关闭（{dto.GroupId}）：{outcome.StatusText}；{outcome.Message}");
                    return PipeResponse.From(request.Id, outcome);
                }

                case WorkerMethods.CloseRecheck:
                {
                    var dto = request.ReadPayload<CloseRecheckRequest>() ?? new CloseRecheckRequest();
                    var snapshot = ProcessCatalog.Snapshot(allowCache: false);
                    var alive = new List<object>();
                    foreach (var name in dto.Names.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        foreach (var proc in snapshot.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                        {
                            alive.Add(new { pid = proc.Pid, name = proc.Name, path = proc.Path, startedAt = proc.StartedAt });
                        }
                    }
                    return PipeResponse.From(request.Id, new { alive, seconds = dto.Seconds });
                }

                case WorkerMethods.ProcessList:
                {
                    var (rows, note) = Processes.ProcessService.List();
                    return PipeResponse.From(request.Id, new { rows, note, count = rows.Count });
                }

                case WorkerMethods.ProcessKill:
                {
                    var dto = request.ReadPayload<KillRequest>();
                    if (dto is null) return PipeResponse.Fail(request.Id, "请求缺参数", "bad_request");
                    var (ok, message) = await Processes.ProcessService
                        .KillAsync(dto.Pid, dto.Confirmed, ct).ConfigureAwait(false);
                    if (!ok) return PipeResponse.Fail(request.Id, message, "kill_refused");
                    return PipeResponse.From(request.Id, new { message });
                }

                case WorkerMethods.ProcessStats:
                {
                    var (rows, note, hasBaseline) = Processes.ProcessStatsService.Sample();
                    return PipeResponse.From(request.Id, new { rows, note, hasBaseline, count = rows.Count });
                }

                case WorkerMethods.AppsDefaults:
                    return PipeResponse.From(request.Id, Apps.AppService.Defaults());

                case WorkerMethods.BrowserStartup:
                    return PipeResponse.From(request.Id, Apps.AppService.BrowserStartups());

                case WorkerMethods.BrowserReset:
                {
                    var dto = request.ReadPayload<BrowserResetRequest>();
                    if (dto is null) return PipeResponse.Fail(request.Id, "请求缺参数", "bad_request");
                    var (ok, message) = Apps.AppService.ResetBrowser(dto.Browser, dto.ProfileDir);
                    if (!ok) return PipeResponse.Fail(request.Id, message, "browser_reset_failed");
                    return PipeResponse.From(request.Id, new { message });
                }

                case WorkerMethods.ShellOpen:
                {
                    var dto = request.ReadPayload<RevealRequest>();
                    var (ok, message) = Apps.AppService.OpenShell(dto?.Path);
                    if (!ok) return PipeResponse.Fail(request.Id, message, "open_refused");
                    return PipeResponse.From(request.Id, new { message });
                }

                case WorkerMethods.PlanByPath:
                {
                    var dto = request.ReadPayload<RevealRequest>();
                    var session = Uninstall.UninstallFlow.CreateForPath(dto?.Path);
                    if (session is null)
                        return PipeResponse.Fail(request.Id,
                            "这个程序不在「已安装程序」名单里（可能是绿色软件），没有官方卸载入口。可以到「卸载引导」用熔断流程手工清。",
                            "not_found");
                    return PipeResponse.From(request.Id, session);
                }

                case WorkerMethods.RevealPath:
                {
                    var dto = request.ReadPayload<RevealRequest>();
                    if (dto is null) return PipeResponse.Fail(request.Id, "请求缺参数", "bad_request");
                    var (ok, message) = Processes.ProcessService.Reveal(dto.Path);
                    if (!ok) return PipeResponse.Fail(request.Id, message, "reveal_failed");
                    return PipeResponse.From(request.Id, new { message });
                }

                case WorkerMethods.Observe:
                {
                    var seconds = request.ReadPayload<ObserveRequest>()?.Seconds ?? 20;
                    var observation = await DynamicObserver.ObserveAsync(seconds, ct).ConfigureAwait(false);
                    return PipeResponse.From(request.Id, new { observation, text = DynamicObserver.Render(observation) });
                }

                case WorkerMethods.UninstallCatalog:
                {
                    var ctx = new ScanContext(deep: true, elevated: Token.IsElevated) { Token = ct };
                    var probe = new UninstallCatalogScan();
                    var result = await probe.RunAsync(ctx, ct).ConfigureAwait(false);
                    return PipeResponse.From(request.Id, new
                    {
                        items = result.Items.OrderBy(i => i.DisplayName, StringComparer.CurrentCulture).ToList(),
                        detail = result.Detail,
                    });
                }

                case WorkerMethods.UninstallPlan:
                {
                    var itemId = request.ReadPayload<IdRequest>()?.Id ?? "";
                    var entry = _lastReport?.Items.FirstOrDefault(i => i.Id == itemId);
                    if (entry is null)
                    {
                        // 报告里没有就去现扫一次已安装程序。
                        var ctx = new ScanContext(deep: true, elevated: Token.IsElevated) { Token = ct };
                        entry = (await new UninstallCatalogScan().RunAsync(ctx, ct).ConfigureAwait(false))
                            .Items.FirstOrDefault(i => i.Id == itemId);
                    }
                    if (entry is null) return PipeResponse.Fail(request.Id, "找不到这个程序（可能已经卸载）", "not_found");
                    var session = UninstallFlow.Create(entry);
                    return PipeResponse.From(request.Id, session);
                }

                case WorkerMethods.UninstallStep:
                {
                    var dto = request.ReadPayload<StepRequest>() ?? new StepRequest();
                    var session = UninstallFlow.Load(dto.SessionId);
                    if (session is null) return PipeResponse.Fail(request.Id, "找不到这次卸载会话", "not_found");
                    var step = session.Steps.FirstOrDefault(s => s.Id == dto.StepId);
                    if (step is null) return PipeResponse.Fail(request.Id, "找不到这一步", "not_found");
                    if (step.NeedsConfirm && !dto.Confirmed)
                        return PipeResponse.Fail(request.Id, "这一步需要你确认之后才能执行", "not_confirmed");

                    var (updated, message) = await UninstallFlow.ExecuteStepAsync(session, dto.StepId, ct).ConfigureAwait(false);
                    return PipeResponse.From(request.Id, new { session = updated, message });
                }

                case WorkerMethods.RevivalScan:
                {
                    var dto = request.ReadPayload<RevivalRequest>() ?? new RevivalRequest();
                    var context = new RevivalContext
                    {
                        Target = dto.Target,
                        Paths = dto.Paths,
                        ServiceNames = dto.ServiceNames,
                        TaskNames = dto.TaskNames,
                        ProcessNames = dto.ProcessNames,
                        Keywords = dto.Keywords,
                    };
                    var report = await RevivalChain.ScanAsync(context, ct).ConfigureAwait(false);
                    AppStateStore.Update(state =>
                    {
                        state.RevivalReportViewed = true;
                        state.RevivalReportViewedAt = DateTimeOffset.Now;
                        state.LastRevivalTarget = dto.Target;
                    });

                    try
                    {
                        var path = Path.Combine(AppPaths.ReportsDir, "revival-" + AppPaths.Stamp() + ".md");
                        File.WriteAllText(path, report.ToMarkdown());
                        report.Probes.Add("报告已导出：" + path);
                    }
                    catch (Exception ex)
                    {
                        report.Probes.Add("报告导出失败：" + ex.Message);
                    }

                    return PipeResponse.From(request.Id, report);
                }

                case WorkerMethods.ResetReadiness:
                {
                    var readiness = ResetGate.Evaluate(null, _lastReport);
                    return PipeResponse.From(request.Id, readiness);
                }

                case WorkerMethods.ResetChecklist:
                {
                    var checklist = BackupChecklistBuilder.Build(_lastReport);
                    var mdPath = Path.Combine(AppPaths.ReportsDir, "backup-checklist-" + AppPaths.Stamp() + ".md");
                    var txtPath = Path.ChangeExtension(mdPath, ".txt");
                    try
                    {
                        Directory.CreateDirectory(AppPaths.ReportsDir);
                        File.WriteAllText(mdPath, checklist.ToMarkdown());
                        File.WriteAllText(txtPath, checklist.ToPlainText());
                    }
                    catch (Exception ex)
                    {
                        ActivityLog.Warn("reset", "备份清单导出失败：" + ex.Message);
                    }
                    return PipeResponse.From(request.Id, new { checklist, markdownPath = mdPath, textPath = txtPath });
                }

                case WorkerMethods.LogTail:
                {
                    var lines = request.ReadPayload<LinesRequest>()?.Lines ?? 200;
                    return PipeResponse.From(request.Id, new
                    {
                        text = ActivityLog.TailFileText(lines),
                        file = ActivityLog.CurrentFile,
                    });
                }

                case WorkerMethods.LogOpen:
                {
                    try
                    {
                        Directory.CreateDirectory(AppPaths.LogsDir);
                        // 用 Shell 接口打开目录：Process.Start("explorer.exe") 在提权/受限进程里会 0xc0000142
                        WindowsCleaner.Core.Util.FolderOpener.Reveal(AppPaths.LogsDir);
                    }
                    catch (Exception ex)
                    {
                        return PipeResponse.Fail(request.Id, "打不开日志目录：" + ex.Message);
                    }
                    return PipeResponse.From(request.Id, new { dir = AppPaths.LogsDir });
                }

                case WorkerMethods.StateGet:
                    return PipeResponse.From(request.Id, new
                    {
                        state = AppStateStore.Load(),
                        bootTime = AppStateStore.CurrentBootTime(),
                        postReboot = _postRebootSummary,
                        lastScan = _lastReport?.SummaryText ?? "",
                    });

                case WorkerMethods.StateMark:
                {
                    var flag = request.ReadPayload<MarkRequest>()?.Flag ?? "";
                    AppStateStore.Update(state =>
                    {
                        switch (flag)
                        {
                            case "revival-viewed":
                                state.RevivalReportViewed = true;
                                state.RevivalReportViewedAt = DateTimeOffset.Now;
                                break;
                            case "cleanup-attempted":
                                state.CleanupAttempted = true;
                                state.CleanupAttemptedAt ??= DateTimeOffset.Now;
                                break;
                            case "residue-after-reboot":
                                state.ResidueAfterReboot = true;
                                state.ResidueAfterRebootAt = DateTimeOffset.Now;
                                break;
                        }
                    });
                    return PipeResponse.From(request.Id, new { ok = true, flag });
                }

                case WorkerMethods.Elevate:
                {
                    var dto = request.ReadPayload<ElevateRequest>();
                    if (dto is null) return PipeResponse.Fail(request.Id, "请求缺参数", "bad_request");
                    var result = await Core.Elevation.ElevatorLauncher
                        .RunAsync(dto.Op, dto.Args ?? new Dictionary<string, string>(), dto.Note ?? "", ct)
                        .ConfigureAwait(false);
                    return PipeResponse.From(request.Id, result);
                }

                case WorkerMethods.Shutdown:
                    ActivityLog.Info("worker", "收到 UI 的退出指令");
                    _ = Task.Run(() => Environment.Exit(0));
                    return PipeResponse.From(request.Id, new { ok = true });

                default:
                    return PipeResponse.Fail(request.Id, "不认识的方法：" + request.Method, "unknown_method");
            }
        }
        catch (OperationCanceledException)
        {
            return PipeResponse.Fail(request.Id, "操作被取消", "cancelled");
        }
        catch (Exception ex)
        {
            ActivityLog.Error("worker", $"处理 {request.Method} 出错：{ex}");
            return PipeResponse.Fail(request.Id, ex.Message, "worker_error");
        }
    }

    // ── 请求 DTO（只在这一层用，避免把 UI 的模型漏进共享库）
    public sealed class ScanRequestDto
    {
        public string Kind { get; set; } = "deep";
    }

    public sealed class HwndRequest
    {
        public long Hwnd { get; set; }
    }

    public sealed class RelationRequest
    {
        public bool Dynamic { get; set; }

        public int Seconds { get; set; } = 15;
    }

    public sealed class ObserveRequest
    {
        public int Seconds { get; set; } = 20;
    }

    public sealed class CloseGroupRequest
    {
        public string GroupId { get; set; } = "";

        public bool Confirmed { get; set; }

        public List<CloseTargetDto> Targets { get; set; } = new();
    }

    public sealed class CloseTargetDto
    {
        public int Pid { get; set; }

        public string Name { get; set; } = "";

        public string? Path { get; set; }
    }

    public sealed class CloseRecheckRequest
    {
        public List<string> Names { get; set; } = new();

        public int Seconds { get; set; } = 5;
    }

    public sealed class IdRequest
    {
        public string Id { get; set; } = "";
    }

    public sealed class StepRequest
    {
        public string SessionId { get; set; } = "";

        public string StepId { get; set; } = "";

        public bool Confirmed { get; set; }
    }

    public sealed class RevivalRequest
    {
        public string Target { get; set; } = "";

        public List<string> Paths { get; set; } = new();

        public List<string> ServiceNames { get; set; } = new();

        public List<string> TaskNames { get; set; } = new();

        public List<string> ProcessNames { get; set; } = new();

        public List<string> Keywords { get; set; } = new();
    }

    public sealed class LinesRequest
    {
        public int Lines { get; set; } = 200;
    }

    public sealed class MarkRequest
    {
        public string Flag { get; set; } = "";
    }

    public sealed class KillRequest
    {
        public int Pid { get; set; }

        /// <summary>必须是用户勾选过「我确认要强制结束」才为 true。</summary>
        public bool Confirmed { get; set; }
    }

    public sealed class BrowserResetRequest
    {
        public string? Browser { get; set; }

        public string? ProfileDir { get; set; }
    }

    public sealed class RevealRequest
    {
        public string? Path { get; set; }
    }

    public sealed class ElevateRequest
    {
        public string Op { get; set; } = "";

        public Dictionary<string, string>? Args { get; set; }

        public string? Note { get; set; }
    }

    public sealed class RelationsPayload
    {
        public List<ProcessRelation> Relations { get; set; } = new();

        public ObservationReport? Observation { get; set; }

        public string ObservationText { get; set; } = "";
    }
}
