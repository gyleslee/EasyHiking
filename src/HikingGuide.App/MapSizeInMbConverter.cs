using System.Globalization;
using System.Windows.Data;

namespace HikingGuide.App;

public sealed class MapSizeInMbConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is long bytes && bytes > 0 ? (bytes / 1048576d).ToString("N2", culture) : "—";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
