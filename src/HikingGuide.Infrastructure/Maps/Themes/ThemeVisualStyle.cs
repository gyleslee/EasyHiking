using System.Globalization;
using System.Xml.Linq;

namespace HikingGuide.Infrastructure.Maps.Themes;

public sealed record ThemeVisualStyle(string Color, double Size, string Pattern, string Outline, double Border,
    int Opacity, bool Visible, int Min, int Max, string? Icon = null, string? Position = null,
    string? FontFamily = null, string? FontStyle = null, double WrapWidth = 0, bool TintIcon = false,
    string? DashArray = null, string LineCap = "round", string LineJoin = "round", int? FillOpacity = null)
{
    public static ThemeVisualStyle Default(ThemeFeatureKind feature, string channel) => channel == "name"
        ? new("#27332D", 12, "solid", "#FFFFFF", 1, 100, true, 13, 22, Position: "below")
        : new(feature.Geometry == "面" ? "#A5CBA5" : "#426B52", feature.Geometry == "点" ? 16 : 2,
            "solid", "#FFFFFF", 0, 100, true, 13, 22);

    public static ThemeVisualStyle FromRule(ThemeFeatureKind feature, string channel, XElement rule)
    {
        var defaults = Default(feature, channel);
        int min = (int)ReadNumber(rule, "zoom-min", defaults.Min), max = (int)ReadNumber(rule, "zoom-max", defaults.Max);
        var body = ThemeFeatureCatalog.StyleBody(rule);
        if (body.Elements().LastOrDefault() is not { } node) return defaults with { Visible = false, Min = min, Max = max };
        string kind = node.Name.LocalName;
        bool isLine = kind == "line";
        var rawColor = (string?)node.Attribute(isLine ? "stroke" : "fill");
        string color = Rgb(rawColor, defaults.Color);
        int alpha = rawColor is { Length: 9 } && byte.TryParse(rawColor.AsSpan(1, 2),
            NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var opacity) ? (int)Math.Round(opacity * 100 / 255d) : 100;
        if (kind == "symbol")
            alpha = (int)Math.Round(100 * Math.Clamp(ReadNumber(node, ThemeEditDocument.Extension("opacity"), 1), 0, 1));
        double size = ReadNumber(node, kind switch { "symbol" => "symbol-width", "area" => "symbol-height", "circle" => "radius", "caption" or "pathText" => "font-size", _ => "stroke-width" }, defaults.Size);
        if (kind == "circle") size *= 2;
        var border = isLine ? body.Elements().FirstOrDefault(n => n != node) : node;
        double width = border is null ? 0 : ReadNumber(border, "stroke-width", 0);
        string dash = (string?)node.Attribute("stroke-dasharray") ?? "";
        int? fillOpacity = null;
        if (kind == "area" && width > 0 && (string?)node.Attribute("stroke") is { } outline)
        {
            int outlineAlpha = outline.Length == 9 && byte.TryParse(outline.AsSpan(1, 2),
                NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var borderAlpha) ? (int)Math.Round(borderAlpha * 100 / 255d) : 100;
            if (outlineAlpha != alpha) { fillOpacity = alpha; alpha = outlineAlpha; }
        }
        return new(color, size, dash switch { "" => "solid", "0.4,3" => "dot", "5,3" => "dash",
                "11,4" => "long-dash", "8,3,1,3" => "dash-dot", _ => "custom" },
            Rgb((string?)border?.Attribute("stroke"), defaults.Outline), isLine ? Math.Max(0, (width - size) / 2) : width,
            alpha, true, min, max, (string?)node.Attribute("src"), (string?)node.Attribute("position"),
            (string?)node.Attribute("font-family"), (string?)node.Attribute("font-style"),
            ReadNumber(node, "text-wrap-width", 0), kind == "symbol" && rawColor is not null, dash,
            (string?)node.Attribute("stroke-linecap") ?? "round", (string?)node.Attribute("stroke-linejoin") ?? "round", fillOpacity);
    }

    public IEnumerable<XElement> Instructions(ThemeFeatureKind feature, string channel, XNamespace ns)
    {
        if (!Visible) yield break;
        string colors = Alpha(Color, Opacity), outline = Alpha(Outline, Opacity);
        if (channel == "name")
        {
            var text = new XElement(ns + (feature.Geometry == "线" ? "pathText" : "caption"), new XAttribute("k", "name"),
                new XAttribute("fill", colors), new XAttribute("font-size", F(Size)), new XAttribute("stroke", outline),
                new XAttribute("stroke-width", F(Border)));
            if (feature.Geometry != "线" && Position is not null) text.SetAttributeValue("position", Position);
            if (FontFamily is not null) text.SetAttributeValue("font-family", FontFamily);
            if (FontStyle is not null) text.SetAttributeValue("font-style", FontStyle);
            if (feature.Geometry != "线" && WrapWidth > 0) text.SetAttributeValue("text-wrap-width", F(WrapWidth));
            yield return text;
        }
        else if (feature.Geometry == "线")
        {
            if (Border > 0) yield return Stroke(outline, Size + 2 * Border);
            yield return Stroke(colors, Size);
        }
        else if (feature.Geometry == "面")
        {
            var area = new XElement(ns + "area", new XAttribute("fill", Alpha(Color, FillOpacity ?? Opacity)));
            if (Icon is not null)
            {
                area.SetAttributeValue("src", Icon);
                area.SetAttributeValue("symbol-height", F(Size));
            }
            if (Border > 0)
            {
                area.SetAttributeValue("stroke", outline);
                area.SetAttributeValue("stroke-width", F(Border));
            }
            yield return area;
        }
        else if (Icon is not null)
        {
            var symbol = new XElement(ns + "symbol", new XAttribute("src", Icon),
                new XAttribute("symbol-width", F(Size)),
                new XAttribute(ThemeEditDocument.Extension("opacity"), F(Opacity / 100d)));
            if (TintIcon) symbol.SetAttributeValue("fill", Color);
            yield return symbol;
        }
        else
        {
            yield return new XElement(ns + "circle", new XAttribute("radius", F(Size / 2)), new XAttribute("fill", colors),
                new XAttribute("stroke", outline), new XAttribute("stroke-width", F(Border)));
        }

        XElement Stroke(string color, double width)
        {
            var line = new XElement(ns + "line", new XAttribute("stroke", color),
                new XAttribute("stroke-width", F(width)), new XAttribute("stroke-linecap", LineCap), new XAttribute("stroke-linejoin", LineJoin));
            var dash = DashPattern(Pattern, DashArray);
            if (!string.IsNullOrWhiteSpace(dash)) line.SetAttributeValue("stroke-dasharray", dash);
            return line;
        }
    }

    public static string? DashPattern(string pattern, string? custom = null) => pattern switch
    {
        "dot" => "0.4,3", "dash" => "5,3", "long-dash" => "11,4", "dash-dot" => "8,3,1,3",
        "custom" => custom, _ => null
    };

    public static string Rgb(string? color, string defaultColor)
    {
        if (color is null || !color.StartsWith('#') || !color[1..].All(Uri.IsHexDigit)) return defaultColor;
        return color.Length switch { 7 => color, 9 => "#" + color[3..], 4 => "#" + string.Concat(color[1..].Select(ch => new string(ch, 2))), _ => defaultColor };
    }

    public static double ReadNumber(XElement node, XName key, double fallback) =>
        MapsforgeThemeParser.ReadNumber(node, key, fallback);

    private static string F(double number) => number.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Alpha(string color, int opacity) => opacity == 100 ? color : $"#{(int)Math.Round(opacity * 255d / 100):X2}{color[1..]}";
}

public sealed record ThemeVisualPreset(string Name, string Origin, ThemeVisualStyle Style)
{
    public override string ToString() => $"{Name} · {Origin}";
    public static IReadOnlyList<ThemeVisualPreset> For(ThemeFeatureKind feature, string channel)
    {
        var basis = ThemeVisualStyle.Default(feature, channel);
        if (channel == "name") return
        [
            new("深蓝地名", "Elevate、花间主题", basis with { Color = "#193480", Size = 10, Border = 1.7 }),
            new("深绿地名", "阿录主题", basis with { Color = "#2E7D32", Size = 12, Border = 2 }),
            new("粗体白边", "易行", basis with { Color = "#263642", Size = 13, Border = 2, FontStyle = "bold" }),
            new("浅色描边文字", "易行", basis with { Color = "#F7F6EE", Outline = "#3B3C35", Border = 1.6 })
        ];
        ThemeVisualPreset[] specialized = (feature.Key, feature.Value) switch
        {
            ("waterway", "river") or ("waterway", "stream") =>
            [
                new("浅蓝细线", "Elevate、花间主题", basis with { Color = "#B3DDFF", Size = feature.Value == "river" ? 1.1 : .6 }),
                new("蓝边浅心", "阿录主题", basis with { Color = "#B5D6F1", Outline = "#1A8DFF", Size = feature.Value == "river" ? 2 : .8, Border = .1 })
            ],
            ("natural", "water") or ("water", _) =>
            [
                new("浅蓝水面", "Elevate、花间主题", basis with { Color = "#B3DDFF", Opacity = 87 }),
                new("灰蓝水面", "阿录主题", basis with { Color = "#B5D6F1" })
            ],
            ("building" or "building:part", _) =>
            [
                new("灰粉填充", "Elevate", basis with { Color = "#E6DFDF" }),
                new("棕色描边", "阿录主题", basis with { Color = "#C48F76", Outline = "#7C523E", Border = .1 }),
                new("砂色填充", "花间主题", basis with { Color = "#DECAB1" })
            ],
            ("highway", "path" or "footway" or "track") =>
            [
                new("棕色虚线", "阿录主题", basis with { Color = "#8C6B4E", Size = .45, Pattern = "dash", Min = 15 }),
                new("灰色细线", "阿录主题", basis with { Color = "#7C8792", Size = .35, Min = 15 })
            ],
            ("landuse", "meadow") =>
            [
                new("淡绿半透", "Elevate", basis with { Color = "#E6FFDB", Opacity = 73 }),
                new("黄绿填充", "阿录主题", basis with { Color = "#E7F2B6" })
            ],
            ("natural", "wood") or ("landuse", "forest") =>
                [new("浅绿填充", "Elevate", basis with { Color = "#A5CBA5" })],
            ("natural", "spring") => [new("蓝色圆点", "Elevate、花间主题", basis with { Color = "#0080FF", Size = 8 })],
            ("route", "hiking" or "foot") =>
                [new("黄绿色路线", "Elevate、花间主题", basis with { Color = "#F0FF00", Opacity = 88, Size = .9 })],
            ("boundary", "administrative") =>
                [new("紫色虚线", "阿录主题", basis with { Color = "#CC00FF", Opacity = 50, Size = .5, Pattern = "dash" })],
            _ => []
        };
        ThemeVisualPreset[] general = feature.Geometry switch
        {
            "线" =>
            [
                new("双层道路", "易行", basis with { Color = "#F8F4E7", Outline = "#65717A", Size = 2, Border = .6 }),
                new("灰色细虚线", "易行", basis with { Color = "#5E6268", Size = 1.1, Pattern = "dash" }),
                new("棕色点线", "易行", basis with { Color = "#7B4A30", Size = 1.8, Pattern = "dot" })
            ],
            "面" =>
            [
                new("淡绿填充", "易行", basis with { Color = "#A8C48D", Outline = "#6E865F", Border = .5 }),
                new("半透明灰蓝", "易行", basis with { Color = "#89A8BE", Outline = "#536D80", Border = .6, Opacity = 58 }),
                new("仅边框", "易行", basis with { Color = "#F8ECD4", Outline = "#8B6947", Border = 1.2, FillOpacity = 0 })
            ],
            _ =>
            [
                new("蓝色白边圆点", "易行", basis with { Color = "#2475A8", Size = 9, Border = 1.2 }),
                new("棕色双层圆点", "易行", basis with { Color = "#75462E", Outline = "#FFF6E2", Size = 12, Border = 2 })
            ]
        };
        return specialized.Concat(general).ToArray();
    }
}
