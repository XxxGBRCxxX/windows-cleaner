using WindowsCleaner.Core.Ipc;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;
using Xunit;

namespace WindowsCleaner.Tests;

/// <summary>命令行解析、路径分类、白名单、管道帧格式、JSON 原子写。全是纯逻辑。</summary>
public class CoreLogicTests
{
    [Fact]
    public void 引号包裹的路径能正确拆出可执行文件()
    {
        var (exe, args) = CmdLine.Split("\"C:\\Program Files\\Bad App\\bad.exe\" /silent /min");
        Assert.Equal(@"C:\Program Files\Bad App\bad.exe", exe);
        Assert.Equal("/silent /min", args);
    }

    [Fact]
    public void 不带引号但含空格的路径按最长存在前缀拆()
    {
        // 真造一个「路径里有空格」的文件，避免依赖本机已有的目录结构。
        var dir = Path.Combine(AppContext.BaseDirectory, "拆路径 测试");
        Directory.CreateDirectory(dir);
        var exePath = Path.Combine(dir, "bad app.exe");
        File.WriteAllText(exePath, "placeholder");
        try
        {
            var (exe, args) = CmdLine.Split(exePath + " --flag value");
            Assert.Equal(exePath, exe, ignoreCase: true);
            Assert.Equal("--flag value", args);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception)
            {
                // 清理失败不影响断言结果。
            }
        }
    }

    [Fact]
    public void 环境变量会被展开()
    {
        var raw = "%SystemRoot%\\System32\\notepad.exe";
        var normalized = CmdLine.Normalize(raw);
        Assert.NotNull(normalized);
        Assert.Contains("notepad.exe", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("%SystemRoot%", normalized);
    }

    [Theory]
    [InlineData("powershell.exe -NoProfile -enc SQBFAFgA", true)]
    [InlineData("powershell -EncodedCommand SQBFAFgA", true)]
    [InlineData("powershell -NoProfile -c [System.Text.Encoding]::FromBase64String($x)", true)]
    [InlineData("cmd /c echo hello", false)]
    [InlineData("", false)]
    public void 编码命令特征识别(string args, bool expected)
    {
        Assert.Equal(expected, CmdLine.LooksEncoded(args));
    }

    [Fact]
    public void 包装层会被逐层剥到真正的可执行文件()
    {
        var resolved = CmdLine.DeepResolveExe("cmd.exe /c \"C:\\Windows\\System32\\notepad.exe\"");
        Assert.NotNull(resolved);
        Assert.Contains("notepad.exe", resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(@"C:\Users\a\AppData\Roaming\X\a.exe", PathFamily.AppData)]
    [InlineData(@"C:\Users\a\AppData\Local\Temp\a.exe", PathFamily.UserTemp)]
    [InlineData(@"C:\ProgramData\X\a.exe", PathFamily.ProgramData)]
    [InlineData(@"C:\Program Files\X\a.exe", PathFamily.ProgramFiles)]
    public void 路径分类(string path, PathFamily expected)
    {
        Assert.Equal(expected, PathRisk.Family(path));
    }

    [Fact]
    public void 系统目录被识别为System()
    {
        Assert.Equal(PathFamily.System, PathRisk.Family(Path.Combine(PathRisk.System32, "notepad.exe")));
    }

    [Fact]
    public void 用户可写目录判定()
    {
        Assert.True(PathRisk.IsUserWritable(PathFamily.AppData));
        Assert.True(PathRisk.IsUserWritable(PathFamily.WindowsTemp));
        Assert.False(PathRisk.IsUserWritable(PathFamily.System));
        Assert.False(PathRisk.IsUserWritable(PathFamily.ProgramFiles));
    }

    [Fact]
    public void 服务二进制出现在用户可写目录时算可疑()
    {
        Assert.True(PathRisk.IsSuspiciousServicePath(@"C:\Users\a\AppData\Roaming\X\svc.exe"));
        Assert.False(PathRisk.IsSuspiciousServicePath(Path.Combine(PathRisk.System32, "svc.exe")));
    }

    [Theory]
    [InlineData("RpcSs", true)]
    [InlineData("WinDefend", true)]
    [InlineData("Tcpip", true)]
    [InlineData("SomeRandomMalware", false)]
    [InlineData("", false)]
    public void 系统关键服务白名单(string name, bool expected) =>
        Assert.Equal(expected, CriticalWhiteList.IsCriticalService(name));

    [Theory]
    [InlineData(@"C:\Windows", true)]
    [InlineData(@"C:\Windows\System32\evil\tool.exe", true)]
    [InlineData(@"C:\Program Files\WindowsApps\x", true)]
    [InlineData(@"C:\", true)]
    [InlineData(@"D:\", true)]
    [InlineData(@"C:\Users\a\AppData\Roaming\BadApp", false)]
    [InlineData(@"C:\Users\a", true)]
    [InlineData("", true)]
    public void 受保护目录判定(string path, bool expected) =>
        Assert.Equal(expected, CriticalWhiteList.IsProtectedDirectory(path));

    [Fact]
    public void Microsoft任务路径识别()
    {
        Assert.True(CriticalWhiteList.IsMicrosoftTaskPath(@"\Microsoft\Windows\Defrag\ScheduledDefrag"));
        Assert.False(CriticalWhiteList.IsMicrosoftTaskPath(@"\NahimicTask32"));
    }

    [Fact]
    public void 关键进程识别()
    {
        Assert.True(CriticalWhiteList.IsCriticalProcess("lsass.exe"));
        Assert.True(CriticalWhiteList.IsCriticalProcess("Explorer.exe"));
        Assert.False(CriticalWhiteList.IsCriticalProcess("notepad.exe"));
    }

    [Fact]
    public void 微软签名判定不把空签名当微软()
    {
        Assert.False(CriticalWhiteList.IsMicrosoftSigner(null));
        Assert.False(CriticalWhiteList.IsMicrosoftSigner(new SignatureInfo { Status = SignatureStatus.Unsigned }));
        Assert.True(CriticalWhiteList.IsMicrosoftSigner(new SignatureInfo
        {
            Status = SignatureStatus.ValidEmbedded,
            SignerCommonName = "Microsoft Windows",
        }));
    }

    [Fact]
    public async Task 管道帧往返并校验HMAC()
    {
        var key = PipeFrame.DeriveKey("WindowsCleaner.Test.Pipe");
        var payload = System.Text.Encoding.UTF8.GetBytes("{\"hello\":\"世界\"}");

        using var ms = new MemoryStream();
        await PipeFrame.WriteAsync(ms, payload, key, CancellationToken.None);
        ms.Position = 0;

        var read = await PipeFrame.ReadAsync(ms, key, CancellationToken.None);
        Assert.NotNull(read);
        Assert.Equal(payload, read);
    }

    [Fact]
    public async Task 篡改帧体会被拒绝()
    {
        var key = PipeFrame.DeriveKey("WindowsCleaner.Test.Pipe2");
        var payload = System.Text.Encoding.UTF8.GetBytes("original-payload");

        using var ms = new MemoryStream();
        await PipeFrame.WriteAsync(ms, payload, key, CancellationToken.None);
        var bytes = ms.ToArray();
        bytes[^1] ^= 0xFF; // 改最后一个字节

        using var tampered = new MemoryStream(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => PipeFrame.ReadAsync(tampered, key, CancellationToken.None));
    }

    [Fact]
    public async Task 用错密钥会被拒绝()
    {
        using var ms = new MemoryStream();
        await PipeFrame.WriteAsync(ms, "x"u8.ToArray(), PipeFrame.DeriveKey("pipe-a"), CancellationToken.None);
        ms.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => PipeFrame.ReadAsync(ms, PipeFrame.DeriveKey("pipe-b"), CancellationToken.None));
    }

    [Fact]
    public void JSON原子写能读回()
    {
        // 写在程序目录下：本机环境的 %TEMP% 对派生进程是只读的，写那里会误报失败。
        var path = Path.Combine(AppContext.BaseDirectory, "json-atomic-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var item = new TraceItem { DisplayName = "测试项", Risk = RiskLevel.High, Category = TraceCategory.Service };
            JsonUtil.WriteAtomic(path, item);
            var back = JsonUtil.ReadFile<TraceItem>(path);
            Assert.NotNull(back);
            Assert.Equal("测试项", back!.DisplayName);
            Assert.Equal(RiskLevel.High, back.Risk);
            Assert.Equal(TraceCategory.Service, back.Category);
            Assert.False(File.Exists(path + ".tmp-" + Environment.ProcessId), "临时文件必须被改名走，不能残留");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void 枚举按字符串序列化方便人读()
    {
        var json = JsonUtil.Serialize(new TraceItem { Risk = RiskLevel.Medium, Category = TraceCategory.RunKey });
        Assert.Contains("\"Medium\"", json);
        Assert.Contains("\"RunKey\"", json);
    }

    [Fact]
    public void 管道名稳定且带用户标识()
    {
        var name = PipeNames.WorkerPipe;
        Assert.StartsWith("WindowsCleaner.Worker.v1.", name);
        Assert.Equal(name, PipeNames.WorkerPipe);
        Assert.Equal(8 * 2, PipeNames.UserTag.Length);
    }

    [Fact]
    public void 时间戳文件名不含非法字符() =>
        Assert.DoesNotContain(":", AppPaths.Stamp());
}
