using System.Globalization;
using System.Windows;
using System.Windows.Data;
using HomePodCast.Core.Discovery;

namespace HomePodCast.App.Converters;

/// <summary>bool → Visibility。ConverterParameter 传 "invert" 取反。</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool b = value is true;
        if (parameter is string s && s.Equals("invert", StringComparison.OrdinalIgnoreCase)) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>非 null → true。用于「选中了设备才允许点连接」。</summary>
public sealed class NotNullConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not null;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool 取反。</summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// <summary>字符串为空 → Collapsed。用于「有错误话术才显示那条红字」。</summary>
public sealed class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// 设备图标类别 → 是否匹配某一类（ConverterParameter 是类别名）。
/// 用 DataTrigger 也能做，但设备卡里要判四种形状，写成转换器省一半 XAML。
/// </summary>
public sealed class IconKindMatchConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not DeviceIconKind k || parameter is not string want) return Visibility.Collapsed;
        bool match = want switch
        {
            "Round" => k is DeviceIconKind.HomePod or DeviceIconKind.HomePodMini,
            "Box" => k is DeviceIconKind.AppleTv or DeviceIconKind.AirPortExpress or DeviceIconKind.Mac,
            _ => k is DeviceIconKind.Unknown or DeviceIconKind.ThirdPartySpeaker,
        };
        return match ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
