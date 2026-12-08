using System.Windows;
using System.Windows.Controls;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;
using WindowsCleaner.UI.Services;
using System.IO;

namespace WindowsCleaner.UI.Views;

/// <summary>
/// 持久化扫描结果页：按风险/类别筛选 + 单条完整说明（含证据与判定理由）。
/// 列表与详情都过一遍通俗语言（设置页可关），但**路径与原始证据值一律不动**。
/// </summary>
public partial class ScanView : UserControl
{
    private readonly MainWindow _shell;
    private ScanReport? _report;
    private List<ScanRow> _all = new();
    private bool _initialized;

    public ScanView(MainWindow shell)
    {
        InitializeComponent();
        _shell = shell;

        CategoryFilter.Items.Add(new ComboBoxItem { Content = "全部类别" });
        foreach (var category in new[]
                 {
                     TraceCategory.RunKey, TraceCategory.StartupFolder, TraceCategory.ScheduledTask,
                     TraceCategory.WmiSubscription, TraceCategory.Service, TraceCategory.Driver,
                     TraceCategory.UninstallEntry, TraceCategory.BrowserNotification,
                 })
        {
            CategoryFilter.Items.Add(new ComboBoxItem
            {
                Content = PlainLanguage.Category(category),
                Tag = category,
            });
        }
        CategoryFilter.SelectedIndex = 0;
        _initialized = true;
    }

    public void OnActivated(object? arg)
    {
        if (arg is ScanReport report)
        {
            _report = report;
            _all = report.Items.Select(i => new ScanRow(i)).ToList();
            RefreshList();
            RenderProbes(report);
        }
    }

    private void RenderProbes(ScanReport report)
    {
        ProbeSummary.Text = report.SummaryText + $"　（{(report.Elevated ? "管理员权限" : "标准用户权限")}）";
        var lines = report.Probes.Select(p =>
            $"[{p.StateText}] {p.Name}：{p.ItemCount} 条，{p.ElapsedMs} 毫秒" +
            (string.IsNullOrWhiteSpace(p.Detail) ? "" : "　" + PlainLanguage.ToPlain(p.Detail)));
        ProbeLimits.Text = string.Join("\r\n", lines) +
                           (string.IsNullOrWhiteSpace(report.ScopeWarning) ? "" : "\r\n" + PlainLanguage.ToPlain(report.ScopeWarning));
    }

    private void RefreshList()
    {
        IEnumerable<ScanRow> query = _all;

        var riskIndex = RiskFilter.SelectedIndex;
        if (riskIndex == 1) query = query.Where(i => i.Item.Risk == RiskLevel.High);
        else if (riskIndex == 2) query = query.Where(i => i.Item.Risk >= RiskLevel.Medium);

        if (CategoryFilter.SelectedItem is ComboBoxItem { Tag: TraceCategory category })
            query = query.Where(i => i.Item.Category == category);

        var search = SearchBox.Text?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            query = query.Where(i =>
                (i.DisplayName ?? "").Contains(search, StringComparison.OrdinalIgnoreCase) ||
                (i.ExecutablePath ?? "").Contains(search, StringComparison.OrdinalIgnoreCase) ||
                (i.Item.SourceKey ?? "").Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var list = query.ToList();
        ItemList.ItemsSource = list;
        if (list.Count > 0) ItemList.SelectedIndex = 0;
        _shell.SetHint($"筛出 {list.Count} 条（总 {_all.Count} 条）");
    }

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        RefreshList();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!_initialized) return;
        RefreshList();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ItemList.SelectedItem is not ScanRow row)
        {
            DetailTitle.Text = "";
            DetailRisk.Text = "";
            DetailReasons.Text = "";
            DetailDetail.Text = "";
            DetailEvidence.Text = "";
            DetailChain.Text = "";
            TaskOpPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var item = row.Item;
        DetailTitle.Text = row.DisplayName;
        DetailRisk.Text = $"{row.CategoryText}　风险：{PlainLanguage.RiskLong(item.Risk)}（{row.RiskText}）" +
                          (item.NeedsElevation ? "　·　这一项要管理员才查得全" : "");

        var reasons = PlainLanguage.ToPlain(item.RiskReasons);
        DetailReasons.Text = "为什么这么判断：\r\n· " + string.Join("\r\n· ", reasons);

        DetailDetail.Text = string.IsNullOrWhiteSpace(item.Detail) ? "" : PlainLanguage.ToPlain(item.Detail);

        // 证据：键名通俗化，值保持原样（值里常常是路径，不能翻译）
        var evidence = item.Evidence.Select(kv => $"{PlainLanguage.EvidenceKey(kv.Key)}：{Truncate(kv.Value, 400)}");
        DetailEvidence.Text = evidence.Any() ? "证据：\r\n" + string.Join("\r\n", evidence) : "";

        DetailChain.Text = item.PersistenceChain.Count > 0
            ? "它从哪来：\r\n" + string.Join("\r\n↓ ", item.PersistenceChain)
            : "";

        UpdateTaskOpPanel(item);

        if (item.Removal is not null)
        {
            DetailChain.Text += (DetailChain.Text.Length > 0 ? "\r\n\r\n" : "") +
                                $"建议动作：{PlainLanguage.ToPlain(item.Removal.Description)}" +
                                (item.Removal.RequiresElevation ? "（需要管理员）" : "") +
                                (item.Removal.IsReversible ? "" : "（不可逆，务必先看备份）");
        }
    }

    private static string Truncate(string text, int max) =>
        string.IsNullOrEmpty(text) ? "" : (text.Length <= max ? text : text[..max] + "…");

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (_report is null)
        {
            MessageBox.Show("还没有扫描结果可以导出。先点「深度扫描」。", "WindowsCleaner");
            return;
        }

        try
        {
            var path = Path.Combine(AppPaths.ReportsDir, "scan-" + AppPaths.Stamp() + "-full.json");
            JsonUtil.WriteAtomic(path, _report);
            ActivityLog.Audit("ui", "导出扫描报告：" + path);
            MessageBox.Show("报告已导出：\n" + path, "WindowsCleaner");
        }
        catch (Exception ex)
        {
            MessageBox.Show("导出失败：" + ex.Message, "WindowsCleaner");
        }
    }

    /// <summary>列表行：把 TraceItem 包装成「已经过通俗语言处理」的显示字段。</summary>
    private sealed class ScanRow
    {
        public ScanRow(TraceItem item)
        {
            Item = item;
            DisplayName = PlainLanguage.ToPlain(item.DisplayName);
            CategoryText = PlainLanguage.Category(item.Category);
            RiskText = PlainLanguage.RiskShort(item.Risk);
            ExecutablePath = item.ExecutablePath;
        }

        public TraceItem Item { get; }

        public RiskLevel Risk => Item.Risk;

        public string RiskText { get; }

        public string CategoryText { get; }

        public string DisplayName { get; }

        public string? ExecutablePath { get; }
    }

    // ── 计划任务的启用 / 禁用 / 改命令 / 删除
    private TraceItem? _taskItem;

    private void UpdateTaskOpPanel(TraceItem item)
    {
        var isTask = item.Category == TraceCategory.ScheduledTask && !string.IsNullOrWhiteSpace(item.SourceKey);
        TaskOpPanel.Visibility = isTask ? Visibility.Visible : Visibility.Collapsed;
        TaskOpResult.Text = "";
        if (!isTask)
        {
            _taskItem = null;
            return;
        }

        _taskItem = item;
        var name = TaskNameOf(item);
        TaskOpHint.Text = "任务名：" + name + "\r\n" +
                          "· 禁用 / 启用是可逆的，随时能改回来\r\n" +
                          "· 改启动命令会先把原任务 XML 备份到数据目录\r\n" +
                          "· 删除前会先导出 XML 备份；删了任务就没了，需要重建";
    }

    /// <summary>
    /// 从条目里取出「任务计划里的任务名」。
    /// SourceKey 形如 \Microsoft\Windows\Foo 或 \Microsoft\Windows\Foo|com|{CLSID}，
    /// COM 处理器那一条把后缀切掉就是任务名。
    /// </summary>
    private static string TaskNameOf(TraceItem item)
    {
        var key = item.SourceKey ?? "";
        var cut = key.IndexOf("|com|", StringComparison.OrdinalIgnoreCase);
        return cut > 0 ? key[..cut] : key;
    }

    private async void OnTaskDisableClick(object sender, RoutedEventArgs e) => await RunTaskOpAsync("task.disable", "禁用");

    private async void OnTaskEnableClick(object sender, RoutedEventArgs e) => await RunTaskOpAsync("task.enable", "启用");

    private async void OnTaskDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_taskItem is null) return;
        var name = TaskNameOf(_taskItem);

        var ask = MessageBox.Show(
            "要删除这个计划任务吗？\r\n\r\n" + name +
            "\r\n\r\n· 删除前会先把任务 XML 导出到数据目录的 backups\r\n" +
            "· 删掉之后它就不会再自己启动了；需要的话可以用备份重建\r\n" +
            "· 这个动作不可逆（备份只是让你有据可查）\r\n\r\n" +
            "确定删除？",
            "删除计划任务", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (ask != MessageBoxResult.Yes) return;

        if (!await RunTaskOpAsync("task.delete", "删除")) return;   // 失败就别动列表

        // 删成功就把这一条从列表里摘掉，不重新扫（重扫要几秒，用户马上想做别的）
        if (_taskItem is not null)
        {
            var gone = _taskItem;
            _all.RemoveAll(r => ReferenceEquals(r.Item, gone) ||
                                (r.Item.SourceKey == gone.SourceKey && r.Item.Category == gone.Category));
            RefreshList();
            TaskOpPanel.Visibility = Visibility.Collapsed;
            _taskItem = null;
        }
    }

    private async void OnTaskEditClick(object sender, RoutedEventArgs e)
    {
        if (_taskItem is null) return;
        var name = TaskNameOf(_taskItem);
        var current = _taskItem.ExecutablePath ?? "";
        var args = _taskItem.Evidence.GetValueOrDefault("启动参数") ?? "";

        // 用一个简单输入框问新命令（WPF 没有内置 InputBox，这里造一个）
        var input = new TextBox
        {
            Text = (current + " " + args).Trim(),
            Margin = new Thickness(0, 8, 0, 0),
            MinWidth = 420,
        };
        var dialog = new Window
        {
            Title = "修改启动命令",
            Owner = Window.GetWindow(this),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height,
            Width = 470,
            ResizeMode = ResizeMode.NoResize,
            Background = (System.Windows.Media.Brush)FindResource("Card"),
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = "任务：" + name,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("Ink"),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "改成要启动的程序或命令（含参数）。留空会取消。",
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7,
        });
        panel.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var okBtn = new Button { Content = "保存修改", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        var cancelBtn = new Button { Content = "取消", MinWidth = 70 };
        string? newAction = null;
        okBtn.Click += (_, _) => { newAction = input.Text.Trim(); dialog.Close(); };
        cancelBtn.Click += (_, _) => dialog.Close();
        buttons.Children.Add(okBtn);
        buttons.Children.Add(cancelBtn);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.ShowDialog();

        if (string.IsNullOrWhiteSpace(newAction)) return;

        var confirm = MessageBox.Show(
            "确认把这条任务的启动命令改成：\r\n\r\n" + newAction + "\r\n\r\n" +
            "· 只改动作，触发条件与其它设置不动\r\n" +
            "· 修改前会把原任务 XML 备份到数据目录\r\n\r\n确定？",
            "修改启动命令", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        await RunTaskOpAsync("task.changeAction", "修改", newAction);
    }

    /// <summary>执行一个任务操作；返回「真的成功了」。响应 Ok 只代表 IPC 通了，执行结果看 payload.Ok。</summary>
    private async Task<bool> RunTaskOpAsync(string op, string verb, string? action = null)
    {
        if (_taskItem is null) return false;
        var name = TaskNameOf(_taskItem);
        TaskOpResult.Text = "正在" + verb + "：" + name + "…";

        var args = new Dictionary<string, string> { ["task"] = name };
        if (action is not null) args["action"] = action;

        var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.Elevate,
            new { op, args, note = verb + "计划任务 " + name }, 120_000);

        if (response is { Ok: true })
        {
            var payload = response.ReadPayload<ElevatePayload>();
            var success = payload?.Ok == true;
            TaskOpResult.Text = (success ? verb + "成功：" : verb + "失败：") +
                                (payload?.Message ?? "提权器没有给出结果");
            if (!success)
                MessageBox.Show(TaskOpResult.Text, "计划任务", MessageBoxButton.OK, MessageBoxImage.Warning);
            return success;
        }

        TaskOpResult.Text = verb + "失败：" + (response?.Error ?? "后台没有回应");
        MessageBox.Show(TaskOpResult.Text, "计划任务", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private sealed class ElevatePayload
    {
        /// <summary>提权器返回的执行结果（过去这里只读 Message，于是失败也被当成成功）。</summary>
        public bool Ok { get; set; }
        public string Message { get; set; } = "";
    }
}
