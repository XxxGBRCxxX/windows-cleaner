using System.Windows;
using System.Windows.Controls;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.UI.Services;
using WindowsCleaner.Worker.Revival;

namespace WindowsCleaner.UI.Views;

/// <summary>
/// 复活链检查页。自动填上一次关闭/卸载的目标，跑一次就把「谁还会把它拉回来」摆出来。
/// 报告生成即视为「用户已查看」——受控重置的解锁条件之一。
/// </summary>
public partial class RevivalView : UserControl
{
    private readonly MainWindow _shell;
    private RevivalReport? _report;

    public RevivalView(MainWindow shell)
    {
        InitializeComponent();
        _shell = shell;
    }

    public void OnActivated(object? arg)
    {
        if (arg is null) return;
        if (arg is string text && text.Length > 0)
        {
            TargetBox.Text = text;
        }
        else
        {
            var target = arg.GetType().GetProperty("target")?.GetValue(arg) as string;
            var paths = arg.GetType().GetProperty("paths")?.GetValue(arg) as List<string>;
            var names = arg.GetType().GetProperty("processNames")?.GetValue(arg) as List<string>;
            if (!string.IsNullOrWhiteSpace(target)) TargetBox.Text = target;
            if (paths is { Count: > 0 }) PathsBox.Text = string.Join("\r\n", paths);
            if (names is { Count: > 0 }) KeywordBox.Text = string.Join("\r\n", names);
        }
    }

    private async void OnScanClick(object sender, RoutedEventArgs e)
    {
        BtnScan.IsEnabled = false;
        try
        {
            SummaryText.Text = "正在逐项检查（计划任务、服务与驱动、启动项、WMI 订阅、进程）…";
            var keywords = SplitLines(KeywordBox.Text);
            var payload = new
            {
                target = TargetBox.Text,
                paths = SplitLines(PathsBox.Text),
                keywords,
                processNames = keywords,
                serviceNames = keywords,
                taskNames = keywords,
            };

            var report = await WorkerClient.CallTypedAsync<RevivalReport>(WorkerMethods.RevivalScan, payload, 300_000);
            if (report is null)
            {
                SummaryText.Text = "检查失败：Worker 没有回应。";
                return;
            }

            _report = report;
            FindingList.ItemsSource = report.Findings;
            SummaryText.Text = report.Summary;
            RevivedText.Text = report.RevivedProcesses.Count == 0
                ? ""
                : "又被拉起来的进程：\r\n· " + string.Join("\r\n· ", report.RevivedProcesses);
            ProbesText.Text = string.Join("\r\n", report.Probes.Select(p => "· " + p));
            if (report.Findings.Count > 0) FindingList.SelectedIndex = 0;
        }
        finally
        {
            BtnScan.IsEnabled = true;
        }
    }

    private static List<string> SplitLines(string? text) =>
        (text ?? "").Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void OnFindingSelected(object sender, SelectionChangedEventArgs e)
    {
        if (FindingList.SelectedItem is not RevivalFinding finding)
        {
            FindingTitle.Text = "";
            FindingSafety.Text = "";
            FindingIfNot.Text = "";
            FindingReasons.Text = "";
            return;
        }

        FindingTitle.Text = finding.Item.DisplayName + "（" + finding.Item.CategoryText + "）";
        FindingSafety.Text = (finding.SafeToDelete ? "✅ 可以安全清理：" : "⛔ 不建议动：") + finding.SafetyReason;
        FindingIfNot.Text = "不删会怎样：" + finding.IfNotDeleted;
        FindingReasons.Text = finding.Item.RiskReasons.Count > 0
            ? "判定理由：" + string.Join("；", finding.Item.RiskReasons)
            : "";
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (_report is null)
        {
            MessageBox.Show("还没有检查结果。先点「开始检查」。", "WindowsCleaner");
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "复活链检查-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".md",
            Filter = "Markdown (*.md)|*.md|文本 (*.txt)|*.txt",
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            System.IO.File.WriteAllText(dialog.FileName, _report.ToMarkdown());
            MessageBox.Show("已保存到：\n" + dialog.FileName, "WindowsCleaner");
        }
        catch (Exception ex)
        {
            MessageBox.Show("保存失败：" + ex.Message, "WindowsCleaner");
        }
    }
}
