using WindowsCleaner.Core.Elevation;
using Xunit;

namespace WindowsCleaner.Tests;

/// <summary>提权判定 + 图标文件结构。两件事都不碰系统，适合钉死。</summary>
public class ElevationAndIconTests
{
    [Fact]
    public void 标准用户下建议整体提权重启()
    {
        var plan = ElevationDecider.Decide(uiElevated: false, workerElevated: false);
        Assert.Equal(ElevationAction.RelaunchElevated, plan.Action);
        Assert.Contains("管理员", plan.Title);
        Assert.Contains("查不全", plan.Reason);
    }

    [Fact]
    public void 界面提权后台没提权时只重启后台()
    {
        var plan = ElevationDecider.Decide(uiElevated: true, workerElevated: false);
        Assert.Equal(ElevationAction.RestartWorkerOnly, plan.Action);
        Assert.Contains("后台", plan.Reason);
    }

    [Fact]
    public void 都提权后提供切回标准用户()
    {
        var plan = ElevationDecider.Decide(uiElevated: true, workerElevated: true);
        Assert.Equal(ElevationAction.RelaunchStandard, plan.Action);
    }

    [Fact]
    public void 界面标准但后台是管理员时不诱导用户改动()
    {
        var plan = ElevationDecider.Decide(uiElevated: false, workerElevated: true);
        Assert.Equal(ElevationAction.None, plan.Action);
        Assert.Contains("后台", plan.Reason);
    }

    [Theory]
    [InlineData(true, true, "都是管理员")]
    [InlineData(true, false, "后台不是")]
    [InlineData(false, false, "标准用户")]
    public void 状态描述不撒谎(bool ui, bool worker, string expected)
    {
        Assert.Contains(expected, ElevationDecider.DescribeState(ui, worker));
    }

    [Fact]
    public void 两套图标都是合法ICO且含十种尺寸()
    {
        foreach (var name in new[] { "WindowsCleaner.ico", "WindowsCleaner-Elevated.ico" })
        {
            var path = Path.Combine(FindRoot(), "assets", name);
            Assert.True(File.Exists(path), "找不到图标：" + path);

            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.Length > 1024, name + " 太小了，可能是空文件");

            // ICONDIR: reserved(2) type(2) count(2)
            Assert.Equal(0, BitConverter.ToUInt16(bytes, 0));
            Assert.Equal(1, BitConverter.ToUInt16(bytes, 2));
            var count = BitConverter.ToUInt16(bytes, 4);
            Assert.Equal(10, count);

            // 每个条目指向的数据都应该是 PNG（Vista 以后 ICO 允许直接塞 PNG）
            for (var i = 0; i < count; i++)
            {
                var entry = 6 + i * 16;
                var size = BitConverter.ToUInt32(bytes, entry + 8);
                var offset = BitConverter.ToUInt32(bytes, entry + 12);
                Assert.True(offset + size <= bytes.Length, name + " 第 " + i + " 帧越界");
                var isPng = bytes[offset] == 0x89 && bytes[offset + 1] == 0x50 &&
                            bytes[offset + 2] == 0x4E && bytes[offset + 3] == 0x47;
                Assert.True(isPng, name + " 第 " + i + " 帧不是 PNG");
            }
        }
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WindowsCleaner.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }
}
