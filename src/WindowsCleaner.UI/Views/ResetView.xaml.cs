using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using WindowsCleaner.Core.Ipc;
using WindowsCleaner.UI.Services;
using WindowsCleaner.Worker.Reset;
using System.IO;

namespace WindowsCleaner.UI.Views;

/// <summary>
/// 受控重置页。这里做的每一件事都是「解释 + 引导」：
/// 不解锁就不给入口，不给入口就没有误点，备份清单只生成不复制。
/// </summary>
public partial class ResetView : UserControl
{
    private const string ConfirmPhrase = "我已备份";

    private readonly MainWindow _shell;
    private ResetReadiness? _readiness;
    private bool _checklistMade;
    private string _checklistDir = "";

    public ResetView(MainWindow shell)
    {
        InitializeComponent();
        _shell = shell;
    }

    public void OnActivated(object? arg) => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        GateTitle.Text = "正在判定解锁条件…";
        var readiness = await WorkerClient.CallTypedAsync<ResetReadiness>(WorkerMethods.ResetReadiness, null, 30_000);
        if (readiness is null)
        {
            GateTitle.Text = "判定失败：Worker 没有回应。";
            return;
        }

        _readiness = readiness;
        GateTitle.Text = readiness.IsUnlocked ? "✅ 三个条件都满足了" : "⛔ 还不能进入受控重置";
        GateText.Text = readiness.ExplainText;
        BlockerList.ItemsSource = readiness.Blockers;
        BtnWinRE.IsEnabled = readiness.IsUnlocked && _checklistMade && PhraseBox.Text.Trim() == ConfirmPhrase;
        StatusLine.Text = readiness.IsUnlocked
            ? "解锁了也要按顺序来：先生成备份清单、逐项备份，再进重置入口。"
            : "缺的每一条都写了怎么补；点右上角「重新判定」可以随时刷新。";
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnChecklistClick(object sender, RoutedEventArgs e)
    {
        BtnChecklist.IsEnabled = false;
        try
        {
            ChecklistText.Text = "正在扫目录、算大小…（只列清单，不复制任何文件）";
            var response = await WorkerClient.CallWithRetryAsync(WorkerMethods.ResetChecklist, null, 240_000);
            var payload = response?.ReadPayload<ChecklistPayload>();
            if (payload?.Checklist is null)
            {
                ChecklistText.Text = "生成失败：" + (response?.Error ?? "Worker 没有回应");
                return;
            }

            var checklist = payload.Checklist;
            var total = checklist.Items.Sum(i => i.SizeBytes ?? 0);
            ChecklistText.Text =
                $"清单已生成：{checklist.Items.Count(i => i.Exists)} 个存在的目录，粗算 {BackupItem.Human(total)}；" +
                $"另外列出 {checklist.InstalledApps.Count} 个已安装程序。\r\n" +
                "Markdown：" + payload.MarkdownPath + "\r\n纯文本：" + payload.TextPath;
            _checklistMade = true;
            _checklistDir = Path.GetDirectoryName(payload.MarkdownPath) ?? "";
            BtnOpenChecklist.IsEnabled = _checklistDir.Length > 0;
            BtnWinRE.IsEnabled = _readiness?.IsUnlocked == true && PhraseBox.Text.Trim() == ConfirmPhrase;
        }
        finally
        {
            BtnChecklist.IsEnabled = true;
        }
    }

    private void OnOpenChecklistClick(object sender, RoutedEventArgs e)
    {
        if (_checklistDir.Length == 0) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = "\"" + _checklistDir + "\"", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打不开文件夹：" + ex.Message, "WindowsCleaner");
        }
    }

    private void OnPhraseChanged(object sender, TextChangedEventArgs e)
    {
        var ok = PhraseBox.Text.Trim() == ConfirmPhrase;
        BtnWinRE.IsEnabled = ok && _checklistMade && _readiness?.IsUnlocked == true;
    }

    private void OnOpenRecoveryClick(object sender, RoutedEventArgs e)
    {
        // 只打开 Windows 自己的恢复设置页，本工具不执行任何重置动作。
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "ms-settings:recovery", UseShellExecute = true });
            StatusLine.Text = "已打开「设置 → 恢复」。请在系统界面里选择重置方式；「保留我的文件」也会移除应用与驱动。";
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开设置失败：" + ex.Message + "\n可以手动打开：设置 → 系统 → 恢复", "WindowsCleaner");
        }
    }

    private void OnWinReClick(object sender, RoutedEventArgs e)
    {
        if (_readiness?.IsUnlocked != true)
        {
            MessageBox.Show("还没有解锁受控重置。请先满足上面列出的条件。", "WindowsCleaner");
            return;
        }
        if (!_checklistMade)
        {
            MessageBox.Show("请先生成并逐项完成备份清单。", "WindowsCleaner");
            return;
        }
        if (PhraseBox.Text.Trim() != ConfirmPhrase)
        {
            MessageBox.Show("确认短语不正确。请输入「我已备份」。", "WindowsCleaner");
            return;
        }

        var confirm = MessageBox.Show(
            "这会立刻重启电脑并进入「恢复环境」（WinRE）。\r\n\r\n" +
            "· 请先保存所有工作\r\n" +
            "· 重启后请选择「疑难解答 → 重置此电脑」并自己确认\r\n" +
            "· 本工具不会执行格式化或镜像写入\r\n\r\n" +
            "确定现在重启吗？（60 秒内可以运行 shutdown /a 取消）",
            "进入恢复环境", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "shutdown.exe",
                Arguments = "/r /o /t 60 /c \"进入恢复环境（由WindowsCleaner发起）\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            StatusLine.Text = "已提交：60 秒后重启进入恢复环境。要取消请立刻在命令行运行 shutdown /a。";
            WindowsCleaner.Core.Logging.ActivityLog.Audit("reset", "用户确认后发起重启进入恢复环境");
        }
        catch (Exception ex)
        {
            MessageBox.Show("发起重启失败：" + ex.Message, "WindowsCleaner");
        }
    }

    private sealed class ChecklistPayload
    {
        public BackupChecklist? Checklist { get; set; }

        public string MarkdownPath { get; set; } = "";

        public string TextPath { get; set; } = "";
    }
}
