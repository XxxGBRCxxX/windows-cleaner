using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.UI.Services;

namespace WindowsCleaner.UI.Views;

/// <summary>
/// 进程管理器：CPU / 内存 / 磁盘IO / 网络连接数 + 打开文件夹 + 卸载 + 强制结束。
/// 默认隐藏系统进程（用户要看的是「看得懂的那一屏」），可一键显示。
/// </summary>
public partial class ProcessesView : UserControl
{
    private readonly MainWindow _shell;

    /// <summary>
    /// 计时器必须在 InitializeComponent 之前就存在：
    /// 「自动刷新」复选框在 XAML 里默认勾选，Checked 事件会在解析界面时立刻触发，
    /// 那时如果 _timer 还是 null，就会在构造函数里抛空引用（整页都建不出来）。
    /// </summary>
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };

    private List<Row> _all = new();
    private int _selectedPid;
    private bool _busy;

    public ProcessesView(MainWindow shell)
    {
        InitializeComponent();
        _shell = shell;

        _timer.Tick += async (_, _) =>
        {
            if (AutoRefresh.IsChecked == true && IsVisible && !_busy) await RefreshAsync(silent: true);
        };
        Loaded += (_, _) => _timer.Start();
        Unloaded += (_, _) => _timer.Stop();
    }

    public void OnActivated(object? arg) => _ = RefreshAsync();

    private async Task RefreshAsync(bool silent = false)
    {
        if (_busy) return;
        _busy = true;
        if (!silent) BtnReveal.IsEnabled = false;
        try
        {
            var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.ProcessStats, null, 60_000);
            var payload = response?.ReadPayload<RowPayload>();
            if (payload?.Rows is null)
            {
                if (!silent) ResultText.Text = "读取失败：" + (response?.Error ?? "后台没有回应");
                return;
            }

            _all = payload.Rows;
            ApplyFilter();
            ResultText.Text = $"共 {_all.Count} 个进程。" +
                              (payload.HasBaseline ? "" : "（首次采样：CPU/IO 要两次采样才有值）") +
                              (string.IsNullOrEmpty(payload.Note) ? "" : "　" + payload.Note);
            if (!silent) _shell.SetHint($"进程管理器：{_all.Count} 个进程");
        }
        finally
        {
            _busy = false;
        }
    }

    private void ApplyFilter()
    {
        IEnumerable<Row> rows = _all;

        if (HideSystem.IsChecked == true) rows = rows.Where(r => !r.IsSystem);
        if (OnlyKnown.IsChecked == true) rows = rows.Where(r => r.IsKnown);

        var search = SearchBox.Text?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            rows = rows.Where(r =>
                (r.Name ?? "").Contains(search, StringComparison.OrdinalIgnoreCase) ||
                (r.Friendly ?? "").Contains(search, StringComparison.OrdinalIgnoreCase) ||
                (r.Path ?? "").Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        // 占用高的排前面：进程管理器就是用来找「谁在吃资源」的。
        var list = rows
            .OrderByDescending(r => r.IsThisTool)
            .ThenByDescending(r => r.CpuPercent)
            .ThenByDescending(r => r.MemoryMb)
            .ToList();

        ProcessList.ItemsSource = list;

        // 刷新时保住选中项，否则每 2 秒选区就跳回第一行。
        var keep = list.FirstOrDefault(r => r.Pid == _selectedPid);
        if (keep is not null) ProcessList.SelectedItem = keep;
        else if (list.Count > 0 && _selectedPid == 0) ProcessList.SelectedIndex = 0;
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (_all.Count > 0) ApplyFilter();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_all.Count > 0) ApplyFilter();
    }

    private void OnTimerChanged(object sender, RoutedEventArgs e)
    {
        if (AutoRefresh.IsChecked == true) _timer.Start();
        else _timer.Stop();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProcessList.SelectedItem is not Row row)
        {
            DetailText.Text = "在上面选一个进程。";
            WarnText.Visibility = Visibility.Collapsed;
            BtnReveal.IsEnabled = false;
            BtnUninstall.IsEnabled = false;
            BtnKill.IsEnabled = false;
            _selectedPid = 0;
            return;
        }

        _selectedPid = row.Pid;
        ConfirmCheck.IsChecked = false;

        var lines = new List<string>
        {
            (string.IsNullOrEmpty(row.Friendly) ? row.Name : row.Friendly + "（" + row.Name + "）") +
            "　PID " + row.Pid + "　CPU " + row.CpuText + "　内存 " + row.MemoryText +
            "　磁盘/IO " + row.IoText + "　网络 " + row.NetText,
        };
        if (!string.IsNullOrEmpty(row.Path)) lines.Add("程序位置：" + row.Path);
        if (!string.IsNullOrEmpty(row.InstallName)) lines.Add("对应软件：" + row.InstallName + "（可以点「卸载这个软件」）");
        if (!row.CanKill) lines.Add("不能结束：" + (row.KillBlockReason ?? "系统保护"));
        if (!string.IsNullOrEmpty(row.KillWarning)) lines.Add("注意：" + row.KillWarning);
        DetailText.Text = string.Join("\r\n", lines);

        WarnText.Visibility = string.IsNullOrWhiteSpace(row.KillBlockReason) ? Visibility.Collapsed : Visibility.Visible;
        WarnText.Text = row.KillBlockReason ?? "";
        BtnReveal.IsEnabled = !string.IsNullOrEmpty(row.Path);
        BtnUninstall.IsEnabled = !string.IsNullOrEmpty(row.InstallName);
        BtnKill.IsEnabled = false; // 勾选确认后才放开
    }

    private void OnConfirmChanged(object sender, RoutedEventArgs e)
    {
        BtnKill.IsEnabled = ProcessList.SelectedItem is Row { CanKill: true } && ConfirmCheck.IsChecked == true && !_busy;
    }

    private async void OnRevealClick(object sender, RoutedEventArgs e)
    {
        if (ProcessList.SelectedItem is not Row row) return;
        var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.RevealPath, new { path = row.Path }, 20_000);
        ResultText.Text = response is { Ok: true } ? "已打开：" + row.Path : "打开失败：" + (response?.Error ?? "后台没有回应");
    }

    private async void OnUninstallClick(object sender, RoutedEventArgs e)
    {
        if (ProcessList.SelectedItem is not Row row || string.IsNullOrEmpty(row.InstallName)) return;

        var ask = MessageBox.Show(
            "要卸载「" + row.InstallName + "」吗？\r\n\r\n" +
            "接下来会到「卸载引导」页，按它的流程一步一步做：\r\n" +
            "· 有官方卸载程序就调它自己的\r\n" +
            "· 没有的话先查服务/驱动，最后是目录改名（不是直接删）\r\n\r\n" +
            "这个进程本身不会被动。",
            "卸载软件", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ask != MessageBoxResult.Yes) return;

        var session = await WorkerClient.CallTypedAsync<Worker.Uninstall.UninstallSession>(
            WorkerMethods.PlanByPath, new { path = row.Path }, 120_000);

        if (session is null)
        {
            MessageBox.Show("这个程序不在「已安装程序」名单里（可能是绿色软件），没有官方卸载入口。\r\n" +
                            "可以到「卸载引导」里手工处理，或者直接结束进程。", "卸载软件");
            return;
        }

        _shell.Navigate("uninstall", session);
    }

    private async void OnKillClick(object sender, RoutedEventArgs e)
    {
        if (ProcessList.SelectedItem is not Row row) return;
        if (ConfirmCheck.IsChecked != true)
        {
            MessageBox.Show("请先勾选「我确认要强制结束它」。", "强制结束");
            return;
        }

        var extra = string.IsNullOrEmpty(row.Friendly) ? row.Name : row.Friendly + "（" + row.Name + "）";
        var ask = MessageBox.Show(
            "要强制结束这个进程吗？\r\n\r\n" + extra + "　PID " + row.Pid +
            "\r\n" + (row.Path ?? "（读不到程序位置）") +
            "\r\n\r\n· 只是关掉这一次，不删除任何文件\r\n" +
            "· 如果它有启动项 / 计划任务 / 服务，重启后可能还会回来\r\n" +
            "· 正在编辑的文件可能丢失未保存的内容",
            "强制结束进程", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (ask != MessageBoxResult.Yes) return;

        _busy = true;
        BtnKill.IsEnabled = false;
        try
        {
            ResultText.Text = "正在结束 " + row.Name + "…";
            var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.ProcessKill,
                new { pid = row.Pid, confirmed = true }, 30_000);

            if (response is { Ok: true })
            {
                var payload = response.ReadPayload<KillPayload>();
                ResultText.Text = payload?.Message ?? "已结束。";
                _shell.SetHint("已强制结束 " + row.Name + "（PID " + row.Pid + "）");
            }
            else
            {
                ResultText.Text = "没有结束：" + (response?.Error ?? "后台没有回应");
            }
        }
        finally
        {
            _busy = false;
            ConfirmCheck.IsChecked = false;
            _selectedPid = 0;
            await RefreshAsync(silent: true);
        }
    }

    // ── IPC 形状（与 Worker 的 ProcessStatRow 对应）
    public sealed class Row
    {
        public int Pid { get; set; }

        public int ParentPid { get; set; }

        public string Name { get; set; } = "";

        public string? Path { get; set; }

        public string Friendly { get; set; } = "";

        public string Badge { get; set; } = "";

        public string Kind { get; set; } = "";

        public bool IsKnown { get; set; }

        public bool IsThisTool { get; set; }

        public bool IsSystem { get; set; }

        public double CpuPercent { get; set; }

        public double MemoryMb { get; set; }

        public double IoReadKbPerSec { get; set; }

        public double IoWriteKbPerSec { get; set; }

        public int Connections { get; set; }

        public int EstablishedConnections { get; set; }

        public string? InstallName { get; set; }

        public bool CanKill { get; set; }

        public string? KillBlockReason { get; set; }

        public string? KillWarning { get; set; }

        public string CpuText => CpuPercent < 0 ? "—" : CpuPercent.ToString(CpuPercent >= 10 ? "0" : "0.0") + "%";

        public string MemoryText => MemoryMb <= 0
            ? "—"
            : (MemoryMb >= 1024 ? (MemoryMb / 1024).ToString("0.00") + " GB" : MemoryMb.ToString("0") + " MB");

        public string IoText
        {
            get
            {
                var total = IoReadKbPerSec + IoWriteKbPerSec;
                if (total < 0) return "—";
                if (total < 1) return "0";
                return total >= 1024 ? (total / 1024).ToString("0.0") + " MB/s" : total.ToString("0") + " KB/s";
            }
        }

        public string NetText => Connections <= 0
            ? "—"
            : Connections + (EstablishedConnections > 0 ? "（" + EstablishedConnections + " 个已连接）" : "");

        public string DisplayName => string.IsNullOrEmpty(Friendly) ? Name : Friendly + "（" + Name + "）";

        public string KillStateText => CanKill ? (IsThisTool ? "可结束（本工具）" : "可以结束") : "不允许";
    }

    private sealed class RowPayload
    {
        public List<Row> Rows { get; set; } = new();

        public string Note { get; set; } = "";

        public bool HasBaseline { get; set; }

        public int Count { get; set; }
    }

    private sealed class KillPayload
    {
        public string Message { get; set; } = "";
    }
}
