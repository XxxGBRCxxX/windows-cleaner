using System.Windows;
using System.Windows.Controls;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.UI.Services;

namespace WindowsCleaner.UI.Views;

/// <summary>
/// 默认应用 + 浏览器初始页。
/// 默认程序只读（系统不让改），浏览器启动页可以「改回空白页」——这是劫持最常见的落点。
/// </summary>
public partial class AppsView : UserControl
{
    private readonly MainWindow _shell;

    public AppsView(MainWindow shell)
    {
        InitializeComponent();
        _shell = shell;
    }

    public void OnActivated(object? arg) => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        BtnRefresh.IsEnabled = false;
        try
        {
            var defaults = await WorkerClient.CallWithRetryAsync(WorkerMethods.AppsDefaults, null, 30_000);
            var payload = defaults?.ReadPayload<DefaultsPayload>();
            if (payload?.Items is not null)
            {
                DefaultList.ItemsSource = payload.Items;
                BrowserNow.Text = "当前默认浏览器：" + (string.IsNullOrWhiteSpace(payload.Browser) ? "未设置" : payload.Browser);
                StatusText.Text = payload.Note;
            }
            else
            {
                StatusText.Text = "读取默认应用失败：" + (defaults?.Error ?? "后台没有回应");
            }

            var startups = await WorkerClient.CallWithRetryAsync(WorkerMethods.BrowserStartup, null, 30_000);
            var startupPayload = startups?.ReadPayload<StartupPayload>();
            if (startupPayload?.Profiles is not null)
            {
                BrowserList.ItemsSource = startupPayload.Profiles;
                BrowserNote.Text = PlainLanguage.ToPlain(startupPayload.Note);
                if (startupPayload.Profiles.Count > 0) BrowserList.SelectedIndex = 0;
            }
            else
            {
                BrowserNote.Text = "读取浏览器初始页失败：" + (startups?.Error ?? "后台没有回应");
            }
        }
        finally
        {
            BtnRefresh.IsEnabled = true;
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnDefaultAppsClick(object sender, RoutedEventArgs e) =>
        await Open("ms-settings:defaultapps");

    private async void OnBrowserSettingsClick(object sender, RoutedEventArgs e) =>
        await Open("ms-settings:defaultapps");

    private async Task Open(string target)
    {
        var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.ShellOpen, new { path = target }, 20_000);
        if (response is { Ok: false }) MessageBox.Show(response.Error ?? "打不开", "WindowsCleaner");
    }

    private void OnBrowserSelected(object sender, SelectionChangedEventArgs e)
    {
        if (BrowserList.SelectedItem is not BrowserProfileRow row)
        {
            BtnResetBrowser.IsEnabled = false;
            BtnOpenProfile.IsEnabled = false;
            BrowserDetail.Text = "";
            return;
        }

        BtnResetBrowser.IsEnabled = row.CanReset;
        BtnOpenProfile.IsEnabled = true;

        var lines = new List<string>
        {
            row.Browser + "（" + row.ProfileName + "）",
            "启动方式：" + row.StartupMode,
            "启动页：" + (row.StartupUrls.Count == 0 ? "（没有指定）" : string.Join(" 、 ", row.StartupUrls)),
            "主页：" + (string.IsNullOrWhiteSpace(row.Homepage) ? "（没有设置）" : row.Homepage),
            "配置目录：" + row.ProfileDir,
        };
        if (row.Running) lines.Add("⚠ 浏览器正在运行：要改启动页请先完全退出它，否则改了会被覆盖。");
        if (!string.IsNullOrWhiteSpace(row.Note)) lines.Add("提示：" + row.Note);
        BrowserDetail.Text = string.Join("\r\n", lines);
    }

    private async void OnResetBrowserClick(object sender, RoutedEventArgs e)
    {
        if (BrowserList.SelectedItem is not BrowserProfileRow row) return;

        var ask = MessageBox.Show(
            "把 " + row.Browser + "（" + row.ProfileName + "）的启动页改回空白页？\r\n\r\n" +
            "· 会先把当前配置备份到数据目录的 backups 里\r\n" +
            "· 只清掉「启动时自动打开的网页」和主页，其它设置不动\r\n" +
            "· 浏览器必须先完全退出，否则改完会被它覆盖",
            "改回空白页", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ask != MessageBoxResult.Yes) return;

        var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.BrowserReset,
            new { browser = row.Browser, profileDir = row.ProfileDir }, 30_000);

        if (response is { Ok: true })
        {
            var payload = response.ReadPayload<MessagePayload>();
            MessageBox.Show(payload?.Message ?? "已改回空白页。", "WindowsCleaner");
            await RefreshAsync();
        }
        else
        {
            MessageBox.Show(response?.Error ?? "修改失败", "WindowsCleaner");
        }
    }

    private async void OnOpenProfileClick(object sender, RoutedEventArgs e)
    {
        if (BrowserList.SelectedItem is not BrowserProfileRow row) return;
        var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.RevealPath, new { path = row.ProfileDir }, 20_000);
        if (response is { Ok: false }) MessageBox.Show(response.Error ?? "打不开", "WindowsCleaner");
    }

    // ── IPC 形状
    private sealed class DefaultsPayload
    {
        public List<DefaultItem> Items { get; set; } = new();

        public string Browser { get; set; } = "";

        public string Note { get; set; } = "";
    }

    public sealed class DefaultItem
    {
        public string Kind { get; set; } = "";

        public string FriendlyKind { get; set; } = "";

        public string? ProgId { get; set; }

        public string? AppName { get; set; }

        public bool IsBrowser { get; set; }
    }

    private sealed class StartupPayload
    {
        public List<BrowserProfileRow> Profiles { get; set; } = new();

        public int Risky { get; set; }

        public string Note { get; set; } = "";
    }

    public sealed class BrowserProfileRow
    {
        public string Browser { get; set; } = "";

        public string ProfileName { get; set; } = "";

        public string ProfileDir { get; set; } = "";

        public string? Homepage { get; set; }

        public List<string> StartupUrls { get; set; } = new();

        public string StartupMode { get; set; } = "";

        public bool Running { get; set; }

        public bool CanReset { get; set; }

        public string? Note { get; set; }

        public string StartupUrlsText => StartupUrls.Count == 0 ? "—" : string.Join(" 、 ", StartupUrls);

        public string StateText => Running ? "运行中" : (CanReset ? "可修改" : "只读");
    }

    private sealed class MessagePayload
    {
        public string Message { get; set; } = "";
    }
}
