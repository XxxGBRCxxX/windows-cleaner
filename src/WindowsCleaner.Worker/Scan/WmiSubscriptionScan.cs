using System.Diagnostics;
using System.Management;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;

namespace WindowsCleaner.Worker.Scan;

/// <summary>
/// WMI 事件订阅三元组（任务书 3.2.3）：__EventFilter + 事件消费者 + __FilterToConsumerBinding。
/// 只做一次 WQL 查询，不常驻监听。root\subscription 通常要管理员才能读，
/// 读不到就如实报 NeedsElevation，不返回空表假装「没问题」。
/// </summary>
public sealed class WmiSubscriptionScan : IScanProbe
{
    public string Name => "WMI 事件订阅";

    private static readonly (string Class, string Kind)[] ConsumerClasses =
    {
        ("CommandLineEventConsumer", "命令行消费者"),
        ("ActiveScriptEventConsumer", "脚本消费者"),
        ("LogFileEventConsumer", "日志文件消费者"),
        ("NTEventLogEventConsumer", "事件日志消费者"),
        ("SMTPEventConsumer", "邮件消费者"),
    };

    public Task<ProbeResult> RunAsync(ScanContext ctx, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var items = new List<TraceItem>();

        try
        {
            var scope = new ManagementScope(@"root\subscription");
            scope.Connect();

            var filters = Query(scope, "SELECT * FROM __EventFilter");
            var consumers = new List<(string Class, string Kind, ManagementBaseObject Obj)>();
            foreach (var (cls, kind) in ConsumerClasses)
            {
                foreach (var obj in Query(scope, "SELECT * FROM " + cls)) consumers.Add((cls, kind, obj));
            }
            var bindings = Query(scope, "SELECT * FROM __FilterToConsumerBinding");

            var filterByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in filters)
            {
                var name = Prop(f, "Name");
                var query = Prop(f, "Query");
                if (name.Length > 0) filterByName[name] = query;
            }

            var boundFilterNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in bindings)
            {
                string filterPath;
                string consumerPath;
                using (b)
                {
                    filterPath = Prop(b, "Filter");
                    consumerPath = Prop(b, "Consumer");
                }

                var filterName = RefName(filterPath);
                var consumerShort = RefName(consumerPath).Split(':').Last();
                boundFilterNames.Add(filterName);

                var consumer = consumers.FirstOrDefault(c =>
                    string.Equals(RefName(c.Obj["Name"] as string ?? consumerShort), consumerShort, StringComparison.OrdinalIgnoreCase)
                    || (consumerPath.Contains(c.Class, StringComparison.OrdinalIgnoreCase)
                        && consumerPath.Contains(Prop(c.Obj, "Name"), StringComparison.OrdinalIgnoreCase)));

                var kind = consumer.Kind ?? "未知消费者";
                var className = consumer.Class ?? "未知类";
                var consumerNameText = consumer.Obj is null ? consumerShort : Prop(consumer.Obj, "Name");
                if (consumerNameText.Length == 0) consumerNameText = consumerShort;
                var commandTemplate = consumer.Obj is null ? "" : Prop(consumer.Obj, "CommandTemplate");
                if (commandTemplate.Length == 0 && consumer.Obj is not null) commandTemplate = Prop(consumer.Obj, "ScriptText");

                var sourceKey = "wmi|" + filterName + "|" + consumerShort;
                var exePath = CmdLineExeOf(commandTemplate);
                var item = ctx.Item(TraceCategory.WmiSubscription,
                    $"{consumerNameText}（{kind}）", sourceKey, exePath, commandTemplate);
                item.Signature = ctx.Deep ? ctx.Signature(exePath) : null;
                item.PersistenceChain.Add("WMI 过滤器 " + filterName + " → " + className + " " + consumerNameText);
                if (!string.IsNullOrEmpty(commandTemplate))
                    item.PersistenceChain.Add("消费者命令：" + commandTemplate);
                item.Evidence["过滤器名称"] = filterName;
                item.Evidence["过滤器查询"] = filterByName.TryGetValue(filterName, out var q) ? q : "";
                item.Evidence["消费者类"] = className;
                item.Evidence["消费者名称"] = consumerNameText;
                if (!string.IsNullOrEmpty(commandTemplate)) item.Evidence["命令模板"] = commandTemplate;
                item.Evidence["绑定"] = filterPath + " ← " + consumerPath;

                var input = new RiskInput
                {
                    Path = exePath,
                    CommandLine = commandTemplate,
                    Signature = item.Signature,
                    WmiConsumer = true,
                };
                item.Detail = "WMI 订阅可以在某个事件发生时执行命令，正常软件极少用它自启或保活；删掉它不会影响系统本身。";
                item.Removal = new RemovalAction
                {
                    Kind = RemovalKind.DeleteWmiSubscription,
                    Target = sourceKey,
                    RequiresElevation = true,
                    IsReversible = true,
                    Description = "删除这条过滤器/消费者/绑定（定义已写入报告，可按记录重建）",
                };
                items.Add(ctx.Finalize(item, input));
            }

            // 有过滤器但没有任何绑定的：只报告存在，不判 High。
            foreach (var f in filters)
            {
                var name = Prop(f, "Name");
                if (name.Length == 0 || boundFilterNames.Contains(name)) continue;
                var query = Prop(f, "Query");
                var item = ctx.Item(TraceCategory.WmiSubscription, "未绑定的过滤器 " + name, "wmi-filter|" + name);
                item.PersistenceChain.Add("WMI 过滤器 " + name);
                item.Evidence["过滤器名称"] = name;
                item.Evidence["过滤器查询"] = query;
                item.Detail = "这个过滤器没有绑定任何消费者，通常不产生实际动作。";
                item.Removal = null;
                items.Add(ctx.Finalize(item, new RiskInput { WmiConsumer = false }));
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            sw.Stop();
            return Task.FromResult(ProbeResult.NeedsElevation(Name,
                "读不到 root\\subscription（" + ex.Message + "），需要以管理员身份做一次深度检查", sw.ElapsedMilliseconds));
        }
        catch (ManagementException ex)
        {
            sw.Stop();
            return Task.FromResult(ProbeResult.Failed(Name, "WMI 查询失败：" + ex.Message, sw.ElapsedMilliseconds));
        }
        catch (Exception ex)
        {
            sw.Stop();
            return Task.FromResult(ProbeResult.Failed(Name, "WMI 订阅扫描失败：" + ex.Message, sw.ElapsedMilliseconds));
        }

        sw.Stop();
        return Task.FromResult(ProbeResult.Ok(Name, items, sw.ElapsedMilliseconds));
    }

    private static List<ManagementBaseObject> Query(ManagementScope scope, string wql)
    {
        var list = new List<ManagementBaseObject>();
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(wql));
        using var results = searcher.Get();
        foreach (ManagementBaseObject obj in results) list.Add(obj);
        return list;
    }

    private static string RefName(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return "";
        var idx = reference.IndexOf("Name=", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return reference;
        var rest = reference[(idx + 5)..].Trim();
        return rest.Trim('"', '\\', ' ');
    }

    /// <summary>
    /// 安全取属性。用 <c>obj["Missing"]</c> 取不存在的属性会抛 ManagementException
    /// （消息就是一句「找不到」），必须自己判存在。
    /// </summary>
    private static string Prop(ManagementBaseObject obj, string name)
    {
        try
        {
            if (obj.Properties is null) return "";
            foreach (PropertyData property in obj.Properties)
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    return property.Value?.ToString() ?? "";
            }
        }
        catch (Exception)
        {
            return "";
        }
        return "";
    }

    private static string? CmdLineExeOf(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var (exe, _) = Core.Util.CmdLine.Split(command);
        return exe ?? Core.Util.CmdLine.DeepResolveExe(command);
    }
}
