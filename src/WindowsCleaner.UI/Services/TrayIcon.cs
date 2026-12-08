using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Win32;
using Forms = System.Windows.Forms;

namespace WindowsCleaner.UI.Services;

/// <summary>
/// 托盘图标（任务书 2.1「托盘、热键」）。
/// 图标本身随提权状态换：蓝盾 = 标准用户，金盾 = 已提权。
/// 菜单里的每一项都对应界面上同一个入口，没有「一键清理」这类危险快捷方式。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly MainWindow _shell;
    private Forms.NotifyIcon? _icon;
    private bool _elevated;

    public TrayIcon(MainWindow shell) => _shell = shell;

    public void Install(bool elevated)
    {
        _elevated = elevated;

        var menu = new Forms.ContextMenuStrip { ShowImageMargin = false };
        menu.Items.Add("打开主界面", null, (_, _) => Invoke(() => _shell.ShowFromTray()));
        menu.Items.Add("抓取弹窗（Ctrl+Alt+P）", null, (_, _) => Invoke(() => _shell.BeginCapture()));
        menu.Items.Add("快速扫描", null, (_, _) => Invoke(() => _shell.RunQuickScan()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("提权状态 / 以管理员重启…", null, (_, _) => Invoke(() =>
        {
            _shell.ShowFromTray();
            _shell.ElevateMenuRequested();
        }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("打开日志目录", null, (_, _) => Invoke(async () => await _shell.OpenLogsAsync()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => Invoke(() => _shell.ExitApplication()));

        _icon = new Forms.NotifyIcon
        {
            Icon = IconAssets.LoadTrayIcon(elevated, 16),
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => Invoke(() => _shell.ShowFromTray());
        _icon.BalloonTipClicked += (_, _) => Invoke(() => _shell.ShowFromTray());
        UpdateTooltip();
        ActivityLog.Info("ui", "托盘图标已就绪（" + (elevated ? "金盾：已提权" : "蓝盾：标准用户") + "）");
    }

    /// <summary>提权状态变化后换图标与提示（金盾 / 蓝盾）。</summary>
    public void SetElevated(bool elevated)
    {
        if (_icon is null || _elevated == elevated) return;
        _elevated = elevated;
        var old = _icon.Icon;
        _icon.Icon = IconAssets.LoadTrayIcon(elevated, 16);
        old?.Dispose();
        UpdateTooltip();
    }

    private void UpdateTooltip()
    {
        if (_icon is null) return;
        // NotifyIcon.Text 上限 63 个字符，超了会抛异常。
        var text = _elevated ? "WindowsCleaner（管理员）" : "WindowsCleaner（标准用户）";
        _icon.Text = text.Length <= 63 ? text : text[..63];
    }

    public void ShowBalloon(string title, string text)
    {
        try
        {
            if (_icon is null) return;
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = text.Length > 250 ? text[..250] + "…" : text;
            _icon.ShowBalloonTip(5000);
        }
        catch (Exception)
        {
            // 气球提示失败不影响任何功能。
        }
    }

    private static void Invoke(Action action) =>
        System.Windows.Application.Current.Dispatcher.BeginInvoke(action);

    public void Dispose()
    {
        if (_icon is not null)
        {
            _icon.Visible = false;
            _icon.Dispose();
            _icon = null;
        }
    }
}
