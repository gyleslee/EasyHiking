using System.Text;
using System.Xml.Linq;

namespace HikingGuide.Infrastructure.Maps.Themes;

internal static class BuiltInMapTheme
{
    internal const string Id = "easyhiking-default-map";
    internal static readonly ThemePackage Package = new(null, new Dictionary<string, byte[]>());
    internal static readonly MapsforgeTheme Theme = Create();

    private static MapsforgeTheme Create()
    {
        XNamespace ns = "http://mapsforge.org/renderTheme";
        var root = new XElement(ns + "rendertheme", new XAttribute("version", 5),
            new XAttribute("map-background", "#f5f1e6"),
            new XAttribute(ThemeEditDocument.Extension("locus-display"), "true"));
        void Add(string source, string geometry, int minZoom, XElement instruction, string key = "*", string value = "*") =>
            root.Add(new XElement(ns + "rule", new XAttribute("e", geometry),
                new XAttribute("k", key), new XAttribute("v", value), new XAttribute("zoom-min", minZoom),
                new XAttribute(ThemeEditDocument.Extension("base-source"), source), instruction));
        foreach (var (source, color, zoom) in new[] { ("landcover", "#d5e4bd", 0), ("landuse", "#e9e2d1", 0),
                     ("water", "#9acae4", 0), ("buildings", "#c6b2ac", 0) })
            Add(source, "way", zoom, new XElement(ns + "area", new XAttribute("fill", color)));
        foreach (var (source, color, zoom) in new[] { ("waterways", "#4b9bc4", 0),
                     ("roads", "#fbf6e5", 0), ("routes", "#7561b2", 10), ("contours", "#a8794c", 12) })
        {
            var line = new XElement(ns + "line", new XAttribute("stroke", color),
                new XAttribute("stroke-width", source == "roads" ? 1.6 : source == "routes" ? 2.1 : 1.55),
                new XAttribute("stroke-linecap", "round"), new XAttribute("stroke-linejoin", "round"),
                new XAttribute(ThemeEditDocument.Extension("zoom-width"), source == "roads" ? "default-road" : source == "routes" ? "default-route" : "default-line"));
            if (source == "routes") line.SetAttributeValue(ThemeEditDocument.Phase, "route");
            Add(source, "way", zoom, line);
        }
        foreach (var (levels, zoom, width, color) in new[]
                 { ("10", LocusMapDisplayProfile.VillageMinimumZoom, 0.7, "#a6a6a6"),
                   ("8|9", LocusMapDisplayProfile.TownMinimumZoom, 0.8, "#999999"),
                   ("6|7", LocusMapDisplayProfile.CountyMinimumZoom, 0.9, "#929292"),
                   ("5", LocusMapDisplayProfile.CityMinimumZoom, 1.15, "#777777"),
                   ("4", LocusMapDisplayProfile.ProvinceMinimumZoom, 3.2, "#176d68"),
                   ("1|2|3", 4, 2.2, "#555555") })
        {
            var line = new XElement(ns + "line", new XAttribute("stroke", color),
                new XAttribute("stroke-width", width), new XAttribute("stroke-linejoin", "round"));
            if (levels != "4") line.SetAttributeValue("stroke-dasharray", "5,3");
            Add("boundaries", "way", zoom, line, "admin_level", levels);
            Add("boundaries", "way", zoom,
                new XElement(ns + "pathText", new XAttribute("k", "name"),
                    new XAttribute("font-size", levels == "4" ? 12 : 11),
                    new XAttribute("fill", levels == "4" ? "#125853" : "#4d4d4d"),
                    new XAttribute("stroke", "#fffdf8"), new XAttribute("stroke-width", 1.5),
                    new XAttribute("repeat-gap", levels == "4" ? 380 : 460),
                    new XAttribute(ThemeEditDocument.Extension("default-caption"), "boundaries")),
                "admin_level", levels);
        }
        XElement Caption(string source, string color, int size, int priority = 0) =>
            new(ns + "caption", new XAttribute("k", "name"), new XAttribute("font-size", size),
                new XAttribute("fill", color), new XAttribute("stroke", "#fffdf8"),
                new XAttribute("stroke-width", 1.25), new XAttribute("priority", priority),
                new XAttribute(ThemeEditDocument.Extension("default-caption"), source));
        Add("pois", "node", 0, Caption("pois", "#4f3d29", 12));
        Add("places", "node", 0, Caption("places", "#352d26", 13));
        Add("city_admin_labels", "node", LocusMapDisplayProfile.CityMinimumZoom,
            Caption("places", "#454545", 12));
        using var xml = new MemoryStream(Encoding.UTF8.GetBytes(root.ToString()));
        return MapsforgeThemeParser.Parse(xml, Id, "默认主题", ThemePackage.EmptyHash, "theme.xml", editRevision: "locus-map-conversion-9");
    }
}
