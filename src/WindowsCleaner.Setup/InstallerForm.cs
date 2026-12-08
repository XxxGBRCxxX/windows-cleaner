using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindowsCleaner.Setup
{
    /// <summary>
    /// 安装/卸载界面。只做「收集选择 → 调 Program 的安装逻辑 → 如实显示结果」，
    /// 不在这里写任何文件（失败原因由 Program 返回原文，避免两处各说一套）。
    /// </summary>
    internal sealed class InstallerForm : Form
    {
        private readonly bool _uninstallMode;

        private readonly TextBox _path = new TextBox { BorderStyle = BorderStyle.FixedSingle, Width = 360 };
        private readonly Button _browse = new Button { Text = "浏览…", Width = 72, Height = 26 };
        private readonly CheckBox _desktop = new CheckBox { Text = "创建桌面快捷方式", Checked = true, AutoSize = true };
        private readonly CheckBox _startMenu = new CheckBox { Text = "创建开始菜单快捷方式", Checked = true, AutoSize = true };
        private readonly CheckBox _autoStart = new CheckBox { Text = "开机自动启动", Checked = false, AutoSize = true };
        private readonly CheckBox _launch = new CheckBox { Text = "安装完成后立即运行", Checked = true, AutoSize = true };
        private readonly CheckBox _keepData = new CheckBox { Text = "同时删除日志、备份与解包缓存", Checked = false, AutoSize = true };
        private readonly ProgressBar _progress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 10 };
        private readonly Label _status = new Label { Text = "准备就绪。", AutoSize = false, Height = 40 };
        private readonly Button _primary = new Button { Width = 110, Height = 34 };
        private readonly Button _cancel = new Button { Text = "取消", Width = 90, Height = 34, DialogResult = DialogResult.Cancel };

        public InstallerForm(bool uninstallMode, string targetDir)
        {
            _uninstallMode = uninstallMode;

            Text = uninstallMode ? "WindowsCleaner 卸载" : "WindowsCleaner 安装程序";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(500, uninstallMode ? 360 : 430);
            Font = new Font("Microsoft YaHei UI", 9.5f);
            BackColor = Color.FromArgb(247, 248, 251);
            AutoScaleMode = AutoScaleMode.Dpi;

            var title = new Label
            {
                Text = uninstallMode ? "卸载 WindowsCleaner" : "WindowsCleaner",
                Font = new Font("Microsoft YaHei UI", 22f, FontStyle.Bold),
                ForeColor = Color.FromArgb(28, 33, 44),
                AutoSize = true,
                Location = new Point(26, 18)
            };

            var sub = new Label
            {
                Text = uninstallMode
                    ? "先看清弹窗是谁弹的，再决定清不清 —— 卸载会结束正在运行的实例"
                    : "弹窗溯源 · 持久化扫描 · 进程关系 · 卸载引导 · 复活链检查",
                ForeColor = Color.FromArgb(96, 104, 120),
                AutoSize = true,
                Location = new Point(28, 64)
            };

            var pathLabel = new Label
            {
                Text = uninstallMode ? "安装位置" : "安装位置（默认仅当前用户，不需要管理员）",
                ForeColor = Color.FromArgb(96, 104, 120),
                AutoSize = true,
                Location = new Point(28, 98)
            };

            _path.Text = targetDir;
            _path.Location = new Point(30, 120);

            _browse.Location = new Point(396, 119);
            _browse.FlatStyle = FlatStyle.Flat;

            var existing = Program.FindExistingInstall();
            var hint = new Label
            {
                Text = existing == null
                    ? (uninstallMode ? "没有检测到已安装的 WindowsCleaner。" : "这是第一次安装。")
                    : "检测到已安装：" + existing + (uninstallMode ? "" : "　本次将覆盖升级。"),
                ForeColor = existing == null ? Color.FromArgb(120, 128, 144) : Color.FromArgb(190, 120, 40),
                AutoSize = false,
                Size = new Size(442, 34),
                Location = new Point(28, 146)
            };

            _desktop.Location = new Point(32, 184);
            _startMenu.Location = new Point(32, 210);
            _autoStart.Location = new Point(32, 236);
            _launch.Location = new Point(250, 184);
            _keepData.Location = new Point(32, 184);

            var tip = new Label
            {
                Text = uninstallMode
                    ? "卸载会删除安装目录与快捷方式；日志/备份默认保留在 %LOCALAPPDATA%\\WindowsCleaner。"
                    : "三个进程（界面 / 后台 / 提权器）都在安装目录里，卸载项会出现在「设置 → 应用」里。",
                ForeColor = Color.FromArgb(120, 128, 144),
                AutoSize = false,
                Size = new Size(440, 40),
                Location = new Point(30, uninstallMode ? 220 : 268)
            };

            _progress.Location = new Point(30, uninstallMode ? 270 : 318);
            _progress.Width = 440;

            _status.Location = new Point(30, uninstallMode ? 286 : 334);
            _status.Width = 440;
            _status.ForeColor = Color.FromArgb(96, 104, 120);

            _primary.Text = uninstallMode ? "卸载" : "安装";
            _primary.Location = new Point(264, uninstallMode ? 320 : 386);
            _primary.BackColor = uninstallMode ? Color.FromArgb(214, 69, 69) : Color.FromArgb(47, 107, 246);
            _primary.ForeColor = Color.White;
            _primary.FlatStyle = FlatStyle.Flat;
            _primary.FlatAppearance.BorderSize = 0;
            _primary.Click += async (_, _) => await RunAsync();

            _cancel.Location = new Point(382, uninstallMode ? 320 : 386);
            _cancel.FlatStyle = FlatStyle.Flat;

            Controls.AddRange(new Control[]
            {
                title, sub, pathLabel, _path, _browse, hint, tip, _progress, _status, _primary, _cancel
            });

            if (uninstallMode)
            {
                Controls.Add(_keepData);
            }
            else
            {
                Controls.AddRange(new Control[] { _desktop, _startMenu, _autoStart, _launch });
            }

            _browse.Click += (_, _) =>
            {
                using var dlg = new FolderBrowserDialog
                {
                    Description = "选择 WindowsCleaner 安装目录",
                    SelectedPath = _path.Text
                };
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    _path.Text = Path.Combine(dlg.SelectedPath, Program.AppName);
            };

            // 卸载模式下路径框只读：卸载目标必须是真正装过的那一份
            _path.ReadOnly = uninstallMode;
            _browse.Enabled = !uninstallMode;

            CancelButton = _cancel;
        }

        private async Task RunAsync()
        {
            _primary.Enabled = false;
            _cancel.Enabled = false;

            var dir = _path.Text.Trim();
            if (string.IsNullOrWhiteSpace(dir))
            {
                _status.Text = "请先指定安装位置。";
                _primary.Enabled = true;
                _cancel.Enabled = true;
                return;
            }

            if (_uninstallMode)
            {
                _status.Text = "正在结束正在运行的实例…";
                _progress.Value = 30;
                var (ok, message) = await Task.Run(() => Program.Uninstall(dir, keepUserData: !_keepData.Checked));
                _progress.Value = ok ? 100 : 0;
                _status.Text = (ok ? "已安排卸载：" : "卸载失败：") + message;
                MessageBox.Show(this,
                    ok
                        ? "卸载完成。\n\n安装目录已删除（或已排在 3 秒后删除）：\n" + message
                        : "卸载没有完成：\n\n" + message,
                    "WindowsCleaner", MessageBoxButtons.OK,
                    ok ? MessageBoxIcon.Information : MessageBoxIcon.Error);
                Close();
                return;
            }

            _status.Text = "正在结束旧版进程并解压文件…";
            _progress.Value = 20;

            var (installed, msg) = await Task.Run(() =>
                Program.Install(dir, _desktop.Checked, _startMenu.Checked, _autoStart.Checked, _launch.Checked));

            if (!installed)
            {
                _progress.Value = 0;
                _status.Text = "安装失败：" + msg;
                _primary.Enabled = true;
                _cancel.Enabled = true;
                MessageBox.Show(this, "安装失败：\n\n" + msg, "WindowsCleaner",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            _progress.Value = 100;
            _status.Text = "已安装到：" + msg;
            MessageBox.Show(this,
                "安装完成。\n\n位置：" + msg +
                "\n\n提示：第一次启动时，启动器会把应用解包到 %LOCALAPPDATA%\\WindowsCleaner\\app\\，之后启动更快。",
                "WindowsCleaner", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }
    }
}
