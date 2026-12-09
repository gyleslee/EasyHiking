using System.Text.Json;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace HikingGuide.Infrastructure.Maps.Themes;

public sealed record ThemeFeatureKind(string Source, string Key, string Value, string Name, string Group, string Geometry)
{
    public string BaseId => $"{Source}:{Key}:{Value}";
    public string Id => Tags.Count == 0 ? BaseId : BaseId + ":" +
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Tags)));
    public string Category { get; init; } = "";
    public IReadOnlyList<KeyValuePair<string, string>> Tags { get; init; } = [];
    public override string ToString() => Name;
}

public static class ThemeFeatureCatalog
{
    private static readonly string[] HikingDifficulty = ["hiking", "mountain_hiking",
        "demanding_mountain_hiking", "alpine_hiking", "demanding_alpine_hiking", "difficult_alpine_hiking"];
    private static readonly (string Source, string Group, string Geometry, string[] Keys)[] Sources =
    [
        ("roads", "道路与小径", "线", ["highway"]),
        ("waterways", "水系", "线", ["waterway"]),
        ("water", "水系", "面", ["water", "natural", "waterway"]),
        ("landcover", "植被与土地", "面", ["natural", "landcover"]),
        ("landuse", "植被与土地", "面", ["landuse", "leisure"]),
        ("buildings", "聚落与建筑", "面", ["building", "building:part"]),
        ("places", "聚落与建筑", "点", ["place"]),
        ("pois", "地形与设施", "点", ["natural", "mountain_pass", "amenity", "tourism", "historic", "barrier"]),
        ("routes", "路线与边界", "线", ["route"]),
        ("boundaries", "路线与边界", "线", ["boundary"])
    ];

    private static readonly (string Source, string Key, string Values)[] Names =
    [
        ("roads", "highway", "path=徒步小径|footway=人行道|track=田间道路|steps=台阶|bridleway=骑马道|cycleway=自行车道|residential=住宅区道路|service=服务道路|unclassified=未分级道路|living_street=生活街道|pedestrian=步行街|motorway=高速公路|trunk=快速公路|primary=一级道路|secondary=二级道路|tertiary=三级道路|road=未定级道路"),
        ("waterways", "waterway", "river=河流|stream=溪流|canal=运河|ditch=沟渠|drain=排水沟"),
        ("water", "water", "lake=湖泊|reservoir=水库|pond=池塘|river=河面"),
        ("water", "natural", "water=水面"),
        ("water", "waterway", "riverbank=河漫滩"),
        ("landcover", "natural", "wood=林地|scrub=灌丛|grassland=草原|heath=荒原|bare_rock=裸岩|scree=碎石坡|sand=沙地|wetland=湿地|glacier=冰川"),
        ("landcover", "landcover", "trees=乔木覆盖|grass=草本覆盖"),
        ("landuse", "landuse", "forest=森林|meadow=草甸|farmland=耕地|orchard=果园|grass=草地|residential=住宅用地|industrial=工业用地|cemetery=墓地"),
        ("landuse", "leisure", "park=公园|garden=花园|pitch=运动场"),
        ("buildings", "building", "yes=建筑|house=住宅|apartments=公寓|hut=小屋|cabin=木屋|church=教堂|retail=商业建筑"),
        ("buildings", "building:part", "yes=建筑构件"),
        ("places", "place", "city=城市|town=城镇|village=村庄|hamlet=小聚落|suburb=市郊|neighbourhood=社区|locality=地名点|isolated_dwelling=独立住址"),
        ("pois", "natural", "peak=山峰|saddle=垭口|spring=泉水|cave_entrance=洞穴入口|tree=独立树木|rock=岩石|waterfall=瀑布"),
        ("pois", "mountain_pass", "yes=山口"),
        ("pois", "amenity", "shelter=遮蔽所|drinking_water=饮用水|toilets=公共厕所|parking=停车场|restaurant=餐馆|cafe=咖啡馆|bench=长椅|fountain=喷泉|place_of_worship=宗教场所"),
        ("pois", "tourism", "viewpoint=观景点|camp_site=营地|alpine_hut=山间小屋|wilderness_hut=野外避难屋|information=旅游信息|picnic_site=野餐地|attraction=景点"),
        ("pois", "historic", "memorial=纪念物|monument=纪念碑|ruins=遗迹|archaeological_site=考古遗址"),
        ("pois", "barrier", "gate=闸门|stile=越栏设施|bollard=路桩"),
        ("routes", "route", "hiking=徒步路线|foot=步行路线"),
        ("boundaries", "boundary", "administrative=行政边界")
    ];

    public static IReadOnlyList<ThemeFeatureKind> All { get; } = Names.SelectMany(entry =>
    {
        var source = Sources.First(s => s.Source == entry.Source);
        return entry.Values.Split('|').Select(pair =>
        {
            var parts = pair.Split('=', 2);
            return new ThemeFeatureKind(entry.Source, entry.Key, parts[0], parts[1], source.Group, source.Geometry);
        });
    }).ToArray();

    public static ThemeFeatureKind? Resolve(string? layer, JsonElement properties, IReadOnlyList<ThemeFeatureKind>? catalog = null,
        string? geometry = null)
    {
        var features = catalog ?? All;
        foreach (var feature in features)
            if (feature.Source == layer && properties.TryGetProperty(feature.Key, out var tag) &&
                tag.ValueKind == JsonValueKind.String && tag.GetString() == feature.Value)
                return feature;

        foreach (var source in Sources.Where(s => s.Source == layer))
        foreach (var key in source.Keys)
        {
            if (!properties.TryGetProperty(key, out var item) || item.ValueKind != JsonValueKind.String) continue;
            var value = item.GetString();
            if (string.IsNullOrWhiteSpace(value) || value.Length > 100 || value.IndexOfAny(['|', '*', '~']) >= 0 || value == "-") continue;
            return new ThemeFeatureKind(source.Source, key, value, $"其他{source.Group}地物", source.Group, source.Geometry);
        }
        string? kind = geometry switch
        {
            "Point" or "MultiPoint" => "点",
            "LineString" or "MultiLineString" => "线",
            "Polygon" or "MultiPolygon" => "面",
            _ => null
        };
        if (layer is null || kind is null) return null;
        foreach (var property in properties.EnumerateObject())
        {
            string key = property.Name;
            if (key is "name" or "ref" or "description" or "source" or "source_id" or "map_feature_id" or "osm_id" or "layer" or "ele" ||
                key.StartsWith("name:", StringComparison.Ordinal) || key.StartsWith("easyhiking:", StringComparison.Ordinal) ||
                key.IndexOfAny(['|', '*', '~']) >= 0 || property.Value.ValueKind != JsonValueKind.String ||
                property.Value.GetString() is not { Length: > 0 and <= 100 } value ||
                value.IndexOfAny(['|', '*', '~']) >= 0 || value == "-") continue;
            return new ThemeFeatureKind(layer, key, value, key + "=" + value, "其他地物", kind);
        }
        return null;
    }

    public static XName Element { get; } = ThemeEditDocument.Extension("style-element");
    public static XName Source { get; } = ThemeEditDocument.Extension("style-source");
    public static XName Channel { get; } = ThemeEditDocument.Extension("style-channel");
    public static XName Compound { get; } = ThemeEditDocument.Extension("style-compound");
    public static XName Scope { get; } = ThemeEditDocument.Extension("style-tag-count");

    public static KeyValuePair<string, string>[] Refinements(ThemeFeatureKind feature, JsonElement properties) =>
        properties.EnumerateObject()
            .Where(property => property.Name != feature.Key && property.Name is not
                ("name" or "ref" or "description" or "source" or "source_id" or "map_feature_id" or "osm_id" or
                 "id" or "ele" or "wikidata" or "wikipedia" or "website" or "phone" or "uid" or "user" or "timestamp" or
                 "map_layer" or "render_layer" or "sac_label" or "network_hike" or "name_hike") &&
                !property.Name.StartsWith("easyhiking:", StringComparison.Ordinal) &&
                !property.Name.StartsWith("name:", StringComparison.Ordinal) &&
                !property.Name.StartsWith("addr:", StringComparison.Ordinal) &&
                !property.Name.StartsWith("contact:", StringComparison.Ordinal))
            .Where(property => property.Name.Length is > 0 and <= 64 &&
                property.Name.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or ':' or '-'))
            .Select(property => KeyValuePair.Create(property.Name, property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString()!.Trim(),
                JsonValueKind.Number => property.Value.GetRawText(),
                _ => ""
            }))
            .Where(tag => tag.Value.Length is > 0 and <= 100 && tag.Value is not ("*" or "~" or "-") &&
                !(tag.Key == "layer" && tag.Value == "0") &&
                !tag.Value.Contains('|') && !tag.Value.Any(char.IsControl))
            .Select(tag => tag.Key == "sac_scale" && tag.Value is ['T', >= '1' and <= '6']
                ? KeyValuePair.Create(tag.Key, HikingDifficulty[tag.Value[1] - '1']) : tag)
            .OrderBy(tag => tag.Key, StringComparer.Ordinal).Take(16).ToArray();

    internal static IEnumerable<XElement> ScopeRules(XElement root)
    {
        int count = (int)Math.Clamp(ThemeVisualStyle.ReadNumber(root, Scope, 0), 0, 16);
        var current = root;
        for (int index = 0; index < count && current.Element(root.Name) is { } next; index++)
        {
            yield return next;
            current = next;
        }
    }

    public static XElement StyleBody(XElement root) => ScopeRules(root).LastOrDefault() ?? root;

    public static XElement? FindStyle(ThemeEditDocument document, ThemeFeatureKind feature, string channel) =>
        document.Root.Elements().FirstOrDefault(node => (string?)node.Attribute(Element) == feature.Id &&
            (string?)node.Attribute(Channel) == channel);

    public static void SetStyle(ThemeEditDocument document, ThemeFeatureKind feature, string channel,
        int minZoom, int maxZoom, IEnumerable<XElement> instructions, bool compound = false)
    {
        var ns = document.Root.Name.Namespace;
        var rule = new XElement(ns + "rule",
            new XAttribute("e", feature.Geometry == "点" ? "node" : "way"),
            new XAttribute("k", feature.Key), new XAttribute("v", feature.Value),
            new XAttribute("zoom-min", minZoom), new XAttribute("zoom-max", maxZoom),
            new XAttribute(Element, feature.Id), new XAttribute(Source, feature.Source), new XAttribute(Channel, channel));
        var body = rule;
        if (feature.Tags.Count != 0) rule.SetAttributeValue(Scope, feature.Tags.Count);
        foreach (var (key, value) in feature.Tags)
        {
            int difficulty = key == "sac_scale" ? Array.IndexOf(HikingDifficulty, value) : -1;
            var child = new XElement(ns + "rule", new XAttribute("e", "any"),
                new XAttribute("k", key), new XAttribute("v", difficulty >= 0 ? $"{value}|T{difficulty + 1}" : value));
            body.Add(child);
            body = child;
        }
        body.Add(instructions);
        if (compound) rule.SetAttributeValue(Compound, "true");
        if (FindStyle(document, feature, channel) is { } existing)
        {
            // Keep the main instruction stable when an outline is added or removed.
            foreach (var (next, previous) in body.Elements().Reverse().Zip(StyleBody(existing).Elements().Reverse()))
                if (next.Name == previous.Name)
                    next.SetAttributeValue(ThemeEditDocument.Extension("id"), ThemeEditDocument.NodeId(previous));
            document.ReplaceXml(ThemeEditDocument.NodeId(existing), rule.ToString(SaveOptions.DisableFormatting));
        }
        else
            document.Add(ThemeEditDocument.NodeId(document.Root), rule);
    }
}
