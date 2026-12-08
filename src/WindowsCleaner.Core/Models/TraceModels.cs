using System.Text.Json.Serialization;

namespace WindowsCleaner.Core.Models;

/// <summary>数字签名信息（任务书 2.2 SignatureInfo）。</summary>
public sealed class SignatureInfo
{
    public SignatureStatus Status { get; set; } = SignatureStatus.Unknown;

    /// <summary>签名者证书 Subject（人类可读），取不到就是空串。</summary>
    public string Signer { get; set; } = "";

    /// <summary>签名者证书里的 CN（组织名），用于「签名者与产品名是否明显不符」的判定。</summary>
    public string SignerCommonName { get; set; } = "";

    public string Issuer { get; set; } = "";

    public string Thumbprint { get; set; } = "";

    /// <summary>文件版本信息里的公司名（未签名的文件也可能有）。</summary>
    public string CompanyName { get; set; } = "";

    /// <summary>文件版本信息里的产品名。</summary>
    public string ProductName { get; set; } = "";

    public string FileDescription { get; set; } = "";

    /// <summary>WinVerifyTrust / CryptCATAdmin 返回的原始 HRESULT，排错用。</summary>
    public int HResult { get; set; }

    [JsonIgnore]
    public bool IsValid => Status is SignatureStatus.ValidEmbedded or SignatureStatus.ValidCatalog;

    [JsonIgnore]
    public string StatusText => Status switch
    {
        SignatureStatus.ValidEmbedded => "有效签名",
        SignatureStatus.ValidCatalog => "有效签名（系统目录签名）",
        SignatureStatus.Unsigned => "无签名",
        SignatureStatus.Invalid => "签名无效",
        _ => "签名未知",
    };

    [JsonIgnore]
    public string SignerText => IsValid
        ? (string.IsNullOrWhiteSpace(SignerCommonName) ? "签名者未知" : SignerCommonName)
        : StatusText;

    public SignatureInfo Clone() => (SignatureInfo)MemberwiseClone();
}

/// <summary>建议动作。UI 只把它渲染成按钮，真正执行时还要过白名单与二次确认。</summary>
public sealed class RemovalAction
{
    public RemovalKind Kind { get; set; } = RemovalKind.None;

    /// <summary>动作目标：注册表值名 / 服务名 / 任务全名 / 目录路径。</summary>
    public string Target { get; set; } = "";

    public bool RequiresElevation { get; set; }

    /// <summary>动作不可逆时为 false（改名可回退，删除注册表值需要事先导出备份）。</summary>
    public bool IsReversible { get; set; } = true;

    public string Description { get; set; } = "";

    /// <summary>前置条件（例如「必须先停服务」「必须先卸载驱动」）。</summary>
    public string? Precondition { get; set; }
}

/// <summary>
/// 一条可解释的发现（任务书 2.2 TraceItem）。
/// Id 在同一个扫描报告内唯一；UI 用它做选择与动作寻址。
/// </summary>
public sealed class TraceItem
{
    public string Id { get; set; } = "";

    public TraceCategory Category { get; set; }

    public RiskLevel Risk { get; set; } = RiskLevel.Info;

    public string DisplayName { get; set; } = "";

    public string? ExecutablePath { get; set; }

    public string? CommandLine { get; set; }

    public SignatureInfo? Signature { get; set; }

    /// <summary>从落地点到最终执行体的链条，例如 Run → cmd /c → 落盘 exe。</summary>
    public List<string> PersistenceChain { get; set; } = new();

    public RemovalAction? Removal { get; set; }

    public bool IsReversible { get; set; } = true;

    /// <summary>证据键值对；值一律是可读文本，不塞二进制。</summary>
    public Dictionary<string, string> Evidence { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>逐条风险理由，UI 直接展示，不允许只给一个等级。</summary>
    public List<string> RiskReasons { get; set; } = new();

    /// <summary>落地坐标（注册表键、任务全名、服务名、文件路径）。</summary>
    public string? SourceKey { get; set; }

    /// <summary>true 表示当前权限查不全（例如非管理员读不到 TaskCache）。</summary>
    public bool NeedsElevation { get; set; }

    /// <summary>给用户的结论式说明。</summary>
    public string? Detail { get; set; }

    public DateTimeOffset ObservedAt { get; set; } = DateTimeOffset.Now;

    [JsonIgnore]
    public string RiskText => Risk switch
    {
        RiskLevel.High => "高",
        RiskLevel.Medium => "中",
        RiskLevel.Low => "低",
        _ => "提示",
    };

    [JsonIgnore]
    public string CategoryText => Category switch
    {
        TraceCategory.PopupSource => "弹窗来源",
        TraceCategory.RunKey => "注册表启动项",
        TraceCategory.StartupFolder => "启动文件夹",
        TraceCategory.ScheduledTask => "计划任务",
        TraceCategory.WmiSubscription => "WMI 订阅",
        TraceCategory.Service => "服务",
        TraceCategory.Driver => "驱动",
        TraceCategory.MutualWatchdog => "互拉进程",
        TraceCategory.UninstallEntry => "已安装程序",
        TraceCategory.ResidualFile => "残留文件",
        TraceCategory.ResidualRegistry => "残留注册表",
        TraceCategory.BrowserNotification => "浏览器通知",
        TraceCategory.Process => "进程",
        _ => Category.ToString(),
    };

    public string EvidenceText() => string.Join("；", Evidence.Select(kv => $"{kv.Key}={kv.Value}"));

    public TraceItem Clone()
    {
        var c = (TraceItem)MemberwiseClone();
        c.PersistenceChain = new List<string>(PersistenceChain);
        c.Evidence = new Dictionary<string, string>(Evidence, StringComparer.OrdinalIgnoreCase);
        c.RiskReasons = new List<string>(RiskReasons);
        c.Signature = Signature?.Clone();
        c.Removal = Removal is null ? null : new RemovalAction
        {
            Kind = Removal.Kind,
            Target = Removal.Target,
            RequiresElevation = Removal.RequiresElevation,
            IsReversible = Removal.IsReversible,
            Description = Removal.Description,
            Precondition = Removal.Precondition,
        };
        return c;
    }
}

/// <summary>互拉关系图里的一个进程节点。</summary>
public sealed class ProcessNode
{
    public int Pid { get; set; }

    public string Name { get; set; } = "";

    public string? ExecutablePath { get; set; }

    public string? CommandLine { get; set; }

    public SignatureStatus SignatureStatus { get; set; } = SignatureStatus.Unknown;

    public string SignerCommonName { get; set; } = "";

    /// <summary>无法获得挂起/终止权限时为 true（这就是本工具「受保护」的操作性定义）。</summary>
    public bool IsProtected { get; set; }

    public int ParentPid { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>拿不到权限的原话，直接展示给用户。</summary>
    public string? ProtectionReason { get; set; }

    [JsonIgnore]
    public string SignatureText => SignatureStatus switch
    {
        SignatureStatus.ValidEmbedded => "有效",
        SignatureStatus.ValidCatalog => "有效（目录签名）",
        SignatureStatus.Unsigned => "无签名",
        SignatureStatus.Invalid => "无效",
        _ => "未知",
    };
}

/// <summary>一组存在互拉关系的进程（任务书 2.2 ProcessRelation）。</summary>
public sealed class ProcessRelation
{
    public string GroupId { get; set; } = "";

    public List<ProcessNode> Processes { get; set; } = new();

    public RelationType RelationType { get; set; } = RelationType.ParentChild;

    public Dictionary<string, string> Evidence { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool CanManualClose { get; set; }

    public string? CloseBlockReason { get; set; }

    public string DisplayName { get; set; } = "";

    public List<string> RiskReasons { get; set; } = new();

    public DateTimeOffset ObservedAt { get; set; } = DateTimeOffset.Now;

    [JsonIgnore]
    public string RelationText => RelationType switch
    {
        RelationType.ParentChild => "父子进程",
        RelationType.NamedObject => "共享命名对象",
        RelationType.CoDirectorySameSigner => "同目录同签名",
        RelationType.DynamicObserved => "动态观测到互拉",
        _ => RelationType.ToString(),
    };

    [JsonIgnore]
    public string PidText => string.Join(", ", Processes.Select(p => p.Pid));

    [JsonIgnore]
    public string NamesText => string.Join(", ", Processes.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase));
}

/// <summary>单个探测器的执行结果，扫描报告里逐条列出。</summary>
public sealed class ProbeStatus
{
    public string Name { get; set; } = "";

    public ProbeState State { get; set; } = ProbeState.Ok;

    public string Detail { get; set; } = "";

    public bool RequiresElevation { get; set; }

    public int ItemCount { get; set; }

    public long ElapsedMs { get; set; }

    [JsonIgnore]
    public string StateText => State switch
    {
        ProbeState.Ok => "完成",
        ProbeState.Partial => "部分完成",
        ProbeState.Skipped => "未执行",
        ProbeState.Failed => "失败",
        ProbeState.NeedsElevation => "需要管理员",
        _ => State.ToString(),
    };
}

/// <summary>一次快扫/深扫的完整结果。</summary>
public sealed class ScanReport
{
    public string Id { get; set; } = "";

    /// <summary>"quick" 或 "deep"。</summary>
    public string Kind { get; set; } = "deep";

    public DateTimeOffset GeneratedAt { get; set; } = DateTimeOffset.Now;

    public long DurationMs { get; set; }

    public bool Elevated { get; set; }

    public string UserName { get; set; } = "";

    public string MachineName { get; set; } = "";

    public string OsVersion { get; set; } = "";

    public List<TraceItem> Items { get; set; } = new();

    public List<ProcessRelation> Relations { get; set; } = new();

    public List<ProbeStatus> Probes { get; set; } = new();

    [JsonIgnore]
    public int HighCount => Items.Count(i => i.Risk == RiskLevel.High);

    [JsonIgnore]
    public int MediumCount => Items.Count(i => i.Risk == RiskLevel.Medium);

    [JsonIgnore]
    public int LowCount => Items.Count(i => i.Risk <= RiskLevel.Low);

    [JsonIgnore]
    public string SummaryText =>
        $"共 {Items.Count} 条（高 {HighCount} / 中 {MediumCount} / 低与提示 {LowCount}），互拉关系组 {Relations.Count} 个，耗时 {DurationMs} 毫秒";

    [JsonIgnore]
    public string ScopeWarning
    {
        get
        {
            var limited = Probes.Where(p => p.State is ProbeState.Partial or ProbeState.NeedsElevation or ProbeState.Failed or ProbeState.Skipped).ToList();
            if (limited.Count == 0) return "";
            return "本次有 " + limited.Count + " 项探测没有查全：" +
                   string.Join("；", limited.Select(p => p.Name + "（" + p.StateText + "：" + p.Detail + "）"));
        }
    }
}

/// <summary>「5 秒复查」与复活链用的进程指纹。</summary>
public sealed record ProcessFingerprint(int Pid, string Name, string? Path, DateTimeOffset? StartedAt)
{
    public bool SameIdentity(ProcessFingerprint other) =>
        string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path ?? "", other.Path ?? "", StringComparison.OrdinalIgnoreCase);
}
