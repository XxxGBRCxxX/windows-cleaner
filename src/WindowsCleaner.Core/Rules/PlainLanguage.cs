using System.Text;
using WindowsCleaner.Core.Models;

namespace WindowsCleaner.Core.Rules;

/// <summary>
/// 通俗语言模式（默认开）。
///
/// 这个工具的读者不是安全工程师：他们只想知道「这东西有没有问题、我该怎么办」。
/// 所以界面上凡是解释性的文字，默认都说人话；技术词放括号里或 Tooltip，
/// 想深究的人自己去看（设置页有一张术语对照表）。
///
/// 重要：**只用于解释性文字**（判定理由、说明、提示）。
/// 路径、命令行、注册表键名绝对不能过这一层——把 "svchost" 换成中文，路径就废了。
/// </summary>
public static class PlainLanguage
{
    /// <summary>是否启用通俗语言（由设置页控制，默认开）。</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>术语 → 通俗说法。按长度倒序替换，避免「WMI 订阅」被「WMI」先吃掉。</summary>
    private static readonly (string Tech, string Plain)[] Terms =
    {
        ("TaskCache", "系统的任务登记表"),
        ("WMI 订阅", "系统里的自动触发脚本"),
        ("WMI", "系统的自动触发机制"),
        ("互拉", "互相拉起"),
        ("看门狗", "互相拉起的进程"),
        ("命名互斥体", "几个程序共用的暗号"),
        ("互斥体/事件", "共用暗号"),
        ("目录签名", "系统自带签名"),
        ("boot/system 级", "开机最早期加载的"),
        ("启动类型是 boot", "开机最早期加载的"),
        ("顶层线程", "线程"),
        ("孤儿服务", "只剩登记、程序已经没了的服务"),
        ("服务二进制", "服务背后的程序文件"),
        ("svchost 共享进程", "系统统一代管的后台服务"),
        ("ImagePath", "后台服务的程序路径"),
        ("ServiceDll", "后台服务真正加载的文件"),
        ("SD 值缺失", "权限记录被抹掉了"),
        ("SD 值", "权限记录"),
        ("Index 为 0", "登记序号被清零"),
        ("Index 值缺失", "登记序号丢了"),
        ("隐藏计划任务", "被藏起来的定时任务"),
        ("计划任务", "定时任务"),
        ("注册表启动项", "开机自动启动项"),
        ("注册表", "系统配置登记表"),
        ("编码参数", "加密过的启动参数"),
        ("-EncodedCommand", "-加密命令"),
        ("-enc", "-加密"),
        ("AUMID", "系统通知里的来源编号"),
        ("ETW", "系统的进程监控"),
        ("HMAC", "防篡改校验码"),
        ("UAC", "管理员授权窗口"),
        ("提权", "以管理员身份运行"),
        ("PID", "进程编号"),
        ("签名者与文件声明的公司名明显不符", "签名对不上它自称的公司"),
        ("数字签名无效", "身份证明对不上（签名无效，可能被改过）"),
        ("没有数字签名", "没有身份证明（没有数字签名）"),
        ("签名无效", "身份证明对不上"),
        ("签名状态无法确认", "查不到身份证明"),
        ("签名未知", "查不到身份证明"),
        ("签名", "身份证明"),
        ("命令行含", "启动参数里有"),
        ("命令行", "启动参数"),
        ("驱动", "驱动（更底层的系统程序）"),
        ("内核态", "系统内核里"),
        ("句柄", "句柄（系统资源）"),
        ("环境变量", "系统变量"),
        ("白名单", "保护名单"),
    };

    /// <summary>把一段解释性文字转成通俗说法。</summary>
    public static string ToPlain(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        if (!Enabled) return text;

        var result = text;
        foreach (var (tech, plain) in Terms)
        {
            if (result.IndexOf(tech, StringComparison.OrdinalIgnoreCase) < 0) continue;
            result = result.Replace(tech, plain, StringComparison.OrdinalIgnoreCase);
        }
        return result;
    }

    /// <summary>批量转换（判定理由那种字符串列表）。</summary>
    public static List<string> ToPlain(IEnumerable<string>? lines) =>
        lines is null ? new List<string>() : lines.Select(ToPlain).ToList();

    /// <summary>风险等级：短标签（列表里用）。</summary>
    public static string RiskShort(RiskLevel level) => level switch
    {
        RiskLevel.High => "高",
        RiskLevel.Medium => "中",
        RiskLevel.Low => "低",
        _ => "提示",
    };

    /// <summary>风险等级：通俗解释（详情里用）。</summary>
    public static string RiskLong(RiskLevel level) => level switch
    {
        RiskLevel.High => "很可能有问题",
        RiskLevel.Medium => "有点可疑，值得看一眼",
        RiskLevel.Low => "基本正常，只是记一笔",
        _ => "只是信息",
    };

    /// <summary>类别名（列表列头 / 标签用）。关掉通俗语言后回到专业说法。</summary>
    public static string Category(TraceCategory category) => Enabled ? CategoryPlain(category) : CategoryTech(category);

    private static string CategoryPlain(TraceCategory category) => category switch
    {
        TraceCategory.PopupSource => "弹窗来源",
        TraceCategory.RunKey => "开机自动启动",
        TraceCategory.StartupFolder => "开机自动启动（文件夹）",
        TraceCategory.ScheduledTask => "定时任务",
        TraceCategory.WmiSubscription => "系统自动触发的脚本",
        TraceCategory.Service => "后台服务",
        TraceCategory.Driver => "驱动",
        TraceCategory.MutualWatchdog => "互相拉起的进程",
        TraceCategory.UninstallEntry => "已安装的程序",
        TraceCategory.ResidualFile => "残留文件",
        TraceCategory.ResidualRegistry => "残留记录",
        TraceCategory.BrowserNotification => "浏览器通知",
        TraceCategory.Process => "进程",
        _ => category.ToString(),
    };

    private static string CategoryTech(TraceCategory category) => category switch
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
        _ => category.ToString(),
    };

    /// <summary>签名状态的通俗说法。</summary>
    public static string Signature(SignatureStatus status) => status switch
    {
        SignatureStatus.ValidEmbedded => "有身份证明（签名有效）",
        SignatureStatus.ValidCatalog => "系统自带（系统签名）",
        SignatureStatus.Unsigned => "没有身份证明",
        SignatureStatus.Invalid => "身份证明对不上",
        _ => "查不到身份证明",
    };

    /// <summary>证据键名的通俗说法（值不动，值里常常是路径）。</summary>
    public static string EvidenceKey(string key) => key switch
    {
        "服务名" => "服务内部名",
        "ImagePath" => "服务程序路径",
        "ServiceDll" => "服务真正加载的文件",
        "二进制文件" => "服务程序文件",
        "可执行文件" => "程序文件",
        "注册表位置" => "配置登记位置",
        "值名" => "项名",
        "原值" => "原来的内容",
        "任务全名" => "任务全名",
        "运行身份" => "以谁的身份运行",
        "权限级别" => "权限级别",
        "触发器数量" => "触发条件有几个",
        "过滤器查询" => "触发条件",
        "消费者类" => "触发后干什么（类型）",
        "命令模板" => "触发后执行的命令",
        "AUMID" => "通知来源编号",
        _ => key,
    };

    /// <summary>设置页里的术语对照表。</summary>
    public static IReadOnlyList<(string Tech, string Plain)> Glossary() =>
        Terms.Where(t => t.Tech.Length >= 3).OrderBy(t => t.Tech, StringComparer.CurrentCulture).ToList();

    /// <summary>给报告/纯文本用：把一段说明拼成「通俗说法（技术词）」的形式。</summary>
    public static string WithTech(string plain, string tech)
    {
        if (!Enabled) return tech;
        return string.IsNullOrEmpty(tech) ? plain : plain + "（" + tech + "）";
    }
}
