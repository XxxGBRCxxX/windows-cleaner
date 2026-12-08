using System.Windows;
using System.Windows.Controls;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.UI.Services;

namespace WindowsCleaner.UI.Views;

/// <summary>操作日志页：直接读 Worker 侧的日志文件（UI 自己不写日志文件，避免两处格式不一致）。</summary>
public partial class LogView : UserControl
{
    private readonly MainWindow _shell;

    public LogView(MainWindow shell)
    {
        InitializeComponent();
        _shell = shell;
    }

    public void OnActivated(object? arg) => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.LogTail, new { lines = 400 }, 20_000);
        var payload = response?.ReadPayload<TailPayload>();
        if (payload is null)
        {
            FileText.Text = "读日志失败：" + (response?.Error ?? "Worker 没有回应");
            return;
        }

        FileText.Text = "日志文件：" + payload.File;
        var atBottom = LogBox.VerticalOffset + LogBox.ViewportHeight >= LogBox.ExtentHeight - 20;
        LogBox.Text = payload.Text;
        if (atBottom) LogBox.ScrollToEnd();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnOpenClick(object sender, RoutedEventArgs e)
    {
        var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.LogOpen, null, 10_000);
        if (response is { Ok: false })
        {
            MessageBox.Show("打不开日志目录：" + response.Error, "WindowsCleaner");
        }
    }

    private sealed class TailPayload
    {
        public string Text { get; set; } = "";

        public string File { get; set; } = "";
    }
}
