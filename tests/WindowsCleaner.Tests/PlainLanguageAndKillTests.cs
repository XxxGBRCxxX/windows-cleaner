using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using Xunit;

namespace WindowsCleaner.Tests;

/// <summary>通俗语言、常用进程标注、强制结束准入。全是纯逻辑，必须钉死。</summary>
public class PlainLanguageAndKillTests
{
    // ── 通俗语言
    [Fact]
    public void 通俗语言默认开启()
    {
        Assert.True(PlainLanguage.Enabled);
    }

    [Fact]
    public void 技术词会被换成通俗说法()
    {
        PlainLanguage.Enabled = true;
        try
        {
            var text = PlainLanguage.ToPlain("WMI 订阅带命令行消费者；TaskCache 的 SD 值缺失");
            Assert.DoesNotContain("WMI", text);
            Assert.DoesNotContain("TaskCache", text);
            Assert.DoesNotContain("SD 值", text);
            Assert.Contains("自动触发", text);
            Assert.Contains("登记表", text);
        }
        finally
        {
            PlainLanguage.Enabled = true;
        }
    }

    [Fact]
    public void 关掉通俗语言后原样返回()
    {
        PlainLanguage.Enabled = false;
        try
        {
            const string raw = "TaskCache 的 SD 值缺失";
            Assert.Equal(raw, PlainLanguage.ToPlain(raw));
            Assert.Equal("计划任务", PlainLanguage.Category(TraceCategory.ScheduledTask));
        }
        finally
        {
            PlainLanguage.Enabled = true;
        }
    }

    [Fact]
    public void 长术语优先替换避免被短词吃掉()
    {
        var text = PlainLanguage.ToPlain("WMI 订阅");
        Assert.Contains("自动触发脚本", text);
        Assert.DoesNotContain("自动触发机制 订阅", text);
    }

    [Fact]
    public void 类别与签名的通俗说法不为空()
    {
        foreach (var category in Enum.GetValues<TraceCategory>())
        {
            Assert.False(string.IsNullOrWhiteSpace(PlainLanguage.Category(category)), category.ToString());
        }
        foreach (var status in Enum.GetValues<SignatureStatus>())
        {
            Assert.False(string.IsNullOrWhiteSpace(PlainLanguage.Signature(status)), status.ToString());
        }
    }

    [Fact]
    public void 术语对照表有内容且没有重复()
    {
        var glossary = PlainLanguage.Glossary();
        Assert.True(glossary.Count >= 20, "对照表太少：" + glossary.Count);
        Assert.Equal(glossary.Count, glossary.Select(g => g.Tech).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    // ── 常用进程标注
    [Theory]
    [InlineData("steam.exe", "Steam")]
    [InlineData("SteamWebHelper.exe", "Steam")]
    [InlineData("QQ.exe", "QQ")]
    [InlineData("WeChat.exe", "微信")]
    [InlineData("cloudmusic.exe", "网易云音乐")]
    [InlineData("WeGame.exe", "WeGame")]
    [InlineData("explorer.exe", "文件浏览器")]
    [InlineData("PCL.exe", "我的世界启动器")]
    [InlineData("javaw.exe", "Java")]
    [InlineData("svchost.exe", "系统")]
    [InlineData(@"C:\Apps\Steam\steam.exe", "Steam")]
    public void 常用进程能认出来(string exe, string expected)
    {
        var known = KnownProcesses.Describe(exe);
        Assert.True(known.IsKnown, exe + " 没认出来");
        var text = known.FriendlyName + known.Badge + known.Note;
        Assert.Contains(expected, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void 认不出来的进程不瞎猜()
    {
        var known = KnownProcesses.Describe("totally-unknown-thing.exe");
        Assert.False(known.IsKnown);
        Assert.Equal(ProcessKind.Unknown, known.Kind);
        Assert.Equal("", known.Badge);
    }

    [Fact]
    public void 本工具自己的进程被标注出来()
    {
        Assert.True(KnownProcesses.IsThisTool("WindowsCleaner.exe"));
        Assert.True(KnownProcesses.IsThisTool("WindowsCleaner.exe"));   // 单文件形态
        Assert.False(KnownProcesses.IsThisTool("notepad.exe"));
    }

    [Fact]
    public void 常用进程表按类别分组且每组有内容()
    {
        var groups = KnownProcesses.ByCategory();
        Assert.True(groups.Count >= 8);
        Assert.All(groups, g => Assert.NotEmpty(g.Items));
    }

    // ── 强制结束的准入
    [Fact]
    public void 系统内核进程直接拒绝()
    {
        var decision = ForceKillPolicy.Evaluate(4, "System", null);
        Assert.False(decision.Allowed);
        Assert.Contains("内核", decision.Reason);
    }

    [Fact]
    public void 关键系统进程拒绝()
    {
        var decision = ForceKillPolicy.Evaluate(1234, "lsass.exe", @"C:\Windows\System32\lsass.exe");
        Assert.False(decision.Allowed);
    }

    [Fact]
    public void 系统文件夹里的程序拒绝()
    {
        var decision = ForceKillPolicy.Evaluate(4321, "somehost.exe", @"C:\Windows\System32\somehost.exe");
        Assert.False(decision.Allowed);
        Assert.True(decision.IsSystemFolder);
        Assert.Contains("系统文件夹", decision.Reason);
    }

    [Fact]
    public void 安全软件拒绝并说明理由()
    {
        var decision = ForceKillPolicy.Evaluate(2222, "360tray.exe", @"C:\Program Files (x86)\360\360Safe\safemon\360tray.exe");
        Assert.False(decision.Allowed);
        Assert.Contains("安全软件", decision.Reason);
    }

    [Fact]
    public void 本工具自己的进程允许但带警告()
    {
        var decision = ForceKillPolicy.Evaluate(3333, "WindowsCleanerWorker.exe",
            @"C:\Users\a\AppData\Local\WindowsCleaner\bin\WindowsCleanerWorker.exe");
        Assert.True(decision.Allowed);
        Assert.True(decision.IsThisTool);
        Assert.NotNull(decision.Warning);
        Assert.Contains("本工具", decision.Warning);
    }

    [Fact]
    public void 普通用户程序允许结束()
    {
        var decision = ForceKillPolicy.Evaluate(4444, "steam.exe", @"C:\Program Files (x86)\Steam\steam.exe");
        Assert.True(decision.Allowed);
        Assert.Null(decision.Warning);
        Assert.Equal("Steam", decision.Known.FriendlyName.Contains("Steam") ? "Steam" : decision.Known.FriendlyName);
    }

    [Fact]
    public void 读不到路径时允许但提醒用户自己确认()
    {
        var decision = ForceKillPolicy.Evaluate(5555, "mystery.exe", null);
        Assert.True(decision.Allowed);
        Assert.NotNull(decision.Warning);
        Assert.Contains("判断不了", decision.Warning);
    }
}
