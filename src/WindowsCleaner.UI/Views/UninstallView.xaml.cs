using System.Windows;
using System.Windows.Controls;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.Core.Models;
using WindowsCleaner.UI.Services;
using WindowsCleaner.Worker.Uninstall;

namespace WindowsCleaner.UI.Views;

/// <summary>
/// 卸载引导页。刻意做成「一步一步点」：每一步都要勾确认，
/// 而且「没有卸载程序」的路径里第一步是检查服务/驱动，删目录排在最后且是改名。
/// </summary>
public partial class UninstallView : UserControl
{
    private readonly MainWindow _shell;
    private List<TraceItem> _catalog = new();
    private UninstallSession? _session;
    private bool _busy;

    public UninstallView(MainWindow shell)
    {
        InitializeComponent();
        _shell = shell;
    }

    public void OnActivated(object? arg)
    {
        if (_catalog.Count == 0) _ = LoadCatalogAsync();

        // 从「进程管理器 → 卸载这个软件」过来时，直接接着这份会话往下走。
        if (arg is UninstallSession incoming)
        {
            _session = incoming;
            StepList.ItemsSource = incoming.Steps;
            SessionHint.Text = "「" + incoming.DisplayName + "」的清理方案（" +
                               (incoming.Mode == "uninstaller" ? "有官方卸载程序" : "无卸载程序：走熔断流程") + "）。";
            if (incoming.Steps.Count > 0) StepList.SelectedIndex = 0;
            UpdateNextButton();
            return;
        }
        if (arg is TraceItem item)
        {
            ProgramList.SelectedItem = _catalog.FirstOrDefault(i => i.Id == item.Id);
            _ = BuildPlanAsync(item);
        }
    }

    private async Task LoadCatalogAsync()
    {
        CatalogHint.Text = "正在读取已安装程序（注册表四个位置）…";
        var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.UninstallCatalog, null, 120_000);
        var payload = response?.ReadPayload<CatalogPayload>();
        if (payload is null)
        {
            CatalogHint.Text = "读取失败：" + (response?.Error ?? "Worker 没有回应");
            return;
        }

        _catalog = payload.Items;
        ProgramList.ItemsSource = _catalog;
        CatalogHint.Text = $"共 {_catalog.Count} 个已安装程序。{payload.Detail}";
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        var search = SearchBox.Text?.Trim();
        ProgramList.ItemsSource = string.IsNullOrEmpty(search)
            ? _catalog
            : _catalog.Where(i =>
                i.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                i.Evidence.GetValueOrDefault("发布者", "").Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await LoadCatalogAsync();

    private async void OnProgramSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ProgramList.SelectedItem is not TraceItem item) return;
        SessionHint.Text = $"已选中：{item.DisplayName}。点「生成清理方案」看它会怎么做。";
        BtnPlan.IsEnabled = true;
        _ = Task.CompletedTask;
    }

    private async void OnPlanClick(object sender, RoutedEventArgs e)
    {
        if (ProgramList.SelectedItem is not TraceItem item)
        {
            MessageBox.Show("先在左边选一个程序。", "WindowsCleaner");
            return;
        }
        await BuildPlanAsync(item);
    }

    private async Task BuildPlanAsync(TraceItem item)
    {
        if (_busy) return;
        _busy = true;
        BtnPlan.IsEnabled = false;
        try
        {
            SessionHint.Text = "正在生成方案…";
            var session = await WorkerClient.CallTypedAsync<UninstallSession>(
                WorkerMethods.UninstallPlan, new { id = item.Id }, 180_000);
            if (session is null)
            {
                SessionHint.Text = "生成方案失败（Worker 没有回应）。";
                return;
            }

            _session = session;
            StepList.ItemsSource = session.Steps;
            SessionHint.Text = session.Mode == "uninstaller"
                ? "这个程序有自带卸载程序：会先调它，再扫残留。"
                : "这个程序没有卸载程序：走「检查服务/驱动 → 停止 → 备份并删除服务 → 卸载驱动包 → 目录改名」的熔断流程，不会直接删目录。";
            UpdateNextButton();
        }
        finally
        {
            _busy = false;
            BtnPlan.IsEnabled = true;
        }
    }

    private void OnStepSelected(object sender, SelectionChangedEventArgs e)
    {
        if (StepList.SelectedItem is not UninstallStep step)
        {
            StepDetail.Text = "";
            return;
        }
        StepDetail.Text = step.Title + "\r\n" + step.Detail +
                          (step.RequiresElevation ? "\r\n（这一步会弹出 UAC，由短生命周期的提权器执行）" : "") +
                          (step.State == StepState.Done ? "\r\n（已完成）" : "");
    }

    private void UpdateNextButton()
    {
        var next = _session?.NextStep;
        BtnNext.IsEnabled = next is not null && !_busy;
        BtnNext.Content = next is null ? "全部完成" : "执行：" + next.Title;
        ConfirmCheck.IsChecked = false;
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_session is null || _busy) return;
        var next = _session.NextStep;
        if (next is null) return;

        if (next.NeedsConfirm && ConfirmCheck.IsChecked != true)
        {
            MessageBox.Show("这一步需要你先勾选确认。", "WindowsCleaner");
            return;
        }

        _busy = true;
        BtnNext.IsEnabled = false;
        try
        {
            MessageText.Text = "正在执行：" + next.Title + "…";
            var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.UninstallStep,
                new { sessionId = _session.Id, stepId = next.Id, confirmed = true }, 300_000);

            var payload = response?.ReadPayload<StepPayload>();
            if (payload?.Session is null)
            {
                MessageText.Text = "执行失败：" + (response?.Error ?? "Worker 没有回应");
                return;
            }

            _session = payload.Session;
            StepList.ItemsSource = _session.Steps;
            MessageText.Text = payload.Message;
            if (payload.Message.Contains("UAC", StringComparison.Ordinal) || payload.Message.Contains("取消", StringComparison.Ordinal))
            {
                MessageText.Text += "\r\n（如果 UAC 被取消，这一步没有做，可以再点一次）";
            }
            UpdateNextButton();
        }
        finally
        {
            _busy = false;
            BtnNext.IsEnabled = _session?.NextStep is not null;
        }
    }

    private sealed class CatalogPayload
    {
        public List<TraceItem> Items { get; set; } = new();

        public string Detail { get; set; } = "";
    }

    private sealed class StepPayload
    {
        public UninstallSession? Session { get; set; }

        public string Message { get; set; } = "";
    }
}
