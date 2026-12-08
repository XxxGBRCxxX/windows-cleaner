using System.Windows;
using System.Windows.Controls;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.UI.Services;
using WindowsCleaner.Worker.Popup;

namespace WindowsCleaner.UI.Views;

/// <summary>弹窗溯源结果页（任务书 3.1 的输出展示）。</summary>
public partial class TraceView : UserControl
{
    private readonly MainWindow _shell;
    private WindowsCleanerResult? _last;

    public TraceView(MainWindow shell)
    {
        InitializeComponent();
        _shell = shell;
    }

    public void OnActivated(object? arg)
    {
        if (arg is WindowsCleanerResult result) Show(result);
    }

    private async void OnRevealClick(object sender, RoutedEventArgs e)
    {
        var path = _last?.Item?.ExecutablePath ?? _last?.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            MessageBox.Show("这个进程的程序位置读不到（可能是权限不足）。", "打开所在文件夹");
            return;
        }

        var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.RevealPath, new { path }, 20_000);
        if (response is { Ok: false }) MessageBox.Show(response.Error ?? "打开失败", "打开所在文件夹");
    }

    private void OnMoreClick(object sender, RoutedEventArgs e) => _shell.Navigate("processes");

    public void Show(WindowsCleanerResult result)
    {
        _last = result;
        if (!result.Ok)
        {
            Headline.Text = result.Message;
            Subline.Text = "可以再抓一次；如果目标是以管理员身份运行的程序，本工具会显示可见部分并提示权限不足。";
            TreeList.ItemsSource = null;
            LinkList.ItemsSource = null;
            BtnReveal.Visibility = Visibility.Collapsed;
            BtnMore.Visibility = Visibility.Collapsed;
            return;
        }

        // 这句是给人看的结论，走通俗语言；路径与命令行保持原样不动。
        var signature = PlainLanguage.Enabled
            ? PlainLanguage.Signature(result.Signature?.Status ?? SignatureStatus.Unknown)
            : result.Signature?.StatusText ?? "签名未知";
        Headline.Text = $"{result.Name}（进程编号 {result.Pid}）— {signature}";
        Subline.Text = $"窗口：「{result.WindowTitle}」　窗口类型：{result.WindowClass}\r\n" +
                       $"程序位置：{result.Path ?? "（读不到）"}\r\n" +
                       $"启动参数：{result.CommandLine ?? "（读不到）"}\r\n" +
                       $"耗时 {result.ElapsedMs} 毫秒";

        TreeList.ItemsSource = result.Tree;

        BrowserHint.Visibility = string.IsNullOrWhiteSpace(result.BrowserHint) ? Visibility.Collapsed : Visibility.Visible;
        BrowserHint.Text = PlainLanguage.ToPlain(result.BrowserHint);

        ElevationNote.Visibility = result.LimitedByElevation && !string.IsNullOrWhiteSpace(result.ElevationNote)
            ? Visibility.Visible : Visibility.Collapsed;
        ElevationNote.Text = PlainLanguage.ToPlain(result.ElevationNote);

        BtnReveal.Visibility = string.IsNullOrWhiteSpace(result.Item?.ExecutablePath ?? result.Path)
            ? Visibility.Collapsed : Visibility.Visible;
        BtnMore.Visibility = Visibility.Visible;

        LinkList.ItemsSource = result.Links;
        LinkHint.Text = result.Links.Count == 0
            ? "在上一次扫描报告里没有找到与它直接相关的启动项/任务/服务。建议先做一次深度扫描再抓一次。"
            : "下面这些项都可能把它拉起来。点左边「持久化扫描」看详细证据，或到「复活链检查」逐条确认。";

        if (result.Item is not null)
        {
            var known = KnownProcesses.Describe(result.Name);
            var who = known.IsKnown ? "（" + known.FriendlyName + "）" : "";
            _shell.SetHint(result.Message + who + " 风险：" + PlainLanguage.RiskLong(result.Item.Risk));
        }
    }
}
