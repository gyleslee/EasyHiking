using System.Globalization;

namespace HikingGuide.App;

internal static class CoordinateDisplay
{
    public static string Latitude(double value) => Format(value, "N", "S");
    public static string Longitude(double value) => Format(value, "E", "W");
    public static string Pair(double latitude, double longitude) => $"{Latitude(latitude)}  {Longitude(longitude)}";
    private static string Format(double value, string positive, string negative) =>
        $"{Math.Abs(value).ToString("F6", CultureInfo.InvariantCulture)}°{(value < 0 ? negative : positive)}";
}
