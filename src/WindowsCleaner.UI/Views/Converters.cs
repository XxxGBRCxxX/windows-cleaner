using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using WindowsCleaner.Core.Models;

namespace WindowsCleaner.UI.Views;

/// <summary>风险等级 → 颜色。UI 里唯一的颜色规则来源，别在 XAML 里散着写。</summary>
public sealed class RiskBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var level = value switch
        {
            RiskLevel r => r,
            string s when Enum.TryParse<RiskLevel>(s, out var parsed) => parsed,
            _ => RiskLevel.Info,
        };
        return level switch
        {
            RiskLevel.High => new SolidColorBrush(Color.FromRgb(0xC0, 0x39, 0x2B)),
            RiskLevel.Medium => new SolidColorBrush(Color.FromRgb(0xC9, 0x7A, 0x00)),
            RiskLevel.Low => new SolidColorBrush(Color.FromRgb(0x2C, 0x7A, 0x46)),
            _ => new SolidColorBrush(Color.FromRgb(0x6B, 0x76, 0x84)),
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>空字符串 → Collapsed，非空 → Visible（少量地方懒得写 Style）。</summary>
public sealed class TextToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>bool → Visibility（true 显示）。</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
