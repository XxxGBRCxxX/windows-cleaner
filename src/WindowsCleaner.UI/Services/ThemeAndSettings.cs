using System.IO;
using System.Windows;
using System.Windows.Media;
using WindowsCleaner.Core.Json;
using WindowsCleaner.Core.Logging;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;
using Microsoft.Win32;

namespace WindowsCleaner.UI.Services;

/// <summary>主题选项。</summary>
public enum ThemeMode
{
    System,
    Light,
    Dark,
}

/// <summary>
/// 界面设置（落盘，下次启动生效）。
/// 目前只有两项：通俗语言（默认开）、日间/夜间/跟随系统。
/// </summary>
public sealed class AppSettings
{
    public bool PlainLanguage { get; set; } = true;

    public ThemeMode Theme { get; set; } = ThemeMode.System;

    /// <summary>默认管理员模式：启动时请求管理员权限（标准用户账户会自动跳过）。</summary>
    public bool AutoElevate { get; set; } = true;

    /// <summary>「加入群聊」弹窗是否已经弹过（首次启动弹一次）。</summary>
    public bool GroupInviteShown { get; set; }

    /// <summary>用户勾了「以后启动不再自动弹出」。</summary>
    public bool GroupInviteSuppressed { get; set; }
}

public static class AppSettingsStore
{
    private static AppSettings? _current;
    private static string FilePath => Path.Combine(AppPaths.Root, "settings.json");

    /// <summary>设置变了（主题切换、通俗语言开关）：界面据此刷新。</summary>
    public static event Action? Changed;

    public static AppSettings Current
    {
        get
        {
            if (_current is not null) return _current;
            _current = JsonUtil.ReadFile<AppSettings>(FilePath) ?? new AppSettings();
            // 落到运行期的纯逻辑开关上（Worker 侧用同一份判断，但环境变量优先）。
            PlainLanguage.Enabled = _current.PlainLanguage;
            return _current;
        }
    }

    public static void SetPlainLanguage(bool enabled)
    {
        Current.PlainLanguage = enabled;
        PlainLanguage.Enabled = enabled;
        Save();
        Changed?.Invoke();
    }

    public static void SetGroupInviteShown(bool shown, bool suppressed)
    {
        Current.GroupInviteShown = shown;
        Current.GroupInviteSuppressed = suppressed;
        Save();
    }

    /// <summary>设置页点「加入群聊」时强制重置标记，让弹窗下次还能出。</summary>
    public static void ResetGroupInvite()
    {
        Current.GroupInviteShown = false;
        Current.GroupInviteSuppressed = false;
        Save();
    }

    public static void SetAutoElevate(bool enabled)
    {
        Current.AutoElevate = enabled;
        Save();
        Changed?.Invoke();
    }

    public static void SetTheme(ThemeMode mode)
    {
        Current.Theme = mode;
        Save();
        ThemeManager.Apply(mode);
        Changed?.Invoke();
    }

    private static void Save()
    {
        try
        {
            AppPaths.EnsureAll();
            JsonUtil.WriteAtomic(FilePath, Current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ActivityLog.Warn("ui", "设置落盘失败：" + ex.Message);
        }
    }
}

/// <summary>
/// 日间 / 夜间主题。
///
/// 做法：**改画刷的颜色本身**（Application.Resources 里那几个 SolidColorBrush 是共享实例），
/// 这样所有用 StaticResource 引到它们的地方会自动跟着变，不用把整个 XAML 改成 DynamicResource。
/// 万一某个画刷被 WPF 冻结了（改不了色），就换一个新画刷并重建视图——退化方案，但不会白屏。
/// </summary>
public static class ThemeManager
{
    /// <summary>主题切换完成后触发（窗口自己决定要不要重建视图）。</summary>
    public static event Action? Applied;

    public static bool IsDark { get; private set; }

    private static readonly Dictionary<string, (string Light, string Dark)> Palette = new()
    {
        ["Canvas"] = ("#F5F7FA", "#12161C"),
        ["Card"] = ("#FFFFFF", "#1B2129"),
        ["Line"] = ("#E2E6EC", "#2B333F"),
        ["Ink"] = ("#1B1F24", "#E7EBF2"),
        ["InkSoft"] = ("#5A6472", "#96A2B4"),
        ["Accent"] = ("#1769E0", "#5B9CFF"),
        ["AccentSoft"] = ("#E8F0FC", "#1C2A3F"),
        ["High"] = ("#C0392B", "#E4695A"),
        ["Medium"] = ("#C97A00", "#E3A33F"),
        ["Low"] = ("#2C7A46", "#57B886"),
        ["Info"] = ("#6B7684", "#8D99A8"),
        ["WarnBg"] = ("#FFF8E6", "#2A2416"),
        ["WarnBorder"] = ("#F0D9A0", "#4A3D1E"),
        ["WarnText"] = ("#7A5B00", "#EACB8C"),
        ["DangerBg"] = ("#FFF6F5", "#2B1B19"),
        ["DangerBorder"] = ("#F0C9C4", "#4B2A25"),
        ["DangerText"] = ("#8C2A20", "#EE9C92"),
        ["HoverBg"] = ("#F0F3F8", "#232B36"),
        ["ReadOnlyBg"] = ("#FBFCFE", "#151A21"),
        ["Gold"] = ("#B06608", "#E7A23C"),
        ["GoldBg"] = ("#FFF1D6", "#2E2413"),
        ["GoldText"] = ("#8A5306", "#F0C078"),
    };

    public static void Apply(ThemeMode mode)
    {
        var dark = mode switch
        {
            ThemeMode.Dark => true,
            ThemeMode.Light => false,
            _ => IsSystemDark(),
        };
        IsDark = dark;

        var resources = Application.Current?.Resources;
        if (resources is null) return;

        var rebuilt = false;
        foreach (var (key, (light, darkHex)) in Palette)
        {
            var color = (Color)ColorConverter.ConvertFromString(dark ? darkHex : light);
            if (resources[key] is SolidColorBrush brush)
            {
                if (!brush.IsFrozen)
                {
                    brush.Color = color;
                    continue;
                }
                // 冻结的画刷改不了：换一个（引到它的元素不会更新，所以要重建视图）
                resources[key] = new SolidColorBrush(color);
                rebuilt = true;
                continue;
            }
            resources[key] = new SolidColorBrush(color);
        }

        // 系统标题栏也跟着变（WPF 不会自动适配深色标题栏）
        ApplyWindowChrome(dark);

        ApplySystemSelectionColors(resources);

        ActivityLog.Info("ui", "主题切换：" + (dark ? "夜间" : "日间") + (rebuilt ? "（画刷被冻结，已重建资源）" : ""));
        Applied?.Invoke();
    }

    /// <summary>
    /// 覆盖 WPF 默认模板用的「系统高亮色」。
    ///
    /// 不改这四个键的话，暗色主题下会出现「选中行是白字 + 浅灰底」——
    /// 因为 ListViewItem / ListBoxItem / ComboBoxItem / TextBox 的选中底色默认取
    /// SystemColors.HighlightBrush，文字取 HighlightTextBrush，而系统高亮色是给浅色界面准备的。
    /// 这里是唯一能一次覆盖所有控件的地方。
    /// </summary>
    private static void ApplySystemSelectionColors(ResourceDictionary resources)
    {
        void Put(object key, string paletteKey)
        {
            if (resources[paletteKey] is SolidColorBrush source)
            {
                resources[key] = new SolidColorBrush(source.Color);
            }
        }

        Put(SystemColors.HighlightBrushKey, "AccentSoft");
        Put(SystemColors.HighlightTextBrushKey, "Ink");
        Put(SystemColors.InactiveSelectionHighlightBrushKey, "HoverBg");
        Put(SystemColors.InactiveSelectionHighlightTextBrushKey, "Ink");
    }

    private static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>让窗口的非客户区（标题栏、边框）跟随深色，否则夜间模式顶上会有一条亮边。</summary>
    /// <summary>窗口显示之后再刷一次非客户区颜色（标题栏）。</summary>
    public static void RefreshWindowChrome() => ApplyWindowChrome(IsDark);

    private static void ApplyWindowChrome(bool dark)
    {
        try
        {
            if (Application.Current is null) return;
            foreach (Window window in Application.Current.Windows)
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                if (handle == IntPtr.Zero) continue;
                var enabled = dark ? 1 : 0;
                // DwmSetWindowAttribute(20 = DWMWA_USE_IMMERSIVE_DARK_MODE)
                DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
            }
        }
        catch (Exception)
        {
            // 老系统不支持就算了，标题栏保持默认。
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
