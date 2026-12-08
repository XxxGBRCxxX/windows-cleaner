using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace WindowsCleaner.IconGen;

/// <summary>
/// 生成 WindowsCleaner 的图标（多尺寸 ICO + 预览图）。
///
/// 图形语言：盾牌 + 放大镜。
///   盾牌 = 这工具的定位（守卫、卸载、熔断）；
///   放大镜 = 溯源（先看清是谁弹的，再决定动什么）。
/// 颜色：蓝盾 = 标准用户；金盾 = 已提权（托盘图标与标题栏用同一套区分）。
///
/// 一次生成十个尺寸（16/20/24/32/40/48/64/96/128/256），
/// 每个尺寸单独绘制而不是缩放大图——16 像素那档如果缩放，放大镜会糊成一坨。
/// </summary>
internal static class Program
{
    private static readonly int[] Sizes = { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };

    private static int Main()
    {
        var root = FindRoot();
        var assets = Path.Combine(root, "assets");
        Directory.CreateDirectory(assets);

        Console.WriteLine("生成图标：");
        WriteIco(Path.Combine(assets, "WindowsCleaner.ico"), elevated: false);
        WriteIco(Path.Combine(assets, "WindowsCleaner-Elevated.ico"), elevated: true);
        WritePreview(Path.Combine(assets, "icon-preview.png"));
        Console.WriteLine("完成。");
        return 0;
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

    // ── 画图
    private static Bitmap Render(int size, bool elevated)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        var s = size / 256f;
        using (var shield = ShieldPath(s))
        {
            var top = elevated ? Color.FromArgb(255, 231, 162, 60) : Color.FromArgb(255, 59, 139, 242);
            var bottom = elevated ? Color.FromArgb(255, 176, 102, 8) : Color.FromArgb(255, 23, 84, 192);
            var rect = new RectangleF(0, 0.05f * size, size, 0.95f * size);
            using (var brush = new LinearGradientBrush(rect, top, bottom, 90f))
            {
                g.FillPath(brush, shield);
            }

            // 24 以上加一圈极淡的白描边：小尺寸下背景是深色任务栏时也不会糊成一块
            if (size >= 24)
            {
                using var edge = new Pen(Color.FromArgb(90, 255, 255, 255), Math.Max(1f, 3f * s));
                g.DrawPath(edge, shield);
            }
        }

        // 放大镜
        var lensCx = 0.455f * size;
        var lensCy = 0.445f * size;
        var lensR = 0.175f * size;
        var stroke = Math.Max(1.4f, 0.075f * size);

        using (var pen = new Pen(Color.White, stroke))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;

            g.DrawEllipse(pen, lensCx - lensR, lensCy - lensR, lensR * 2, lensR * 2);
            g.DrawLine(pen,
                lensCx + lensR * 0.7071f, lensCy + lensR * 0.7071f,
                lensCx + lensR * 1.62f, lensCy + lensR * 1.62f);
        }

        // 已提权：右上角一个白点当“徽章”（和颜色一起构成双重区分，色弱也能分辨）
        if (elevated && size >= 24)
        {
            var dotR = 0.075f * size;
            var dotX = 0.745f * size;
            var dotY = 0.255f * size;
            using var dot = new SolidBrush(Color.White);
            g.FillEllipse(dot, dotX - dotR, dotY - dotR, dotR * 2, dotR * 2);
        }

        return bmp;
    }

    /// <summary>盾牌轮廓：顶部两角微圆，直边下到腰部，再收成一个明显的尖。</summary>
    private static GraphicsPath ShieldPath(float scale)
    {
        var p = new GraphicsPath();
        var w = 256f * scale;
        var h = 256f * scale;
        var x0 = 0.145f * w;
        var x1 = 0.855f * w;
        var top = 0.075f * h;
        var waist = 0.55f * h;   // 腰线：从这里开始收，收得越早尖越明显
        var tip = 0.955f * h;
        var r = 0.055f * w;

        p.AddArc(x0, top, r * 2, r * 2, 180, 90);
        p.AddLine(x0 + r, top, x1 - r, top);
        p.AddArc(x1 - r * 2, top, r * 2, r * 2, 270, 90);
        p.AddLine(x1, top + r, x1, waist);

        // 右下：先向下、再向内，最后收到尖（控制点决定肩部的“收势”）
        p.AddBezier(x1, waist,
            x1, tip - 0.22f * h,
            w * 0.68f, tip,
            w * 0.5f, tip);
        p.AddBezier(w * 0.68f, tip,
            w * 0.32f, tip,
            x0, tip - 0.22f * h,
            x0, waist);
        p.CloseFigure();
        return p;
    }

    // ── 写 ICO（每个尺寸一张 PNG，Vista 以后都支持）
    private static void WriteIco(string path, bool elevated)
    {
        var images = new List<(int Size, byte[] Png)>();
        foreach (var size in Sizes)
        {
            using var bmp = Render(size, elevated);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            images.Add((size, ms.ToArray()));
        }

        using var output = File.Create(path);
        using var writer = new BinaryWriter(output);
        writer.Write((ushort)0);              // reserved
        writer.Write((ushort)1);              // type = icon
        writer.Write((ushort)images.Count);

        var offset = 6 + 16 * images.Count;
        foreach (var (size, png) in images)
        {
            var dim = (byte)(size >= 256 ? 0 : size);
            writer.Write(dim);                // width（0 表示 256）
            writer.Write(dim);                // height
            writer.Write((byte)0);            // palette
            writer.Write((byte)0);            // reserved
            writer.Write((ushort)1);          // planes
            writer.Write((ushort)32);         // bpp
            writer.Write((uint)png.Length);
            writer.Write((uint)offset);
            offset += png.Length;
        }
        foreach (var (_, png) in images) writer.Write(png);

        Console.WriteLine($"  {Path.GetFileName(path)}  {new FileInfo(path).Length} bytes ({images.Count} 个尺寸)");
    }

    /// <summary>预览图：上排蓝、下排金，16/32 按 2 倍显示，方便肉眼检查小尺寸会不会糊。</summary>
    private static void WritePreview(string path)
    {
        using var preview = new Bitmap(660, 250, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(preview))
        {
            g.Clear(Color.FromArgb(255, 245, 247, 250));
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;

            var x = 16;
            foreach (var size in new[] { 16, 32, 64, 128 })
            {
                var scale = size <= 32 ? 2 : 1;
                var draw = size * scale;
                using (var normal = Render(size, elevated: false))
                using (var elevated = Render(size, elevated: true))
                {
                    g.DrawImage(normal, x, 20, draw, draw);
                    g.DrawImage(elevated, x, 20 + 128 + 8, draw, draw);
                }
                x += draw + 20;
            }
        }
        preview.Save(path, ImageFormat.Png);
        Console.WriteLine($"  {Path.GetFileName(path)}  {new FileInfo(path).Length} bytes");
    }
}
