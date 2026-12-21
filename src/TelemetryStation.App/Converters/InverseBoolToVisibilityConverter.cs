using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace TelemetryStation.App.Converters;

/// <summary>true → Collapsed，false → Visible。与内置的 BooleanToVisibilityConverter 相反。</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility v && v != Visibility.Visible;
}
