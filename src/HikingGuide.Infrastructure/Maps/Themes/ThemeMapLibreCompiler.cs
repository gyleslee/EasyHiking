using System.Globalization;
using System.Xml.Linq;

namespace HikingGuide.Infrastructure.Maps.Themes;

public sealed record ThemeDiagnostic(string RuleId, string Feature, string Message);
public sealed record ThemePaintLayer(string Id, string RuleId, string Type, string Phase, string SourceLayer,
    int Order, int MinZoom, int MaxZoom, object Filter, Dictionary<string, object> Layout, Dictionary<string, object> Paint,
    bool LinkedName = false, bool PointName = false);
public sealed record ThemeImage(string Id, string Url, int Width, int Height, string? Tint = null);
public sealed record CompiledTheme(string Revision, string Name, string Mode, string Background,
    ThemePaintLayer[] Layers, ThemeImage[] Images, ThemeDiagnostic[] Diagnostics, string[] Fields,
    bool BuiltInDisplay = false);

public static class ThemeMapLibreCompiler
{
    private static readonly (string Name, int Geometry)[] Sources =
    [
        ("roads", 2), ("waterways", 2), ("water", 4), ("landcover", 4), ("landuse", 4),
        ("buildings", 4), ("places", 1), ("city_admin_labels", 1), ("pois", 1), ("boundaries", 2),
        ("routes", 2), ("map_lines", 2), ("contours", 2)
    ];
    private static readonly string[] SacLevels =
        ["hiking", "mountain_hiking", "demanding_mountain_hiking", "alpine_hiking", "demanding_alpine_hiking", "difficult_alpine_hiking"];
    private static readonly string[] HikingRoutes = ["hiking", "foot", "walking"];

    public static CompiledTheme Compile(MapsforgeTheme theme, ThemePackage package, string mode,
        IReadOnlyDictionary<string, bool>? overrides = null)
    {
        var layers = new List<ThemePaintLayer>();
        var drawingChannels = new Dictionary<string, string>();
        string? styleSource = null;
        var images = new Dictionary<string, ThemeImage>(StringComparer.Ordinal);
        var diagnostics = new List<ThemeDiagnostic>();
        var fields = new HashSet<string>(StringComparer.Ordinal);
        var active = theme.Select(mode, overrides).Categories;
        var root = theme.Original.Root!;
        bool builtInDisplay = (string?)root.Attribute(ThemeEditDocument.Extension("locus-display")) == "true";
        double baseStroke = Number(root, "base-stroke-width", 1, 0, 128);
        double baseText = Number(root, "base-text-size", 1, 0, 128);
        var ns = root.Name.Namespace;
        bool usesCodedSac = theme.Rules.Where(rule => rule.Xml.Attribute(ThemeFeatureCatalog.Channel) is null)
            .SelectMany(rule => rule.Flatten()).Any(rule => Split(Attr(rule.Xml, "k")).Contains("sac_scale") &&
                Split(Attr(rule.Xml, "v")).Any(value => value is "T1" or "T2" or "T3" or "T4" or "T5" or "T6"));
        var symbols = theme.AllRules.SelectMany(r => r.Instructions)
            .Where(i => i.Xml.Name == ns + "symbol" && Attr(i.Xml, "id") is not null)
            .GroupBy(i => Attr(i.Xml, "id")!).ToDictionary(g => g.Key, g => g.First().Xml, StringComparer.Ordinal);
        var captionSymbols = theme.AllRules.SelectMany(rule => rule.Instructions)
            .Where(instruction => instruction.Xml.Name == ns + "caption")
            .Select(instruction => Attr(instruction.Xml, "symbol-id"))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var revision = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(theme.Id + "\n" + theme.EditRevision + "\n" + mode + "\n" + string.Join("\n", active.Order(StringComparer.Ordinal))))).ToLowerInvariant();

        bool Allowed(XElement e) => (string?)e.Attribute(ThemeEditDocument.Extension("enabled"))!="false" &&
            (Attr(e, "cat") is not { Length: > 0 } cat || theme.Menu.Length == 0 || active.Contains(cat));
        double Extension(XElement e,string key,double fallback,double min,double max) =>
            double.TryParse((string?)e.Attribute(ThemeEditDocument.Extension(key)),CultureInfo.InvariantCulture,out var value) &&
            double.IsFinite(value)?Math.Clamp(value,min,max):fallback;
        void Diagnose(string id, string feature, string message) => diagnostics.Add(new(id, feature, message));
        if (root.Element(ns + "stylemenu") is { } menu)
        {
            var declared = new HashSet<string>(StringComparer.Ordinal);
            var all = theme.Menu.Select(layer => layer.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var layer in menu.Elements(ns + "layer"))
            {
                var id = (string)layer.Attribute("id")!;
                foreach (var reference in MapsforgeThemeParser.MenuDependencies(layer))
                {
                    if (!all.Contains(reference))
                        Diagnose(id, "stylemenu", $"菜单层「{reference}」不存在。");
                    else if (!declared.Contains(reference))
                        Diagnose(id, "stylemenu", $"菜单层「{reference}」在引用之后定义。易行会解析该引用，导出时调整定义顺序。");
                }
                declared.Add(id);
            }
        }
        foreach (var element in root.Elements().Where(e => e.Name != ns + "rule" && e.Name != ns + "stylemenu"))
            Diagnose("root", element.Name.LocalName, element.Name.LocalName == "hillshading"
                ? "沿用易行的独立 DEM 阴影。" : "保留原始节点，暂无渲染映射。");
        if (Attr(root, "map-background-outside") is not null)
            Diagnose("root", "map-background-outside", "GOL 覆盖范围未提供精确外边界，使用地图背景。");
        foreach (var field in theme.AllRules.SelectMany(r => Split(Attr(r.Xml, "k")))
            .Concat(theme.AllRules.SelectMany(r => r.Instructions).SelectMany(i => Split(Attr(i.Xml, "k")))))
            if (field != "*") fields.Add(field);

        void Walk(ThemeRule rule, int min, int max, int geometry, List<object> filters, string[]? candidate,
            string[]? parentKeys = null)
        {
            var element = rule.Xml;
            if (!Allowed(element)) return;
            min = Math.Max(min, (int)Number(element, "zoom-min", 0, 0, 127));
            max = Math.Min(max, 1 + (int)Number(element, "zoom-max", 127, 0, 127));
            geometry &= Attr(element, "e") switch { "node" => 1, "way" => 6, "any" or null => 7, _ => 0 };
            string? closure = Attr(element, "closed");
            geometry &= closure switch { "yes" => 6, "no" => 3, _ => 7 };
            if (max <= min || geometry == 0 || min >= 24) return;
            string[] keys = Split(Attr(element, "k") ?? "*");
            string[] values = Split(Attr(element, "v") ?? "*");
            if (keys.Contains("*") && !values.Contains("*"))
            {
                if (parentKeys is null)
                {
                    Diagnose(rule.Id, "k=* / v", "缺少适用于该值的上级标签键。");
                    return;
                }
                keys = parentKeys;
            }
            var condition = Match(keys, values);
            if (condition is not null) filters.Add(condition);
            if (closure is "yes" or "no")
                filters.Add(new object[] { "==", new object[] { "coalesce", new[] { "get", LocusMapDisplayProfile.ClosedField }, 0 },
                    closure == "yes" ? 1 : 0 });
            if (styleSource is null && !values.Contains("~") && !values.Contains("-"))
            {
                var hints = keys.Select(SourceHint).ToArray();
                if (hints.Length > 0 && hints.All(h => h is not null))
                {
                    var possible = hints.SelectMany(h => h!).Distinct().ToArray();
                    if (candidate is null) candidate = possible;
                    else candidate = candidate.Intersect(possible).ToArray();
                }
            }
            foreach (var instruction in rule.Instructions)
            {
                XElement item = instruction.Xml;
                if (!Allowed(item)) continue;
                var kind = item.Name.Namespace == ns ? item.Name.LocalName : "";
                if (kind is not ("area" or "line" or "circle" or "symbol" or "lineSymbol" or "caption" or "pathText"))
                {
                    Diagnose(rule.Id, item.Name.ToString(), "保留原节点，暂无渲染映射。");
                    continue;
                }
                if (Attr(item, "display") == "never") continue;
                var mask = kind switch { "area" => 4, "line" => 6, "circle" => 1, "lineSymbol" or "pathText" => 2, _ => 7 };
                // A tag such as amenity or natural can also occur on a road,
                // building, area or place. The feature's source is not a tag predicate.
                bool useHint = kind is not ("symbol" or "lineSymbol" or "caption");
                foreach (var source in Sources)
                {
                    if ((geometry & mask & source.Geometry) == 0 || (styleSource is not null && source.Name != styleSource) ||
                        useHint && candidate is not null && !candidate.Contains(source.Name) ||
                        source.Name == "city_admin_labels" && styleSource != source.Name ||
                        source.Name == "contours" && styleSource != source.Name && candidate?.Contains(source.Name) != true) continue;
                    // A standalone route stroke has one source. A nested highway
                    // rule has already narrowed the candidates to member roads.
                    if (kind == "line" && styleSource is null && source.Name == "roads" &&
                        candidate is ["routes", "roads"]) continue;
                    // MAP/GOL have separate route label geometry. It may carry the same network
                    // tags as the member ways, but must never provide a second stroke.
                    var sourceFilters = kind == "line" && source.Name == "routes"
                        ? filters.Append(new object[] { "!", EqualTag("route_label_hiking", "yes") }).ToList()
                        : filters;
                    Emit(rule.Id, instruction, source, min, Math.Min(max, 24), sourceFilters, kind,
                        keys.Any(key => key is "osmc_background" or "osmc_foreground" or "osmc_foreground2"));
                }
            }
            var childKeys = keys.Contains("*") || values.Contains("~") || values.Contains("-") ? parentKeys : keys;
            foreach (var child in rule.Children) Walk(child, min, max, geometry, filters, candidate, childKeys);
            if (closure is "yes" or "no") filters.RemoveAt(filters.Count - 1);
            if (condition is not null) filters.RemoveAt(filters.Count - 1);
        }

        string? Image(string ruleId, XElement item, string? reference, string? tint = null)
        {
            if (reference is null) return null;
            try
            {
                var asset = package.Resolve(theme, reference);
                int width = (int)Number(item, "symbol-width", 0, 0, 256);
                int height = (int)Number(item, "symbol-height", width == 0 ? 24 : 0, 0, 256);
                double ratio = Number(item, "symbol-percent", 100, 1, 400) / 100 *
                    Extension(root,"icon-scale",1,.1,4);
                width = Math.Min(256, (int)Math.Ceiling(width * ratio));
                height = Math.Min(256, (int)Math.Ceiling(height * ratio));
                string id = $"eh-{asset.Id}-{width}-{height}" + (tint is null ? "" : "-" + tint[1..].ToLowerInvariant());
                images.TryAdd(id, new(id, $"https://hikingguide-theme.local/{theme.PackageHash}/{asset.Id}", width, height, tint));
                return id;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or System.Xml.XmlException or ArgumentException)
            { Diagnose(ruleId, reference, error.Message); return null; }
        }

        void Emit(string ruleId, ThemeInstruction instruction, (string Name, int Geometry) source,
            int min, int max, List<object> filters, string kind, bool waymark)
        {
            var item = instruction.Xml;
            bool linkedName = kind == "caption" && Attr(item, "k") is ("name" or "name:zh") &&
                Attr(item, "symbol-id") is { } linkedId && symbols.ContainsKey(linkedId);
            double alpha=Extension(item,"opacity",1,0,1);
            Dictionary<string, object> layout = new();
            Dictionary<string, object> paint = new();
            List<object> conditions = [.. filters];
            if (styleSource is not null)
            {
                var geometry = source.Geometry switch { 1 => "Point", 2 => "LineString", _ => "Polygon" };
                conditions.Add(new object[] { "==", new[] { "geometry-type" }, geometry });
            }
            string phase = kind == "area" ? "area" : kind == "line" ? "detail" : "label";
            string type = kind switch { "area" => "fill", "line" => "line", "circle" => "circle", _ => "symbol" };
            if (kind == "area")
            {
                paint["fill-color"] = Color(Attr(item, "fill"), "#00000000");
                if (Image(ruleId, item, Attr(item, "src")) is { } pattern)
                {
                    Add("fill", "area", new(), new() { ["fill-color"] = paint["fill-color"] }, "-fill");
                    paint["fill-pattern"] = pattern;
                }
            }
            else if (kind == "line")
            {
                double width = Number(item, "stroke-width", 0, 0, 128);
                var scale = Attr(item, "scale");
                var curve = (string?)item.Attribute(ThemeEditDocument.Extension("zoom-width"));
                object[] Curve(params object[] stops) =>
                    new object[] { "interpolate", new[] { "linear" }, new[] { "zoom" } }.Concat(stops).ToArray();
                paint["line-width"] = curve switch
                {
                    "default-road" => Curve(6, width * (.85 / 1.6), 12, width, 17, width * 2, 21, width * (5 / 1.6)),
                    "default-route" => Curve(10, width * .8, 12, width, 17, width * 1.85, 21, width * 2.7),
                    "default-line" => Curve(6, width * (.65 / 1.55), 13, width, 19, width * (3 / 1.55)),
                    _ => builtInDisplay ? width : ScaleStroke(width, scale)
                };
                string color = Color(Attr(item, "stroke"), "#000000");
                paint["line-color"] = curve == "default-road"
                    ? new object[] { "match", new[] { "get", "highway" },
                        new[] { "path", "footway", "steps", "bridleway", "track" }, "#a67752",
                        new[] { "motorway", "trunk" }, "#da9c46",
                        new[] { "primary", "secondary" }, "#eab95f", color }
                    : color;
                layout["line-cap"] = Attr(item, "stroke-linecap") is "round" or "butt" or "square" ? Attr(item, "stroke-linecap")! : "round";
                layout["line-join"] = Attr(item, "stroke-linejoin") is "round" or "bevel" or "miter" ? Attr(item, "stroke-linejoin")! : "round";
                if (Attr(item, "dy") is not null)
                    paint["line-offset"] = ScaleStroke(-Number(item, "dy", 0, -200, 200), scale);
                if (width > 0 && Attr(item, "stroke-dasharray") is { } dash)
                {
                    var values = dash.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
                        .Select(v => double.TryParse(v, CultureInfo.InvariantCulture, out double n) ? n / width : -1).ToArray();
                    if (values.Length > 0 && values.All(v => double.IsFinite(v) && v >= 0) && values.Any(v => v > 0))
                        paint["line-dasharray"] = !builtInDisplay && scale is not ("all" or "none") && baseStroke > 0
                            ? ZoomSteps(zoom => new object[] { "literal", values.Select(value => value / StrokeScale(zoom)).ToArray() })
                            : values;
                }
                var image = Image(ruleId, item, Attr(item, "src"));
                if (image is not null && !paint.ContainsKey("line-dasharray")) paint["line-pattern"] = image;
                else if (image is not null) Diagnose(ruleId, "line-pattern", "虚线与线纹理同时使用时优先保留虚线。");
            }
            else if (kind == "circle")
            {
                bool scaleRadius = Attr(item, "scale-radius") == "true";
                double radius = Number(item, "radius", 3, 0, 128);
                double strokeWidth = Number(item, "stroke-width", 0, 0, 30);
                paint["circle-radius"] = scaleRadius ? ScaleStroke(radius, null) : radius;
                paint["circle-color"] = Color(Attr(item, "fill"), "#000000");
                paint["circle-stroke-color"] = Color(Attr(item, "stroke"), "#00000000");
                paint["circle-stroke-width"] = scaleRadius ? ScaleStroke(strokeWidth, null) : strokeWidth;
            }
            else
            {
                bool along = kind is "lineSymbol" or "pathText";
                if (along)
                {
                    // Locus places path text along the way even when repeat is false.
                    // Only lineSymbol uses repeat to switch between single and repeated placement.
                    bool repeat = kind == "pathText" || Attr(item, "repeat") == "true";
                    layout["symbol-placement"] = repeat ? "line" : "line-center";
                    double gap = Number(item, "repeat-gap", kind == "lineSymbol" ? 200 : 100, 1, 2000);
                    if (layout["symbol-placement"].Equals("line")) layout["symbol-spacing"] = gap;
                }
                if (kind is "symbol" or "lineSymbol")
                {
                    string tint = Color(Attr(item, "fill"), "");
                    var icon = Image(ruleId, item, Attr(item, "src"), tint.Length > 0 ? tint : null);
                    if (icon is null) return;
                    layout["icon-image"] = icon;
                    // Mapsforge offsets a linked caption from its icon. The two
                    // separate MapLibre layers must not block that caption.
                    if (Attr(item, "id") is { } symbolId && captionSymbols.Contains(symbolId))
                    {
                        layout["icon-ignore-placement"] = true;
                        if (Attr(item, "display") is not "always")
                            layout["icon-overlap"] = "cooperative";
                    }
                    if((string?)item.Attribute(ThemeEditDocument.Extension("anchor")) is
                       "center" or "top" or "bottom" or "left" or "right" or "top-left" or "top-right" or "bottom-left" or "bottom-right")
                        layout["icon-anchor"]=item.Attribute(ThemeEditDocument.Extension("anchor"))!.Value;
                    else if (PositionAnchor(Attr(item, "position")) is { } iconAnchor)
                        layout["icon-anchor"] = iconAnchor;
                    layout["icon-rotate"]=Extension(item,"rotation",0,-360,360);
                    ApplyOverlap(layout, "icon", Attr(item, "display"));
                    if (waymark && Attr(item, "display") is not "always") layout["icon-overlap"] = "cooperative";
                    if (kind == "symbol" && source.Geometry == 2)
                    {
                        layout["symbol-placement"] = "line-center";
                        layout["icon-rotation-alignment"] = "viewport";
                    }
                    if (kind == "lineSymbol") ApplyLineOrientation(layout, "icon", item, "symbol-orientation");
                    else if (Attr(item, "rotate") == "false") layout["icon-rotation-alignment"] = "viewport";
                    layout["icon-offset"] = new[] { 0d, Number(item, "dy", 0, -200, 200) };
                }
                else
                {
                    if (Attr(item, "k") is not { Length: > 0 } key) return;
                    var expression = key == "name"
                        ? new object[] { "to-string", new object[] { "coalesce", new object[] { "get", "name:zh" }, new object[] { "get", "name" }, "" } }
                        : new object[] { "to-string", new object[] { "coalesce", new object[] { "get", key }, "" } };
                    if ((string?)item.Attribute(ThemeEditDocument.Extension("fallback-name")) == "true" && key == "name")
                        expression = ["coalesce", new[] { "get", "name" }, new[] { "get", "name:latin" }, ""];
                    layout["text-field"] = key == "sac_scale" && usesCodedSac
                        ? new object[] { "match", expression }.Concat(SacLevels.SelectMany((level, index) =>
                            new object[] { level, $"T{index + 1}" })).Append(expression).ToArray()
                        : expression;
                    if (key == "sac_label")
                    {
                        var difficulty = new object[] { "match", new object[] { "to-string", new[] { "get", "sac_scale" } },
                            "strolling", "T1难度" };
                        var fallback = difficulty.Concat(SacLevels.SelectMany((level, index) =>
                            new object[] { new[] { level, $"T{index + 1}" }, $"T{index + 1}难度" })).Append("").ToArray();
                        layout["text-field"] = new object[] { "coalesce", new[] { "get", "sac_label" }, fallback };
                    }
                    double size = Math.Clamp(Number(item, "font-size", 10, 1, 96) * baseText *
                        Extension(root,"text-scale",1,.1,4), 1, 96);
                    layout["text-size"] = size;
                    layout["text-font"] = FontStack(Attr(item, "font-family"), Attr(item, "font-style"));
                    if (Attr(item, "text-wrap-width") is not null)
                        layout["text-max-width"] = Math.Max(.1, Number(item, "text-wrap-width", 160, 1, 2000) / size);
                    double offset = Number(item, "dy", 0, -200, 200) / size;
                    string? anchor = PositionAnchor(Attr(item, "position"));
                    if (Attr(item, "symbol-id") is { } symbol && symbols.TryGetValue(symbol, out var linked))
                    {
                        if (anchor is null && Attr(item, "position") != "center") anchor = "top";
                        double iconHeight = Number(linked, "symbol-height", Number(linked,"symbol-width",24,0,256), 0, 256);
                        iconHeight *= Number(linked, "symbol-percent", 100, 1, 400) / 100 *
                            Extension(root, "icon-scale", 1, .1, 4);
                        if (anchor is "top" or "top-left" or "top-right") offset += (iconHeight / 2 + 2) / size;
                        if (anchor is "bottom" or "bottom-left" or "bottom-right") offset -= (iconHeight / 2 + 2) / size;
                    }
                    layout["text-offset"] = new[] { 0d, offset };
                    if (anchor is not null) layout["text-anchor"] = anchor;
                    if (Attr(item, "text-transform") is "uppercase" or "lowercase") layout["text-transform"] = Attr(item, "text-transform")!;
                    if (along) ApplyLineOrientation(layout, "text", item, "text-orientation");
                    ApplyOverlap(layout, "text", Attr(item, "display"));
                    if (linkedName && Attr(item, "display") is not "always")
                        layout["text-overlap"] = "cooperative";
                    paint["text-color"] = Color(Attr(item, "fill"), "#222222");
                    paint["text-halo-color"] = Color(Attr(item, "stroke"), "#00000000");
                    paint["text-halo-width"] = Number(item, "stroke-width", 0, 0, size / 4);
                }
                if ((string?)item.Attribute(ThemeEditDocument.Extension("default-caption")) is { } caption)
                {
                    layout.Remove("text-font");
                    layout.Remove("text-offset");
                    layout["text-padding"] = 1;
                    if (caption == "places")
                        layout["symbol-sort-key"] = new object[] { "match", new[] { "get", "place" },
                            "country", 0, "state", 1, "city", 2, "town", 3, "village", 4, 5 };
                    object[] title = ["coalesce", new[] { "get", "name:zh" }, new[] { "get", "name" }, ""];
                    layout["text-field"] = caption == "pois"
                        ? new object[] { "case", new object[] { "any", new object[] { "==", new[] { "get", "natural" }, "saddle" },
                                new[] { "has", "mountain_pass" } }, new object[] { "concat", "◆ ", title },
                            new object[] { "==", new[] { "get", "natural" }, "peak" },
                            new object[] { "concat", "▲ ", title }, title }
                        : title;
                }
                if (Attr(item, "priority") is not null) layout["symbol-sort-key"] = -Number(item, "priority", 0, -100000, 100000);
            }
            foreach (var attribute in item.Attributes().Where(a => a.Name.LocalName is "curve" or "repeat-start" ||
                a.Name.LocalName == "scale" && kind != "line" ||
                a.Name.LocalName is ("text-orientation" or "symbol-orientation") &&
                    a.Value is not ("auto" or "left" or "right")))
                Diagnose(ruleId, attribute.Name.LocalName, "保留原属性，使用 MapLibre 近似或默认排版。");

            Add(type, phase, layout, paint, "");
            if (kind == "area" && Attr(item, "stroke") is { } stroke)
                Add("line", "area", new(), new()
                {
                    ["line-color"] = Color(stroke, "#00000000"),
                    ["line-width"] = ScaleStroke(Number(item, "stroke-width", 0, 0, 128), Attr(item, "scale"))
                }, "-stroke");
            void Add(string layerType, string layerPhase, Dictionary<string, object> layerLayout,
                Dictionary<string, object> layerPaint, string suffix)
            {
                if(alpha<1)
                {
                    if(layerType=="symbol")
                    {
                        layerPaint["text-opacity"]=alpha;
                        layerPaint["icon-opacity"]=alpha;
                    }
                    else
                    {
                        layerPaint[layerType+"-opacity"]=alpha;
                        if(layerType=="circle")layerPaint["circle-stroke-opacity"]=Extension(item,"stroke-opacity",alpha,0,1);
                    }
                }
                string layerId = instruction.Id + "-" + source.Name + suffix;
                drawingChannels[layerId] = kind switch
                {
                    "caption" or "pathText" => Attr(item, "k") is "name" or "name:zh" ? "name" : "name-variant",
                    "lineSymbol" => "shape-decoration",
                    _ => "shape"
                };
                layers.Add(new(layerId, ruleId, layerType,
                    (string?)item.Attribute(ThemeEditDocument.Phase) is "area" or "detail" or "route" or "label"
                        ? item.Attribute(ThemeEditDocument.Phase)!.Value : layerPhase, source.Name,
                    instruction.Order, min, max, Logical("all", conditions, true), layerLayout, layerPaint, linkedName,
                    !builtInDisplay && source.Geometry == 1 && kind == "caption" &&
                    Attr(item, "k") is ("name" or "name:zh")));
            }
        }

        // Native Mapsforge RenderContext scales the base stroke by 1.5 per whole zoom above Z12.
        double StrokeScale(int zoom) => baseStroke * Math.Pow(1.5, Math.Max(zoom - 12, 0));
        object ScaleStroke(double value, string? scale) => value == 0 || builtInDisplay || scale == "none"
            ? value : ZoomSteps(zoom => value * StrokeScale(zoom));
        static object[] ZoomSteps(Func<int, object> atZoom) =>
            new object[] { "step", new[] { "zoom" }, atZoom(12) }.Concat(
                Enumerable.Range(13, 10).SelectMany(zoom => new object[] { zoom, atZoom(zoom) })).ToArray();

        foreach (var rule in theme.Rules.Where(r => r.Xml.Attribute(ThemeFeatureCatalog.Channel) is null))
        {
            styleSource = (string?)rule.Xml.Attribute(ThemeEditDocument.Extension("base-source"));
            Walk(rule, 0, 128, 7, [], null);
        }
        foreach (var rule in theme.Rules.Where(r => r.Xml.Attribute(ThemeFeatureCatalog.Channel) is not null)
                     .OrderBy(r => ThemeFeatureCatalog.ScopeRules(r.Xml).Count()))
        {
            styleSource = (string?)rule.Xml.Attribute(ThemeFeatureCatalog.Source);
            var channel = (string?)rule.Xml.Attribute(ThemeFeatureCatalog.Channel);
            bool compound = (string?)rule.Xml.Attribute(ThemeFeatureCatalog.Compound) == "true";
            string extra = channel == "name" ? "name-variant" : "shape-decoration";
            var replace = Match(Split(Attr(rule.Xml, "k")), Split(Attr(rule.Xml, "v")));
            if (styleSource is null || channel is not ("shape" or "name") || replace is null) continue;
            replace = Logical("all", ThemeFeatureCatalog.ScopeRules(rule.Xml).Prepend(rule.Xml)
                .Select(node => Match(Split(Attr(node, "k")), Split(Attr(node, "v")))).OfType<object>(), true);
            for (int index = 0; index < layers.Count; index++)
            {
                var layer = layers[index];
                if (layer.SourceLayer == styleSource && (drawingChannels[layer.Id] == channel ||
                    compound && drawingChannels[layer.Id] == extra))
                    layers[index] = layer with { Filter = new object[] { "all", layer.Filter, new object[] { "!", replace } } };
            }
            Walk(rule, 0, 128, 7, [], null);
        }
        if (builtInDisplay)
        {
            layers = layers.SelectMany(layer => LocusMapDisplayProfile.Thresholds.Where(zoom => zoom > layer.MinZoom && zoom < layer.MaxZoom).Prepend(layer.MinZoom)
                .Select(zoom =>
                {
                    object threshold = zoom == layer.MinZoom
                        ? new object[] { "<=", new object[] { "coalesce", new[] { "get", LocusMapDisplayProfile.ZoomField }, 0 }, zoom }
                        : new object[] { "==", new[] { "get", LocusMapDisplayProfile.ZoomField }, zoom };
                    return layer with
                    {
                        Id = layer.Id + "-locus-" + zoom,
                        MinZoom = zoom,
                        Filter = new object[] { "all", layer.Filter, threshold }
                    };
                })).ToList();
        }
        return new(revision, theme.Name, mode, Color(Attr(root, "map-background"), "#ffffff"),
            layers.OrderBy(layer => layer.Order).ToArray(), images.Values.ToArray(), diagnostics.Distinct().ToArray(),
            fields.Order().ToArray(), builtInDisplay);
    }

    private static string? PositionAnchor(string? position) => position switch
    {
        "center" => "center", "above" => "bottom", "below" => "top", "left" => "right", "right" => "left",
        "above_left" => "bottom-right", "above_right" => "bottom-left",
        "below_left" => "top-right", "below_right" => "top-left", _ => null
    };

    private static string[] FontStack(string? family, string? style)
    {
        var faces = family switch
        {
            "serif" => new[] { "Times New Roman", "SimSun", "serif" },
            "monospace" => new[] { "Consolas", "Microsoft YaHei", "monospace" },
            _ => new[] { "Arial", "Microsoft YaHei", "sans-serif" }
        };
        string? variant = style switch { "bold" => "Bold", "italic" => "Italic", "bold_italic" => "Bold Italic", _ => null };
        return variant is null ? faces : [faces[0] + " " + variant, .. faces];
    }

    private static void ApplyOverlap(Dictionary<string, object> layout, string type, string? display)
    {
        if (display == "always") layout[type + "-allow-overlap"] = true;
        if (display == "order") layout[type + "-overlap"] = "cooperative";
    }

    private static void ApplyLineOrientation(Dictionary<string, object> layout, string type, XElement item, string attribute)
    {
        var orientation = Attr(item, attribute);
        if (Attr(item, "rotate") == "false" && orientation is null)
        {
            layout[type + "-rotation-alignment"] = "viewport";
            return;
        }
        layout[type + "-keep-upright"] = orientation is "auto" or "auto_down" ||
            type == "text" && orientation is null;
        if (orientation is "left" or "auto_down")
            layout[type + "-rotate"] = (layout.GetValueOrDefault(type + "-rotate") is double angle ? angle : 0d) + 180d;
    }

    private static string[]? SourceHint(string key) => key switch
    {
        "highway" or "tracktype" or "sac_scale" or "trail_visibility" => ["roads", "pois"],
        "tracknet" => ["roads"],
        "contour" or "contour_ext" => ["contours"],
        "waterway" => ["waterways", "water", "pois", "map_lines"],
        "landuse" or "leisure" or "landcover" => ["landuse", "landcover", "pois", "water"],
        "building" or "building:part" => ["buildings", "pois"],
        "place" => ["places", "pois", "landuse"],
        "natural" => ["landcover", "pois", "water", "landuse", "map_lines"],
        "route" or "route_hiking" or "hknetwork" or "network_hike" or "mtbnetwork" or "osmc_color" => ["routes", "roads"],
        "route_label_hiking" => ["routes"],
        "boundary" => ["boundaries", "places", "landuse"],
        "admin_level" => ["boundaries", "places"],
        "amenity" or "tourism" or "historic" or "barrier" => ["pois", "landuse", "landcover", "buildings", "water"],
        "surface" or "smoothness" => ["roads", "landuse", "pois"],
        _ => null
    };

    public static object? Match(string[] keys, string[] values)
    {
        if (keys.Contains("*") && values.Contains("*")) return null;
        var checks = keys.SelectMany(EquivalentKeys).Distinct(StringComparer.Ordinal)
            .Select<string, object>(key => new object[] { "has", key }).ToArray();
        var equal = keys.SelectMany(key => values.Where(v => v is not ("~" or "-"))
            .SelectMany(value => RelationMatches(key, value)));
        var matches = Logical("any", equal, false);
        if (values.Contains("~") || values.Contains("-"))
        {
            // Both Locus negative-rule forms match when the selected keys are absent.
            // When a key is present, ~ accepts listed values and - rejects them.
            var hasKey = Logical("any", checks, false);
            return new object[] { "any", new object[] { "!", hasKey },
                values.Contains("~") ? matches : new object[] { "!", matches } };
        }
        return values.Contains("*") ? Logical("any", checks, false) : matches;
    }

    private static IEnumerable<string> EquivalentKeys(string key) => key switch
    {
        "hknetwork" or "network_hike" => ["hknetwork", "network_hike"],
        _ => [key]
    };

    private static object EqualTag(string key, string value) =>
        new object[] { "==", new object[] { "to-string", new object[] { "get", key } }, value };

    private static IEnumerable<object> RelationMatches(string key, string value)
    {
        foreach (var candidate in EquivalentKeys(key))
            foreach (var equivalent in EquivalentValues(candidate, value).Distinct(StringComparer.Ordinal))
                yield return EqualTag(candidate, equivalent);
        if (key == "route" && HikingRoutes.Contains(value))
            yield return EqualTag("route_hiking", "yes");
        if (key == "route_hiking" && value == "yes")
            foreach (var route in HikingRoutes) yield return EqualTag("route", route);
    }

    private static IEnumerable<string> EquivalentValues(string key, string value)
    {
        foreach (var alias in LocusMapDisplayProfile.EquivalentValues(key, value)) yield return alias;
        if (key == "route" && HikingRoutes.Contains(value))
            foreach (var spelling in HikingRoutes) yield return spelling;
        if (key != "sac_scale") yield break;
        if (value is { Length: 2 } && value[0] == 'T' && value[1] is >= '1' and <= '6')
            yield return SacLevels[value[1] - '1'];
        else if (Array.IndexOf(SacLevels, value) is >= 0 and var index)
            yield return $"T{index + 1}";
    }

    private static object Logical(string name, IEnumerable<object> inputs, bool empty)
    {
        var items = inputs.ToArray();
        return items.Length switch { 0 => empty, 1 => items[0], _ => new object[] { name }.Concat(items).ToArray() };
    }

    private static string[] Split(string? value) => value?.Split('|', StringSplitOptions.RemoveEmptyEntries) ?? [];
    private static string? Attr(XElement element, string key) => (string?)element.Attribute(key);
    private static double Number(XElement e, string k, double fallback, double min, double max) =>
        Math.Clamp(MapsforgeThemeParser.ReadNumber(e, k, fallback), min, max);
    public static string Color(string? color, string fallback)
    {
        if (color is null || !color.StartsWith('#') || !color.AsSpan(1).ToString().All(Uri.IsHexDigit)) return fallback;
        return color.Length switch { 4 or 7 => color, 9 => "#" + color[3..] + color[1..3], _ => fallback };
    }
}
