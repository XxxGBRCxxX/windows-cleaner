using System.Windows;
using System.Windows.Controls;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;
using WindowsCleaner.Core.Win32;
using WindowsCleaner.UI.Services;

namespace WindowsCleaner.UI.Views;

/// <summary>设置页：说话方式（通俗语言）、外观（日夜）、两张对照表、关于。</summary>
public partial class SettingsView : UserControl
{
    private bool _loading = true;

    public SettingsView(MainWindow shell)
    {
        InitializeComponent();
        _ = shell;

        PlainCheck.IsChecked = AppSettingsStore.Current.PlainLanguage;
        AutoElevateCheck.IsChecked = AppSettingsStore.Current.AutoElevate;
        switch (AppSettingsStore.Current.Theme)
        {
            case ThemeMode.Dark: ThemeDark.IsChecked = true; break;
            case ThemeMode.Light: ThemeLight.IsChecked = true; break;
            default: ThemeSystem.IsChecked = true; break;
        }

        GlossaryList.ItemsSource = PlainLanguage.Glossary()
            .Select(g => new { g.Tech, g.Plain })
            .ToList();

        KindFilter.Items.Add(new ComboBoxItem { Content = "全部类别", Tag = null });
        foreach (var (category, _) in KnownProcesses.ByCategory())
        {
            KindFilter.Items.Add(new ComboBoxItem { Content = category, Tag = category });
        }
        KindFilter.SelectedIndex = 0;

        AboutText.Text = "WindowsCleaner " + (WorkerClient.Version.Length > 0 ? WorkerClient.Version : WindowsCleaner.Core.Util.AppVersion.Current) +
                         "　·　当前身份：" + Token.DescribeElevation() +
                         "\r\n设计原则：只报告不自动处置；删除前先备份；说不清的地方就说不清。";
        PathsText.Text = "数据目录：" + AppPaths.Root +
                         "\r\n日志目录：" + AppPaths.LogsDir +
                         "\r\n备份目录：" + AppPaths.BackupsDir;

        _loading = false;
        UpdatePlainState();
    }

    private void OnPlainChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enabled = PlainCheck.IsChecked == true;
        AppSettingsStore.SetPlainLanguage(enabled);
        UpdatePlainState();
    }

    private void UpdatePlainState()
    {
        PlainStateText.Text = PlainLanguage.Enabled
            ? "现在是通俗模式：解释性文字会说人话，技术词可到下面的对照表查。"
            : "现在是专业模式：界面使用专业术语（注册表启动项 / WMI 订阅 / TaskCache…）。";
    }

    private void OnAutoElevateChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enabled = AutoElevateCheck.IsChecked == true;
        AppSettingsStore.SetAutoElevate(enabled);
        PlainStateText.Text = enabled
            ? "启动时请求管理员权限：下次打开会弹一次 UAC（标准用户账户会自动跳过）。"
            : "启动时不再请求管理员权限：深度检查会少查一部分，需要时点顶栏的盾牌按钮。";
    }

    private void OnJoinGroupClick(object sender, RoutedEventArgs e) => App.ShowGroupInviteNow();

    private void OnThemeChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var mode = ThemeDark.IsChecked == true ? ThemeMode.Dark
            : ThemeLight.IsChecked == true ? ThemeMode.Light
            : ThemeMode.System;
        AppSettingsStore.SetTheme(mode);
    }

    private void OnKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KindFilter.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        var category = item.Tag as string;
        var groups = KnownProcesses.ByCategory();
        var rows = groups
            .Where(g => category is null || g.Category == category)
            .SelectMany(g => g.Items.Select(i => new { i.Exe, i.Friendly }))
            .ToList();
        KnownList.ItemsSource = rows;
    }
}
