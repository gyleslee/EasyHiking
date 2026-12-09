using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace HikingGuide.Infrastructure.Maps.Themes;

/// <summary>Thresholds from the tag mapping used by the Locus MAP converter.</summary>
internal static class LocusMapDisplayProfile
{
    internal const int PathMinimumZoom = 12;
    internal const int ProvinceMinimumZoom = 4;
    internal const int CityMinimumZoom = 5;
    internal const int CountyMinimumZoom = 6;
    internal const int TownMinimumZoom = 7;
    internal const int VillageMinimumZoom = 8;
    internal const string ZoomField = "easyhiking:locus_zoom";
    internal const string ClosedField = "easyhiking:closed";
    internal static bool IsSymbolWayKey(string key) => key is
        "aeroway" or "aerialway" or "amenity" or "barrier" or "emergency" or
        "historic" or "man_made" or "military" or "office" or "power" or
        "shop" or "sport" or "tourism";
    private sealed record Rule(string Key, string Value, int Zoom, (string Key, string Value)[] Overrides);
    private static readonly (Rule[] Points, Rule[] Ways, int DefaultZoom, Dictionary<(string, string), string[]> Aliases) Mapping = Load();

    private static readonly Dictionary<string, Rule[]> PointRules = Index(Mapping.Points);
    private static readonly Dictionary<string, Rule[]> WayRules = Index(Mapping.Ways);
    private static Dictionary<string, Rule[]> Index(Rule[] rules) =>
        rules.GroupBy(rule => rule.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);

    internal static readonly int[] Thresholds = Mapping.Points.Concat(Mapping.Ways).Select(rule => rule.Zoom)
        .Concat([ProvinceMinimumZoom, CityMinimumZoom, CountyMinimumZoom, TownMinimumZoom, VillageMinimumZoom,
            10, 12, 14, Mapping.DefaultZoom]).Where(zoom => zoom is >= 0 and < 24).Distinct().Order().ToArray();

    private static (Rule[] Points, Rule[] Ways, int DefaultZoom, Dictionary<(string, string), string[]> Aliases) Load()
    {
        using var stream = typeof(LocusMapDisplayProfile).Assembly.GetManifestResourceStream("LocusMapTagMapping.xml")
            ?? throw new InvalidOperationException("缺少 Locus 地图转换配置。");
        var root = XDocument.Load(stream).Root!;
        var ns = root.Name.Namespace;
        int defaultZoom = (int?)root.Attribute("default-zoom-appear") ?? 16;
        Rule[] Read(string section) => root.Elements(ns + section).Elements(ns + "osm-tag")
            .Where(tag => (string?)tag.Attribute("enabled") != "false" && (string?)tag.Attribute("renderable") != "false")
            .SelectMany(tag =>
            {
                string key = (string)tag.Attribute("key")!;
                string value = (string)tag.Attribute("value")!;
                var aliases = ((string?)tag.Attribute("equivalent-values") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var overrides = tag.Elements(ns + "zoom-override")
                    .Select(item => ((string)item.Attribute("key")!, (string)item.Attribute("value")!)).ToArray();
                int zoom = (section, key, value) switch
                {
                    ("ways", "highway", "path") => PathMinimumZoom,
                    _ => (int?)tag.Attribute("zoom-appear") ?? defaultZoom
                };
                return aliases.Prepend(value).Select(label => new Rule(key, label, zoom, overrides));
            }).ToArray();
        var aliases = root.Elements().Elements(ns + "osm-tag")
            .Where(tag => (string?)tag.Attribute("enabled") != "false" && tag.Attribute("equivalent-values") is not null)
            .SelectMany(tag =>
            {
                string key = (string)tag.Attribute("key")!;
                string value = (string)tag.Attribute("value")!;
                var group = ((string)tag.Attribute("equivalent-values")!)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Prepend(value).Distinct().ToArray();
                return group.Select(alias => (Key: (key, alias), Values: group));
            })
            .GroupBy(item => item.Key)
            .ToDictionary(group => group.Key, group => group.SelectMany(item => item.Values).Distinct().ToArray());
        return (Read("pois"), Read("ways"), defaultZoom, aliases);
    }

    internal static IEnumerable<string> EquivalentValues(string key, string value) =>
        Mapping.Aliases.TryGetValue((key, value), out var aliases) ? aliases : [value];

    internal static int MinimumZoom(string layer, JsonElement properties, bool point)
    {
        string? Tag(string key) => properties.TryGetProperty(key, out var value) ? value.ToString() : null;
        if (layer == "city_admin_labels") return CityMinimumZoom;
        // Locus joins consecutive route members into a separate line for pathText.
        // Treating that line as a stroke would draw its independently simplified geometry.
        if (layer == "routes" && Tag("route_label_hiking") == "yes" && Tag("highway") is null) return 24;
        if (layer == "routes" &&
            (Tag("route") is "hiking" or "foot" or "walking" || Tag("route_hiking") == "yes"))
            return 10; // The Locus outdoor theme starts drawing the preprocessed hiking relations at Z10.
        if (layer == "contours") return 12;
        if (layer == "boundaries" && Tag("boundary") == "administrative")
            return Tag("admin_level") switch
            {
                "1" or "2" or "3" => 4,
                "4" => ProvinceMinimumZoom,
                "5" => CityMinimumZoom,
                "6" or "7" => CountyMinimumZoom,
                "8" or "9" => TownMinimumZoom,
                "10" => VillageMinimumZoom,
                _ => 24
            };
        var rules = point ? PointRules : WayRules;
        var matched = new List<Rule>();
        foreach (var property in properties.EnumerateObject())
        {
            if (layer == "places" && property.Name != "place" ||
                layer == "roads" && property.Name is not ("highway" or "railway" or "tracknet") ||
                !rules.TryGetValue(property.Name, out var candidates)) continue;
            var value = property.Value.ToString();
            foreach (var rule in candidates)
                if (rule.Value is "*" or "%s" || rule.Value == value) matched.Add(rule);
        }
        if (matched.Count == 0) return Mapping.DefaultZoom;
        if (matched.Count == 1) return matched[0].Zoom;
        var overridden = matched.SelectMany(rule => rule.Overrides).ToHashSet();
        return matched.Where(rule => !overridden.Contains((rule.Key, rule.Value)))
            .Select(rule => rule.Zoom).DefaultIfEmpty(Mapping.DefaultZoom).Min();
    }

    internal static string Query(string geometry, bool points, int zoom, Func<string, bool> include, string suffix = "")
    {
        var rules = points ? Mapping.Points : Mapping.Ways;
        return string.Join(",", rules.Where(rule => rule.Zoom <= zoom && include(rule.Key))
            .GroupBy(rule => rule.Key).Select(group =>
            {
                string Clause(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                var names = group.Select(rule => rule.Value).Distinct().ToArray();
                var tag = Clause(group.Key);
                var condition = names.Any(value => value is "*" or "%s")
                    ? tag : tag + "=" + string.Join(",", names.Select(Clause));
                return $"{geometry}[{condition}]{suffix}";
            }));
    }
}
