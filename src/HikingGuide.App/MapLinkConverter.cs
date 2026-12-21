using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Data;
using HikingGuide.Application.Maps;

namespace HikingGuide.App;

public sealed class MapLinkConverter : IValueConverter
{
    internal static (string Link, string Servers) Split(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return ("", "");
        var link = Regex.Replace(raw, @"\{switch:[^{}]*\}", "{$$s}", RegexOptions.IgnoreCase);
        if (!link.Contains("{$s}", StringComparison.OrdinalIgnoreCase)) return (raw, "");
        try { return (link, string.Join(",", MapTileTemplateParser.Parse(raw).ServerTokens)); }
        catch (ArgumentException) { return (raw, ""); }
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var parts = Split(value as string ?? "");
        return parameter as string == "servers" ? parts.Servers : parts.Link;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
