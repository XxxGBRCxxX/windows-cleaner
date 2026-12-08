using System.Windows;
using System.Windows.Controls;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.Core.Models;
using WindowsCleaner.UI.Services;
using WindowsCleaner.Worker.Analyze;
using WindowsCleaner.Worker.Close;
using WindowsCleaner.Worker;

namespace WindowsCleaner.UI.Views;

/// <summary>
/// 互拉关系页。核心是「手动同时关闭」的确认流程：
/// 勾选之前按钮不可用；没拿到确认就绝不发请求；结果显示 Worker 的原话（包括复活提示）。
/// </summary>
public partial class RelationsView : UserControl
{
    private readonly MainWindow _shell;
    private ProcessRelation? _selected;
    private CloseOutcome? _lastOutcome;
    private bool _busy;

    public RelationsView(MainWindow shell)
    {
        InitializeComponent();
        _shell = shell;
    }

    public void OnActivated(object? arg) => _ = LoadAsync();

    private async Task LoadAsync()
    {
        if (_busy) return;
        _busy = true;
        BtnAnalyze.IsEnabled = false;
        try
        {
            ResultText.Text = "正在分析进程关系…（只读，不会动任何进程）";
            var payload = await WorkerClient.CallTypedAsync<WorkerServer.RelationsPayload>(
                WorkerMethods.Relations, new { dynamic = false, seconds = 0 }, 120_000);
            if (payload is null)
            {
                ResultText.Text = "分析失败：Worker 没有回应。";
                return;
            }

            GroupList.ItemsSource = payload.Relations;
            ResultText.Text = payload.Relations.Count == 0
                ? "没有发现可疑的互拉结构。同类进程之间如果只是父子关系、且签名有效，通常不是看门狗。"
                : $"发现 {payload.Relations.Count} 组。选中一组看详情；要关闭必须逐组确认。";
            SelectFirstGroup(payload.Relations);
        }
        finally
        {
            _busy = false;
            BtnAnalyze.IsEnabled = true;
        }
    }

    private void SelectFirstGroup(List<ProcessRelation> relations)
    {
        if (relations.Count == 0)
        {
            ProcessList.ItemsSource = null;
            ClosePanel.Visibility = Visibility.Collapsed;
            return;
        }
        GroupList.SelectedIndex = 0;
    }

    private void OnGroupSelected(object sender, SelectionChangedEventArgs e)
    {
        _selected = GroupList.SelectedItem as ProcessRelation;
        ConfirmCheck.IsChecked = false;
        if (_selected is null)
        {
            ClosePanel.Visibility = Visibility.Collapsed;
            ProcessList.ItemsSource = null;
            return;
        }

        ProcessList.ItemsSource = _selected.Processes;
        ClosePanel.Visibility = Visibility.Visible;
        BlockReason.Visibility = _selected.CanManualClose ? Visibility.Collapsed : Visibility.Visible;
        BlockReason.Text = _selected.CloseBlockReason ?? "";
        UpdateCloseButton();
        ResultText.Text = string.Join("\r\n", _selected.RiskReasons.Select(r => "· " + r));
    }

    private void OnConfirmChanged(object sender, RoutedEventArgs e) => UpdateCloseButton();

    private void UpdateCloseButton()
    {
        var canClose = _selected is { CanManualClose: true } && ConfirmCheck.IsChecked == true && !_busy;
        BtnClose.IsEnabled = canClose;
    }

    private async void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _busy) return;
        if (ConfirmCheck.IsChecked != true)
        {
            MessageBox.Show("请先勾选「我理解这只是临时关闭进程」。", "WindowsCleaner");
            return;
        }

        _busy = true;
        UpdateCloseButton();
        try
        {
            ResultText.Text = "正在执行：打开全部进程 → 全部挂起 → 确认挂起 → 统一终止 → 5 秒复查。期间请不要操作那几个进程。";
            var payload = new
            {
                groupId = _selected.GroupId,
                confirmed = true,
                targets = _selected.Processes.Select(p => new { pid = p.Pid, name = p.Name, path = p.ExecutablePath }).ToList(),
            };

            var outcome = await WorkerClient.CallTypedAsync<CloseOutcome>(WorkerMethods.CloseGroup, payload, 180_000);
            if (outcome is null)
            {
                ResultText.Text = "关闭请求没有得到结果。请到「操作日志」看这一次发生了什么。";
                return;
            }

            _lastOutcome = outcome;
            BtnRevival.Visibility = outcome.Status is CloseStatus.Revived or CloseStatus.TerminateIncomplete
                ? Visibility.Visible : Visibility.Collapsed;

            ResultText.Text = outcome.StatusText + "：" + outcome.Message +
                              "\r\n\r\n执行过程记录：\r\n" + string.Join("\r\n", outcome.Steps);
            if (outcome.Status == CloseStatus.AbortedSuspendFailed)
            {
                ResultText.Text += "\r\n\r\n注意：已经恢复所有被挂起的进程，系统没有停在“半冻结”状态。";
            }
        }
        finally
        {
            _busy = false;
            ConfirmCheck.IsChecked = false;
            UpdateCloseButton();
            _ = LoadAsync();
        }
    }

    private void OnRevivalClick(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var context = new
        {
            target = "关闭后复活的进程：" + string.Join("、", _selected.Processes.Select(p => p.Name).Distinct()),
            paths = _selected.Processes.Select(p => p.ExecutablePath).Where(p => !string.IsNullOrEmpty(p)).Distinct().ToList(),
            processNames = _selected.Processes.Select(p => p.Name).Distinct().ToList(),
        };
        _shell.Navigate("revival", context);
    }

    private async void OnAnalyzeClick(object sender, RoutedEventArgs e) => await LoadAsync();

    /// <summary>打开选中进程所在文件夹（用户不用自己去路径里翻）。</summary>
    private async void OnRevealClick(object sender, RoutedEventArgs e)
    {
        if (ProcessList.SelectedItem is not Core.Models.ProcessNode node || string.IsNullOrWhiteSpace(node.ExecutablePath))
        {
            MessageBox.Show("先在右边选一个进程（或者它没有可用的程序位置）。", "打开所在文件夹");
            return;
        }

        var response = await WorkerClient.CallWithRetryAsync(Core.Ipc.WorkerMethods.RevealPath,
            new { path = node.ExecutablePath }, 20_000);
        if (response is { Ok: false }) MessageBox.Show(response.Error ?? "打开失败", "打开所在文件夹");
    }

    private async void OnObserveClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        BtnObserve.IsEnabled = false;
        try
        {
            ObservationText.Text = "正在观测 15 秒：只记录进程创建/结束，不做任何处置…";
            var payload = await WorkerClient.CallTypedAsync<ObservePayload>(
                WorkerMethods.Observe, new { seconds = 15 }, 60_000);
            ObservationText.Text = payload?.Text ?? "观测没有拿到结果。";
        }
        finally
        {
            _busy = false;
            BtnObserve.IsEnabled = true;
        }
    }

    private sealed class ObservePayload
    {
        public string Text { get; set; } = "";
    }
}
