using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Util;

namespace WindowsCleaner.Core.Rules;

/// <summary>风险判定的输入。刻意做成「纯数据」，这样规则引擎可以脱离 Windows 单测。</summary>
public sealed class RiskInput
{
    public TraceCategory Category { get; set; } = TraceCategory.Process;
    public string? Path { get; set; }
    public string? DisplayName { get; set; }
    public string? CommandLine { get; set; }
    public string? Publisher { get; set; }
    public SignatureInfo? Signature { get; set; }

    /// <summary>计划任务：Settings.Hidden 为 true。</summary>
    public bool TaskHidden { get; set; }

    /// <summary>计划任务的路径（不是动作路径），例如 "\Microsoft\Windows\Defrag\"。</summary>
    public string? TaskPath { get; set; }

    /// <summary>TaskCache 深度检查发现异常（SD 缺失 / Index 为 0 或缺失）。</summary>
    public bool TaskCacheAnomaly { get; set; }

    public string? TaskCacheDetail { get; set; }

    /// <summary>服务注册了但二进制不存在（孤儿服务）。</summary>
    public bool ServiceBinaryMissing { get; set; }

    /// <summary>WMI 事件消费者（CommandLineEventConsumer / ActiveScriptEventConsumer）。</summary>
    public bool WmiConsumer { get; set; }

    /// <summary>互拉关系中的一员。</summary>
    public bool WatchdogMember { get; set; }

    /// <summary>启动项指向的路径已不存在。</summary>
    public bool TargetMissing { get; set; }

    /// <summary>驱动服务。</summary>
    public bool IsDriver { get; set; }

    /// <summary>服务启动类型 0/1（boot/system 级），这类驱动动之前要格外小心。</summary>
    public bool BootOrSystemStart { get; set; }

    /// <summary>探测器自己发现的可疑点（例如 Winlogon 的 Shell 被追加了命令）。</summary>
    public int ExtraScore { get; set; }

    public List<string> ExtraReasons { get; set; } = new();
}

/// <summary>
/// RiskLevel 判定规则（任务书 2.3）。规则分两层：
/// 1）加分制：路径 + 签名 + 命令行特征，得到 0..100 的分；
/// 2）硬规则：命中即直接 High（隐藏任务、WMI 订阅、互拉、TaskCache 异常）。
/// 无论哪条，都必须写出「为什么」，UI 与导出报告都展示 reasons。
/// </summary>
public static class RiskEngine
{
    /// <summary>已知端点安全产品的签名者/命令行关键词：它们的 WMI 订阅属于正常实现。</summary>
    private static readonly string[] KnownSecurityVendors =
    {
        "Microsoft", "CrowdStrike", "SentinelOne", "Symantec", "Norton", "McAfee", "Kaspersky",
        "ESET", "Bitdefender", "Trend Micro", "Sophos", "Avast", "AVG", "K7", "Panda",
        "FireEye", "Trellix", "Cybereason", "Carbon Black", "VMware", "Zscaler", "Cylance",
        "Huorong", "火绒", "Qihoo", "360", "Tencent", "腾讯", "QiAnXin", "奇安信", "Sangfor", "深信服",
    };

    public static (RiskLevel Level, List<string> Reasons) Evaluate(RiskInput input)
    {
        var reasons = new List<string>();
        var score = 0;
        var forced = RiskLevel.Info;

        if (input.ExtraScore != 0) score += input.ExtraScore;
        if (input.ExtraReasons.Count > 0) reasons.AddRange(input.ExtraReasons);

        var family = PathRisk.Family(input.Path);
        switch (family)
        {
            case PathFamily.AppData:
                score += 45;
                reasons.Add("可执行文件落在用户 AppData 目录（普通用户可写，流氓软件最常见的落地点）");
                break;
            case PathFamily.UserTemp:
            case PathFamily.WindowsTemp:
                score += 50;
                reasons.Add("可执行文件落在临时目录，正常软件不会长期驻留这里");
                break;
            case PathFamily.UserProfile:
                score += 40;
                reasons.Add("可执行文件落在用户个人目录（桌面 / 下载 / 文档）");
                break;
            case PathFamily.ProgramData:
                score += 30;
                reasons.Add("可执行文件落在 ProgramData，普通用户可写");
                break;
            case PathFamily.WindowsOther:
                score += 10;
                reasons.Add("可执行文件在 Windows 目录内的非标准位置");
                break;
            case PathFamily.ProgramFiles:
                score += 5;
                break;
            case PathFamily.System:
                score -= 10;
                break;
        }

        var sig = input.Signature;
        switch (sig?.Status)
        {
            case SignatureStatus.Unsigned:
                score += 45;
                reasons.Add("可执行文件没有数字签名");
                break;
            case SignatureStatus.Invalid:
                score += 55;
                reasons.Add("数字签名无效（文件可能被替换或篡改）");
                break;
            case SignatureStatus.Unknown:
                score += 20;
                reasons.Add("签名状态无法确认");
                break;
            case SignatureStatus.ValidEmbedded:
            case SignatureStatus.ValidCatalog:
                if (CriticalWhiteList.IsMicrosoftSigner(sig))
                {
                    score -= 25;
                    reasons.Add("签名者为 Microsoft");
                }
                else
                {
                    score += 5;
                }
                break;
        }

        if (sig is { IsValid: true } && SignerMismatch(sig, input.Publisher, input.DisplayName))
        {
            score += 15;
            reasons.Add("签名者与文件声明的公司名明显不符（" + sig.SignerCommonName + " vs " + (input.Publisher ?? input.DisplayName) + "）");
        }

        if (CmdLine.LooksEncoded(input.CommandLine))
        {
            score += 25;
            reasons.Add("命令行含编码参数（-enc / -EncodedCommand / FromBase64String），是无文件落地的典型写法");
        }

        if (input.TargetMissing && input.Category is TraceCategory.RunKey or TraceCategory.StartupFolder or TraceCategory.ScheduledTask)
        {
            score += 20;
            reasons.Add("启动项指向的可执行文件已经不存在（残留，或清理了一半）");
        }

        switch (input.Category)
        {
            case TraceCategory.ScheduledTask:
                if (input.TaskHidden && !CriticalWhiteList.IsMicrosoftTaskPath(input.TaskPath))
                {
                    forced = RiskLevel.High;
                    reasons.Add("非 Microsoft 路径下的隐藏计划任务（schtasks 与任务计划界面里默认看不到）");
                }
                if (input.TaskCacheAnomaly)
                {
                    forced = RiskLevel.High;
                    reasons.Add("TaskCache 深度检查异常：" + (input.TaskCacheDetail ?? "SD 或 Index 值不正常，任务可能已从常规接口消失但仍在执行"));
                }
                if (PathRisk.IsUserWritable(family) && !CriticalWhiteList.IsMicrosoftTaskPath(input.TaskPath))
                {
                    score += 30;
                    reasons.Add("任务动作指向用户可写目录");
                }
                break;

            case TraceCategory.WmiSubscription:
                if (input.WmiConsumer && !IsKnownSecurityVendor(input.CommandLine))
                {
                    forced = RiskLevel.High;
                    reasons.Add("WMI 事件订阅带命令行/脚本消费者，且不属于已知端点安全产品");
                }
                else if (input.WmiConsumer)
                {
                    score += 10;
                    reasons.Add("WMI 事件消费者属于已知端点安全产品，仅报告");
                }
                break;

            case TraceCategory.Service:
            case TraceCategory.Driver:
                if (PathRisk.IsSuspiciousServicePath(input.Path))
                {
                    if (input.IsDriver) forced = RiskLevel.High;
                    score += 40;
                    reasons.Add("服务二进制不在 System32 / SysWOW64（" + PathRisk.Describe(family) + "）");
                }
                if (input.ServiceBinaryMissing)
                {
                    score += 20;
                    reasons.Add("孤儿服务：注册表里有，二进制文件已不存在（卸载残留信号）");
                }
                if (input.BootOrSystemStart)
                {
                    score += 15;
                    reasons.Add("启动类型是 boot / system 级驱动，删除顺序错了会导致启动失败");
                }
                break;

            case TraceCategory.MutualWatchdog:
                forced = RiskLevel.High;
                reasons.Add("存在互拉（看门狗）关系的进程组");
                if (input.WatchdogMember) score += 10;
                break;

            case TraceCategory.BrowserNotification:
                score += 10;
                reasons.Add("通知来自浏览器通知通道，需要到站点权限或扩展里撤销，而不是删浏览器");
                break;
        }

        // 微软签名 + 系统目录 = 最多 Low（只报告）。
        if (family == PathFamily.System && CriticalWhiteList.IsMicrosoftSigner(sig) && forced < RiskLevel.High)
        {
            if (score > 15) reasons.Add("系统目录 + 微软签名：已按白名单降级为只报告");
            score = Math.Min(score, 15);
        }

        // 「已安装程序」这一类的路径与签名权重压到 40%：
        // 按用户安装的程序把卸载器放在 AppData、且没有签名，是当前很常见的正常情况，
        // 不压低就会满屏 High，把真正的可疑项淹掉。
        if (input.Category == TraceCategory.UninstallEntry) score = (int)Math.Round(score * 0.4);

        var level = score switch
        {
            >= 70 => RiskLevel.High,
            >= 40 => RiskLevel.Medium,
            >= 15 => RiskLevel.Low,
            _ => RiskLevel.Info,
        };

        if (forced > level) level = forced;
        if (reasons.Count == 0) reasons.Add("未命中任何可疑规则");
        return (level, reasons);
    }

    /// <summary>签名者与服务商名是否「明显不符」（两侧都非空且互不包含时才算不符）。</summary>
    public static bool SignerMismatch(SignatureInfo sig, string? publisher, string? displayName)
    {
        if (!sig.IsValid) return false;
        var cn = Normalize(sig.SignerCommonName);
        if (cn.Length < 2) return false;
        var candidates = new[] { publisher, displayName }
            .Select(Normalize)
            .Where(s => s.Length >= 2)
            .ToList();
        if (candidates.Count == 0) return false;
        return candidates.All(c => !c.Contains(cn, StringComparison.OrdinalIgnoreCase)
                                   && !cn.Contains(c, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsKnownSecurityVendor(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return false;
        return KnownSecurityVendors.Any(v => commandLine.Contains(v, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 公司名归一化。只去掉英文公司后缀与标点，
    /// **不要去掉中文的「科技/有限公司」**——去掉之后「腾讯科技」会变成「腾讯」，
    /// 与英文签名者比较时容易误判成「相符」或干脆被长度过滤掉。
    /// </summary>
    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var s = value.Trim();
        foreach (var suffix in new[]
                 {
                     "Co., Ltd.", "Co.,Ltd.", "Co., Ltd", "Co.,Ltd", "Ltd.", "Ltd", "Inc.", "Inc",
                     "LLC", "GmbH", "Corporation", "Corp.", "Corp", "Limited", "Company",
                 })
        {
            s = s.Replace(suffix, "", StringComparison.OrdinalIgnoreCase);
        }
        return s.Replace(" ", "").Replace(",", "").Replace(".", "").Trim();
    }

    /// <summary>把一组 TraceItem 里的最高等级取出来，用于「本机整体风险」提示。</summary>
    public static RiskLevel Aggregate(IEnumerable<TraceItem> items)
    {
        var level = RiskLevel.Info;
        foreach (var item in items)
        {
            if (item.Risk > level) level = item.Risk;
        }
        return level;
    }
}
