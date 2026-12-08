using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace WindowsCleaner.UI.Services;

/// <summary>
/// 图标来源。两套：蓝盾（标准用户）/ 金盾（已提权）。
/// 全部从内嵌资源读，不依赖磁盘上有没有 ico 文件。
/// </summary>
public static class IconAssets
{
    public const string NormalPath = "Assets/WindowsCleaner.ico";
    public const string ElevatedPath = "Assets/WindowsCleaner-Elevated.ico";

    private static string PathFor(bool elevated) => elevated ? ElevatedPath : NormalPath;

    /// <summary>窗口图标（标题栏 + 任务栏）。WPF 支持直接从 ico 解码，取最大那一帧。</summary>
    public static ImageSource LoadImage(bool elevated)
    {
        try
        {
            var uri = new Uri("pack://application:,,,/" + PathFor(elevated), UriKind.Absolute);
            var decoder = BitmapDecoder.Create(uri, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            return decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
        }
        catch (Exception)
        {
            // 资源读不到就退回系统盾牌图标，不能让窗口起不来。
            return System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                System.Drawing.SystemIcons.Shield.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }
    }

    /// <summary>托盘图标：按系统托盘所需尺寸取一帧（不是把大图缩小）。</summary>
    public static System.Drawing.Icon? LoadTrayIcon(bool elevated, int size = 16)
    {
        try
        {
            var stream = Application.GetResourceStream(new Uri(PathFor(elevated), UriKind.Relative));
            if (stream is null) return null;
            using var raw = stream.Stream;
            using var baseIcon = new System.Drawing.Icon(raw);
            // 显式指定尺寸：Windows 会在托盘里按 DPI 再缩一次，先取对的一帧更清晰。
            return new System.Drawing.Icon(baseIcon, size, size);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>把图标写到临时文件（发通知、做快捷方式、测试用）。</summary>
    public static string? ExtractToFile(bool elevated, string path)
    {
        try
        {
            var stream = Application.GetResourceStream(new Uri(PathFor(elevated), UriKind.Relative));
            if (stream is null) return null;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            using var file = File.Create(path);
            stream.Stream.CopyTo(file);
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
