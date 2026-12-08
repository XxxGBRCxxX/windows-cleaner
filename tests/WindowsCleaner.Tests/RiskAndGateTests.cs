using WindowsCleaner.Core.Elevation;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Worker.Analyze;
using WindowsCleaner.Worker.Reset;
using WindowsCleaner.Worker.State;
using Xunit;

namespace WindowsCleaner.Tests;

/// <summary>风险判定、复活相关性、受控重置闸门、提权请求校验。</summary>
public class RiskAndGateTests
{
    private static RiskInput Input(TraceCategory category, string? path, SignatureStatus sig = SignatureStatus.Unsigned) =>
        new()
        {
            Category = category,
            Path = path,
            Signature = new SignatureInfo { Status = sig, SignerCommonName = sig is SignatureStatus.ValidEmbedded or SignatureStatus.ValidCatalog ? "Microsoft Windows" : "" },
        };

    [Fact]
    public void 未签名的AppData启动项是High()
    {
        var (level, reasons) = RiskEngine.Evaluate(Input(TraceCategory.RunKey, @"C:\Users\a\AppData\Roaming\X\a.exe"));
        Assert.Equal(RiskLevel.High, level);
        Assert.Contains(reasons, r => r.Contains("AppData"));
        Assert.Contains(reasons, r => r.Contains("没有数字签名"));
    }

    [Fact]
    public void 系统目录加微软签名最多只报Low()
    {
        var input = Input(TraceCategory.Service, System.IO.Path.Combine(PathRisk.System32, "svchost.exe"), SignatureStatus.ValidCatalog);
        var (level, reasons) = RiskEngine.Evaluate(input);
        Assert.True(level <= RiskLevel.Low, "实际是 " + level);
        Assert.Contains(reasons, r => r.Contains("签名者为 Microsoft") || r.Contains("系统目录"));
    }

    [Fact]
    public void 隐藏的非微软任务是High()
    {
        var input = Input(TraceCategory.ScheduledTask, @"C:\Program Files\X\a.exe", SignatureStatus.ValidEmbedded);
        input.TaskHidden = true;
        input.TaskPath = @"\BadTask\";
        var (level, reasons) = RiskEngine.Evaluate(input);
        Assert.Equal(RiskLevel.High, level);
        Assert.Contains(reasons, r => r.Contains("隐藏"));
    }

    [Fact]
    public void Microsoft路径下的隐藏任务不因隐藏而判High()
    {
        var input = Input(TraceCategory.ScheduledTask, System.IO.Path.Combine(PathRisk.System32, "defrag.exe"), SignatureStatus.ValidCatalog);
        input.TaskHidden = true;
        input.TaskPath = @"\Microsoft\Windows\Defrag\";
        var (level, _) = RiskEngine.Evaluate(input);
        Assert.True(level <= RiskLevel.Low, "实际是 " + level);
    }

    [Fact]
    public void TaskCache异常直接判High()
    {
        var input = Input(TraceCategory.ScheduledTask, @"C:\Program Files\X\a.exe", SignatureStatus.ValidEmbedded);
        input.TaskCacheAnomaly = true;
        input.TaskCacheDetail = "SD 缺失";
        var (level, reasons) = RiskEngine.Evaluate(input);
        Assert.Equal(RiskLevel.High, level);
        Assert.Contains(reasons, r => r.Contains("TaskCache"));
    }

    [Fact]
    public void 未知厂商的WMI命令行消费者是High()
    {
        var input = Input(TraceCategory.WmiSubscription, @"C:\Users\a\AppData\Roaming\X\a.exe");
        input.WmiConsumer = true;
        var (level, _) = RiskEngine.Evaluate(input);
        Assert.Equal(RiskLevel.High, level);
    }

    [Fact]
    public void 已知端点安全产品的WMI订阅只报告()
    {
        var input = Input(TraceCategory.WmiSubscription, null, SignatureStatus.ValidEmbedded);
        input.WmiConsumer = true;
        input.CommandLine = @"C:\Program Files\Microsoft Defender\MsMpEng.exe -wmi";
        var (level, reasons) = RiskEngine.Evaluate(input);
        Assert.True(level < RiskLevel.High);
        Assert.Contains(reasons, r => r.Contains("已知端点安全产品"));
    }

    [Fact]
    public void 服务二进制在ProgramData是High()
    {
        var input = Input(TraceCategory.Service, @"C:\ProgramData\Lenovo\svc.exe", SignatureStatus.ValidEmbedded);
        input.Signature = new SignatureInfo { Status = SignatureStatus.ValidEmbedded, SignerCommonName = "Lenovo" };
        var (level, reasons) = RiskEngine.Evaluate(input);
        Assert.Equal(RiskLevel.High, level);
        Assert.Contains(reasons, r => r.Contains("不在 System32"));
    }

    [Fact]
    public void 孤儿服务带残留理由()
    {
        var input = Input(TraceCategory.Service, null, SignatureStatus.Unknown);
        input.ServiceBinaryMissing = true;
        var (level, reasons) = RiskEngine.Evaluate(input);
        Assert.True(level >= RiskLevel.Low);
        Assert.Contains(reasons, r => r.Contains("孤儿服务"));
    }

    [Fact]
    public void 互拉关系直接判High()
    {
        var input = Input(TraceCategory.MutualWatchdog, null, SignatureStatus.Unknown);
        input.WatchdogMember = true;
        var (level, reasons) = RiskEngine.Evaluate(input);
        Assert.Equal(RiskLevel.High, level);
        Assert.Contains(reasons, r => r.Contains("互拉"));
    }

    [Fact]
    public void 编码命令行会加分()
    {
        var a = Input(TraceCategory.RunKey, @"C:\Program Files\X\a.exe", SignatureStatus.ValidEmbedded);
        var b = Input(TraceCategory.RunKey, @"C:\Program Files\X\a.exe", SignatureStatus.ValidEmbedded);
        b.CommandLine = "powershell -enc SQBFAFgA";
        var (levelA, _) = RiskEngine.Evaluate(a);
        var (levelB, reasonsB) = RiskEngine.Evaluate(b);
        Assert.True(levelB >= levelA);
        Assert.Contains(reasonsB, r => r.Contains("编码"));
    }

    [Fact]
    public void 已安装程序类不会因为卸载器在AppData就满屏High()
    {
        var input = Input(TraceCategory.UninstallEntry, @"C:\Users\a\AppData\Local\Programs\X\uninstall.exe");
        var (level, _) = RiskEngine.Evaluate(input);
        Assert.True(level <= RiskLevel.Low, "实际是 " + level);
    }

    [Fact]
    public void 签名者与公司名不符会被点名()
    {
        var sig = new SignatureInfo { Status = SignatureStatus.ValidEmbedded, SignerCommonName = "Some Random Signer Ltd" };
        var input = new RiskInput
        {
            Category = TraceCategory.RunKey,
            Path = @"C:\Program Files\X\a.exe",
            Signature = sig,
            Publisher = "腾讯科技",
        };
        var (_, reasons) = RiskEngine.Evaluate(input);
        Assert.Contains(reasons, r => r.Contains("明显不符"));
    }

    [Fact]
    public void 复活相关性只在五秒内且同名时才成立()
    {
        var baseTime = DateTimeOffset.Now;
        var events = new List<ProcessEvent>
        {
            new(baseTime, "stop", 100, 0, "watchdog.exe", @"C:\X\watchdog.exe"),
            new(baseTime.AddMilliseconds(1200), "start", 200, 50, "watchdog.exe", @"C:\X\watchdog.exe"),
        };

        var hints = DynamicObserver.DetectRevivals(events);
        Assert.Single(hints);
        Assert.Equal(1200, hints[0].IntervalMs);

        var tooLate = new List<ProcessEvent>
        {
            new(baseTime, "stop", 100, 0, "watchdog.exe", null),
            new(baseTime.AddSeconds(9), "start", 200, 50, "watchdog.exe", null),
        };
        Assert.Empty(DynamicObserver.DetectRevivals(tooLate));

        var otherName = new List<ProcessEvent>
        {
            new(baseTime, "stop", 100, 0, "a.exe", null),
            new(baseTime.AddMilliseconds(500), "start", 200, 50, "b.exe", null),
        };
        Assert.Empty(DynamicObserver.DetectRevivals(otherName));
    }

    [Fact]
    public void 受控重置三个条件缺一不可()
    {
        var none = ResetGate.Evaluate(new AppState());
        Assert.False(none.IsUnlocked);
        Assert.Equal(4, none.Blockers.Count);

        var onlyOne = ResetGate.Evaluate(new AppState { DriverResidueSeen = true });
        Assert.False(onlyOne.IsUnlocked);
        Assert.Equal(3, onlyOne.Blockers.Count);

        var all = ResetGate.Evaluate(new AppState
        {
            DriverResidueSeen = true,
            CleanupAttempted = true,
            ResidueAfterReboot = true,
            RevivalReportViewed = true,
        });
        Assert.True(all.IsUnlocked);
        Assert.Empty(all.Blockers);
        Assert.Equal(4, all.Satisfied.Count);
    }

    [Fact]
    public void 上次扫描已经没有驱动残留时不能只凭历史标记解锁()
    {
        var state = new AppState
        {
            DriverResidueSeen = true,
            CleanupAttempted = true,
            ResidueAfterReboot = true,
            RevivalReportViewed = true,
        };
        var emptyReport = new ScanReport();
        var readiness = ResetGate.Evaluate(state, emptyReport);
        Assert.False(readiness.IsUnlocked);
        Assert.Contains(readiness.Blockers, b => b.Title.Contains("没有再发现驱动级残留"));
    }

    [Fact]
    public void 驱动残留判定覆盖孤儿与异常路径()
    {
        var orphan = new TraceItem
        {
            Category = TraceCategory.Driver,
            Evidence = { ["二进制文件"] = "不存在（孤儿服务）" },
        };
        Assert.True(ResetGate.IsDriverResidue(orphan));

        var normal = new TraceItem { Category = TraceCategory.Service };
        Assert.False(ResetGate.IsDriverResidue(normal));

        var suspicious = new TraceItem
        {
            Category = TraceCategory.Driver,
            RiskReasons = { "服务二进制不在 System32 / SysWOW64（用户 AppData 目录）" },
        };
        Assert.True(ResetGate.IsDriverResidue(suspicious));
    }

    [Fact]
    public void 提权请求必须带合法口令()
    {
        var request = new ElevatorRequest { Op = ElevatorOps.ServiceDelete, Token = "not-a-token" };
        request.Args["name"] = "SomeSvc";
        var (ok, reason) = ElevatorGuard.Validate(request, elevated: true);
        Assert.False(ok);
        Assert.Contains("口令", reason);
    }

    [Fact]
    public void 提权器不是管理员时拒绝破坏性操作()
    {
        var request = new ElevatorRequest
        {
            Op = ElevatorOps.ServiceDelete,
            Token = Guid.NewGuid().ToString("N"),
        };
        request.Args["name"] = "SomeSvc";
        var (ok, reason) = ElevatorGuard.Validate(request, elevated: false);
        Assert.False(ok);
        Assert.Contains("管理员", reason);
    }

    [Fact]
    public void 白名单服务即使提权也拒绝()
    {
        var request = new ElevatorRequest
        {
            Op = ElevatorOps.ServiceStop,
            Token = Guid.NewGuid().ToString("N"),
        };
        request.Args["name"] = "RpcSs";
        var (ok, reason) = ElevatorGuard.Validate(request, elevated: true);
        Assert.False(ok);
        Assert.Contains("白名单", reason);
    }

    [Fact]
    public void 微软系统任务不允许删除()
    {
        var request = new ElevatorRequest
        {
            Op = ElevatorOps.TaskDelete,
            Token = Guid.NewGuid().ToString("N"),
        };
        request.Args["task"] = @"\Microsoft\Windows\Defrag\ScheduledDefrag";
        var (ok, _) = ElevatorGuard.Validate(request, elevated: true);
        Assert.False(ok);
    }

    [Fact]
    public void 不允许给系统目录改名()
    {
        var request = new ElevatorRequest
        {
            Op = ElevatorOps.DirRename,
            Token = Guid.NewGuid().ToString("N"),
        };
        request.Args["path"] = @"C:\Windows\System32";
        var (ok, reason) = ElevatorGuard.Validate(request, elevated: true);
        Assert.False(ok);
        Assert.Contains("受保护", reason);
    }

    [Fact]
    public void 只允许导出指定注册表键()
    {
        var good = new ElevatorRequest
        {
            Op = ElevatorOps.RegExport,
            Token = Guid.NewGuid().ToString("N"),
        };
        good.Args["key"] = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\SomeSvc";
        Assert.True(ElevatorGuard.Validate(good, elevated: true).Ok);

        var bad = new ElevatorRequest
        {
            Op = ElevatorOps.RegExport,
            Token = Guid.NewGuid().ToString("N"),
        };
        bad.Args["key"] = @"HKEY_LOCAL_MACHINE\SAM";
        Assert.False(ElevatorGuard.Validate(bad, elevated: true).Ok);

        var parent = new ElevatorRequest
        {
            Op = ElevatorOps.RegExport,
            Token = Guid.NewGuid().ToString("N"),
        };
        parent.Args["key"] = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services";
        Assert.False(ElevatorGuard.Validate(parent, elevated: true).Ok);
    }

    [Fact]
    public void 不认识的操作一律拒绝()
    {
        var request = new ElevatorRequest { Op = "format.disk", Token = Guid.NewGuid().ToString("N") };
        Assert.False(ElevatorGuard.Validate(request, elevated: true).Ok);
    }

    [Fact]
    public void 备份清单不漏掉微信和标准文件夹()
    {
        var checklist = BackupChecklistBuilder.Build(null, maxPerRoot: 3);
        Assert.Contains(checklist.Items, i => i.Category.Contains("微信"));
        Assert.Contains(checklist.Items, i => i.Category == "标准文件夹");
        // 工具绝不复制文件：清单里的项都要标成「需要用户自己动手」。
        Assert.All(checklist.Items, item => Assert.True(item.NeedsUserAction));
        Assert.Contains("不会自动复制", checklist.ToMarkdown());
    }
}
