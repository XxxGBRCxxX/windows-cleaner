using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using WindowsCleaner.UI.Services;

namespace WindowsCleaner.UI.Views;

/// <summary>
/// 首次启动的「加入群聊」弹窗：二维码 + 可复制的群号 + 一键跳转链接。
///
/// 三条实用约定：
///  · 只弹一次（设置里记 GroupInviteShown），并且随时能在设置页重新打开；
///  · 群号点一下就复制到剪贴板，方便发不出去二维码的人；
///  · 链接用 ShellExecuteW 打开，不走 Process.Start（后者会带上工作目录，
///    解包目录权限受限时会莫名其妙报「拒绝访问」）。
/// </summary>
public partial class GroupInviteWindow : Window
{
    /// <summary>群组信息（要换群只改这三处）。</summary>
    public const string GroupName = "HAUT Vibe Coding Group.";

    public const string GroupNumber = "1131347924";

    public const string JoinUrl = "https://qm.qq.com/q/4OQImGYN9K";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr ShellExecuteW(IntPtr hwnd, string operation, string file, string? parameters,
        string? directory, int showCmd);

    public GroupInviteWindow()
    {
        InitializeComponent();

        // 不设 Owner、自己置顶：主窗口可能被别的程序挡着（甚至最小化到托盘），
        // 挂在它下面的模态窗会跟着一起看不见 —— 首次启动的提示就白费了。
        Topmost = true;
        ShowActivated = true;
        GroupNameText.Text = GroupName;
        GroupNumberText.Text = GroupNumber;

        try
        {
            QrImage.Source = new BitmapImage(new Uri("pack://application:,,,/assets/qq-group.png", UriKind.Absolute));
        }
        catch (Exception)
        {
            // 图片加载失败不该让弹窗炸掉：群号与链接还在。
        }

        Loaded += (_, _) =>
        {
            try
            {
                var work = SystemParameters.WorkArea;
                Left = work.Left + (work.Width - ActualWidth) / 2;
                Top = work.Top + (work.Height - ActualHeight) / 2;
            }
            catch (Exception)
            {
                // 位置算不出来就用默认居中。
            }
        };
    }

    /// <summary>用户勾了「不再弹出」就记下来（关闭窗口时统一处理）。</summary>
    public bool SuppressNextTime => DontShowCheck.IsChecked == true;

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(GroupNumber);
            MessageBox.Show("群号 " + GroupNumber + " 已复制，去 QQ 里搜索就能找到。", "已复制",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("复制失败（剪贴板被别的程序占着？）：" + ex.Message, "复制群号");
        }
    }

    private void OnJoinClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var rc = ShellExecuteW(IntPtr.Zero, "open", JoinUrl, null, null, 1);
            if (rc.ToInt64() <= 32)
            {
                MessageBox.Show("没能打开浏览器。你可以手动访问：\r\n" + JoinUrl +
                                "\r\n\r\n或者在 QQ 里搜索群号 " + GroupNumber, "打开链接");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开链接失败：" + ex.Message + "\r\n\r\n地址：" + JoinUrl, "打开链接");
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
