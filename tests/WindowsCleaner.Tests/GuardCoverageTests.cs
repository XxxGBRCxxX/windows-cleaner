using WindowsCleaner.Core.Elevation;
using Xunit;

namespace WindowsCleaner.Tests;

/// <summary>
/// 提权闸门的覆盖测试。
/// 背景：`task.disable` / `task.enable` / `task.changeAction` 三个操作在 ElevatorOps 里登记了、
/// 实现也写好了，但 Guard 的 switch 漏了三个 case，于是界面上三个按钮每次都报「不支持的操作」。
/// 这条穷举测试就是为了以后再加操作时不会再漏。
/// </summary>
public class GuardCoverageTests
{
    private static ElevatorRequest Req(string op, params (string key, string value)[] args)
    {
        var request = new ElevatorRequest
        {
            RequestId = "test-" + op,
            Op = op,
            Token = new string('a', 32),
        };
        foreach (var (key, value) in args) request.Args[key] = value;
        return request;
    }

    /// <summary>每个登记过的操作都给一组「最小合法参数」，Guard 必须放行。</summary>
    private static readonly Dictionary<string, ElevatorRequest> Samples = new()
    {
        [ElevatorOps.RegExport] = Req(ElevatorOps.RegExport,
            ("key", @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Run")),
        [ElevatorOps.RegDeleteValue] = Req(ElevatorOps.RegDeleteValue,
            ("key", @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Run"), ("value", "TestValue")),
        [ElevatorOps.ServiceStop] = Req(ElevatorOps.ServiceStop, ("name", "WindowsCleanerTestService")),
        [ElevatorOps.ServiceDelete] = Req(ElevatorOps.ServiceDelete, ("name", "WindowsCleanerTestService")),
        [ElevatorOps.DriverDelete] = Req(ElevatorOps.DriverDelete, ("inf", "oem999.inf")),
        [ElevatorOps.TaskExport] = Req(ElevatorOps.TaskExport, ("task", @"\WindowsCleanerTest\Probe")),
        [ElevatorOps.TaskDelete] = Req(ElevatorOps.TaskDelete, ("task", @"\WindowsCleanerTest\Probe")),
        [ElevatorOps.TaskDisable] = Req(ElevatorOps.TaskDisable, ("task", @"\WindowsCleanerTest\Probe")),
        [ElevatorOps.TaskEnable] = Req(ElevatorOps.TaskEnable, ("task", @"\WindowsCleanerTest\Probe")),
        [ElevatorOps.TaskChangeAction] = Req(ElevatorOps.TaskChangeAction,
            ("task", @"\WindowsCleanerTest\Probe"), ("action", @"C:\Windows\System32\notepad.exe")),
        [ElevatorOps.WmiDelete] = Req(ElevatorOps.WmiDelete,
            ("filter", "WindowsCleanerTestFilter"), ("consumer", "WindowsCleanerTestConsumer"),
            ("consumerClass", "CommandLineEventConsumer")),
        [ElevatorOps.DirRename] = Req(ElevatorOps.DirRename, ("path", @"C:\Users\Public\WindowsCleanerTestFolder")),
        [ElevatorOps.DirMove] = Req(ElevatorOps.DirMove, ("path", @"C:\Users\Public\WindowsCleanerTestFolder")),
        [ElevatorOps.TaskCacheScan] = Req(ElevatorOps.TaskCacheScan),
    };

    [Fact]
    public void 每个登记的操作都必须在Guard里有分支且最小请求被放行()
    {
        foreach (var op in ElevatorOps.All)
        {
            Assert.True(Samples.ContainsKey(op), "测试缺少 " + op + " 的样本请求（新增操作时记得补）");

            var (ok, reason) = ElevatorGuard.Validate(Samples[op], elevated: true);
            Assert.True(ok, op + " 被安全校验拦下：" + reason);
        }
    }

    [Fact]
    public void 空口令与未知操作被拒绝()
    {
        var noToken = Req(ElevatorOps.TaskExport, ("task", @"\X\Y"));
        noToken.Token = "";
        Assert.False(ElevatorGuard.Validate(noToken, true).Ok);

        Assert.False(ElevatorGuard.Validate(Req("task.unknown", ("task", @"\X\Y")), true).Ok);
    }

    [Fact]
    public void 任务类操作一律拒绝Microsoft路径()
    {
        foreach (var op in new[]
                 {
                     ElevatorOps.TaskDelete, ElevatorOps.TaskDisable,
                     ElevatorOps.TaskEnable, ElevatorOps.TaskChangeAction,
                 })
        {
            var args = new List<(string, string)> { ("task", @"\Microsoft\Windows\Defrag\ScheduledDefrag") };
            if (op == ElevatorOps.TaskChangeAction) args.Add(("action", @"C:\Windows\System32\notepad.exe"));

            var (ok, _) = ElevatorGuard.Validate(Req(op, args.ToArray()), true);
            Assert.False(ok, op + " 不应该允许改 \\Microsoft\\ 下的任务");
        }
    }

    [Fact]
    public void 任务启动命令里的命令连接符与换行被拒绝()
    {
        foreach (var bad in new[] { @"a.exe & calc.exe", @"a.exe | calc.exe", "a.exe\r\nb.exe", "\"quoted.exe\"" })
        {
            var (ok, _) = ElevatorGuard.Validate(
                Req(ElevatorOps.TaskChangeAction, ("task", @"\X\Y"), ("action", bad)), true);
            Assert.False(ok, "应该拒绝：" + bad);
        }
    }

    [Fact]
    public void 非管理员令牌下破坏性操作被拒绝而只读操作放行()
    {
        Assert.False(ElevatorGuard.Validate(Samples[ElevatorOps.TaskDelete], elevated: false).Ok);
        Assert.False(ElevatorGuard.Validate(Samples[ElevatorOps.ServiceDelete], elevated: false).Ok);
        Assert.True(ElevatorGuard.Validate(Samples[ElevatorOps.TaskExport], elevated: false).Ok);
        Assert.True(ElevatorGuard.Validate(Samples[ElevatorOps.RegExport], elevated: false).Ok);
    }
}
