using System.Security.Cryptography;
using System.Text;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Win32;
using WindowsCleaner.Core.Wmi;
using WindowsCleaner.Worker.Scan;

namespace WindowsCleaner.Worker.Analyze;

/// <summary>
/// 互拉关系的**静态**分析（任务书 3.2.5）。不做任何主动干扰式探测：
/// 1）同目录兄弟进程（≥2 个、且至少一个无签名或落在用户可写目录）；
/// 2）组内的父子关系；
/// 3）共享命名互斥体/事件（同目录之外的另一条线索）。
/// 输出只用于「报告 + 用户手动关闭」，绝不自动处置。
/// </summary>
public static class RelationAnalyzer
{
    public static Task<List<ProcessRelation>> AnalyzeAsync(ScanContext ctx, bool staticOnly, CancellationToken ct) =>
        Task.Run(() => Analyze(ctx, staticOnly, ct), ct);

    private static List<ProcessRelation> Analyze(ScanContext ctx, bool staticOnly, CancellationToken ct)
    {
        var snapshot = ProcessCatalog.Snapshot(allowCache: false);
        var me = Environment.ProcessId;

        var candidates = snapshot
            .Where(p => p.Pid > 4 && p.Pid != me)
            .Where(p => !CriticalWhiteList.IsCriticalProcess(p.Name))
            .Where(p => !string.IsNullOrWhiteSpace(p.Path))
            .ToList();

        // 系统目录与微软自有路径不参与分组：svchost 之类的兄弟进程太多，全报出来等于没报。
        var scoped = new List<ProcInfo>();
        foreach (var p in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var family = PathRisk.Family(p.Path);
            if (family == PathFamily.System) continue;
            if (CriticalWhiteList.IsMicrosoftOwnedPath(p.Path)) continue;
            scoped.Add(p);
        }

        var byDirectory = scoped
            .GroupBy(p => PathRisk.DirectoryOf(p.Path) ?? "", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Key.Length > 0)
            .ToList();

        var relations = new List<ProcessRelation>();

        foreach (var group in byDirectory)
        {
            ct.ThrowIfCancellationRequested();
            var procs = group.ToList();
            if (procs.Count < 2) continue;

            var nodes = new List<ProcessNode>();
            var signatures = new Dictionary<int, Core.Models.SignatureInfo>(procs.Count);
            foreach (var proc in procs)
            {
                var sig = ctx.Deep ? ctx.Signature(proc.Path) : new Core.Models.SignatureInfo { Status = SignatureStatus.Unknown };
                signatures[proc.Pid] = sig;
                nodes.Add(new ProcessNode
                {
                    Pid = proc.Pid,
                    Name = proc.Name,
                    ExecutablePath = proc.Path,
                    CommandLine = proc.CommandLine,
                    SignatureStatus = sig.Status,
                    SignerCommonName = sig.SignerCommonName,
                    ParentPid = proc.ParentPid,
                    StartedAt = proc.StartedAt,
                });
            }

            var anySuspicious = procs.Any(p =>
                PathRisk.IsUserWritable(PathRisk.Family(p.Path)) ||
                signatures[p.Pid].Status is SignatureStatus.Unsigned or SignatureStatus.Invalid or SignatureStatus.Unknown);

            if (!anySuspicious) continue;

            var relation = new ProcessRelation
            {
                GroupId = MakeGroupId(group.Key, procs.Select(p => p.Pid)),
                RelationType = RelationType.CoDirectorySameSigner,
                Processes = nodes,
                DisplayName = $"{procs.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault()} 等 {nodes.Count} 个进程",
            };
            relation.Evidence["目录"] = group.Key;
            relation.Evidence["进程数"] = nodes.Count.ToString();
            var signers = signatures.Values.Select(s => s.SignerText).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            relation.Evidence["签名"] = string.Join(" / ", signers);
            if (procs.Any(p => PathRisk.IsUserWritable(PathRisk.Family(p.Path))))
                relation.Evidence["落点"] = "用户可写目录";
            relation.RiskReasons.Add("同一个目录下有 " + nodes.Count + " 个进程，且至少一个没有有效签名");

            var parents = nodes.Where(n => nodes.Any(o => o.Pid == n.ParentPid)).ToList();
            if (parents.Count > 0)
            {
                relation.Evidence["组内父子关系"] = string.Join("；", parents.Select(p => p.ParentPid + " → " + p.Pid));
                relation.RiskReasons.Add("组内存在父子进程关系，关掉子进程后父进程可能把它拉回来");
            }

            relations.Add(relation);
        }

        // 命名对象：按名字把不同目录的进程也串起来。
        if (!staticOnly)
        {
            var allPids = relations.SelectMany(r => r.Processes.Select(p => p.Pid)).Distinct().ToList();
            if (allPids.Count > 1)
            {
                var (objects, note) = NamedObjectProbe.Probe(allPids);
                var byName = objects
                    .GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Select(o => o.Pid).Distinct().Count() > 1)
                    .ToList();

                foreach (var shared in byName)
                {
                    var pids = shared.Select(o => o.Pid).Distinct().ToList();
                    var nodes = relations.SelectMany(r => r.Processes).Where(p => pids.Contains(p.Pid)).DistinctBy(p => p.Pid).ToList();
                    if (nodes.Count < 2) continue;
                    var relation = new ProcessRelation
                    {
                        GroupId = "named-" + ShortHash(shared.Key),
                        RelationType = RelationType.NamedObject,
                        Processes = nodes,
                        DisplayName = "共享命名对象：" + Shorten(shared.Key),
                    };
                    relation.Evidence["命名对象"] = shared.Key;
                    relation.Evidence["类型"] = shared.First().Type;
                    relation.Evidence["对象数"] = shared.Count().ToString();
                    if (note.Length > 0) relation.Evidence["探测说明"] = note;
                    relation.RiskReasons.Add("多个进程打开了同一个命名对象（互斥体/事件），这是互相唤醒的典型做法");
                    relations.Add(relation);
                }
            }
        }

        // 逐组探测「能不能挂起」——这就是「受保护」的操作性定义。
        foreach (var relation in relations)
        {
            var blocked = new List<string>();
            foreach (var node in relation.Processes)
            {
                var (handle, error) = ProcessNative.TryOpenForClose(node.Pid);
                if (handle is null)
                {
                    node.IsProtected = true;
                    node.ProtectionReason = "打开进程被拒绝（Win32 错误 " + error + "）";
                    blocked.Add(node.Name + "(" + node.Pid + ")：" + node.ProtectionReason);
                }
                else
                {
                    handle.Dispose();
                }
            }

            relation.CanManualClose = blocked.Count == 0;
            relation.CloseBlockReason = blocked.Count == 0
                ? null
                : "有 " + blocked.Count + " 个进程拿不到挂起/终止权限，整组操作会被中止：" + string.Join("；", blocked);
            if (blocked.Count > 0)
                relation.RiskReasons.Add("组内有受保护进程，无法用「先挂起再终止」的方式关闭");
        }

        return relations
            .OrderByDescending(r => r.Processes.Count)
            .ThenBy(r => r.DisplayName, StringComparer.CurrentCulture)
            .ToList();
    }

    private static string MakeGroupId(string directory, IEnumerable<int> pids)
    {
        var seed = directory + "|" + string.Join(",", pids.OrderBy(p => p));
        return "grp-" + ShortHash(seed);
    }

    private static string ShortHash(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    private static string Shorten(string name)
    {
        var trimmed = name.Replace(@"\Sessions\", @"\").TrimStart('\\');
        return trimmed.Length > 70 ? trimmed[..70] + "…" : trimmed;
    }
}
