using System.Text.Json;
using System.Text.Json.Serialization;
using WindowsCleaner.Core.Json;

namespace WindowsCleaner.Core.Ipc;

/// <summary>UI → Worker 的一次调用。</summary>
public sealed class PipeRequest
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>方法名，见 <see cref="WorkerMethods"/>。</summary>
    public string Method { get; set; } = "";

    public JsonElement? Payload { get; set; }

    public T? ReadPayload<T>() where T : class
    {
        if (Payload is null) return null;
        try
        {
            return Payload.Value.Deserialize<T>(JsonUtil.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static PipeRequest Of<T>(string method, T payload) => new()
    {
        Method = method,
        Payload = JsonSerializer.SerializeToElement(payload, JsonUtil.Options),
    };

    public static PipeRequest Of(string method) => new() { Method = method };
}

/// <summary>Worker → UI 的应答。</summary>
public sealed class PipeResponse
{
    public string Id { get; set; } = "";

    public bool Ok { get; set; }

    public string? Error { get; set; }

    /// <summary>机器可读的错误码（例如 need_elevation / refused_whitelist / busy）。</summary>
    public string? ErrorCode { get; set; }

    public JsonElement? Payload { get; set; }

    [JsonIgnore]
    public bool IsOk => Ok;

    public T? ReadPayload<T>() where T : class
    {
        if (Payload is null) return null;
        try
        {
            return Payload.Value.Deserialize<T>(JsonUtil.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static PipeResponse From<T>(string id, T payload) => new()
    {
        Id = id,
        Ok = true,
        Payload = JsonSerializer.SerializeToElement(payload, JsonUtil.Options),
    };

    public static PipeResponse From(string id) => new() { Id = id, Ok = true };

    public static PipeResponse Fail(string id, string error, string? code = null) => new()
    {
        Id = id,
        Ok = false,
        Error = error,
        ErrorCode = code,
    };
}

/// <summary>Worker 暴露的方法名。写死在共享库里，两侧不可能拼错。</summary>
public static class WorkerMethods
{
    public const string Hello = "hello";
    public const string Scan = "scan";
    public const string TracePopup = "trace.popup";
    public const string ProcessTree = "process.tree";
    public const string Relations = "relations.analyze";
    public const string CloseGroup = "close.group";
    public const string CloseRecheck = "close.recheck";
    public const string ProcessList = "process.list";
    public const string ProcessKill = "process.kill";
    public const string RevealPath = "shell.reveal";
    public const string ShellOpen = "shell.open";
    public const string ProcessStats = "process.stats";
    public const string AppsDefaults = "apps.defaults";
    public const string BrowserStartup = "browser.startup";
    public const string BrowserReset = "browser.reset";
    public const string PlanByPath = "uninstall.planByPath";
    public const string Observe = "observe.start";
    public const string UninstallCatalog = "uninstall.catalog";
    public const string UninstallPlan = "uninstall.plan";
    public const string UninstallStep = "uninstall.step";
    public const string RevivalScan = "revival.scan";
    public const string ResetReadiness = "reset.readiness";
    public const string ResetChecklist = "reset.checklist";
    public const string LogTail = "log.tail";
    public const string LogOpen = "log.open";
    public const string StateGet = "state.get";
    public const string StateMark = "state.mark";
    public const string Elevate = "elevate";
    public const string Shutdown = "shutdown";

    public static readonly string[] All =
    {
        Hello, Scan, TracePopup, ProcessTree, Relations, CloseGroup, CloseRecheck, Observe,
        ProcessList, ProcessKill, RevealPath, ShellOpen, ProcessStats, AppsDefaults, BrowserStartup, BrowserReset, PlanByPath,
        UninstallCatalog, UninstallPlan, UninstallStep, RevivalScan, ResetReadiness, ResetChecklist,
        LogTail, LogOpen, StateGet, StateMark, Elevate, Shutdown,
    };
}
