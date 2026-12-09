using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace HikingGuide.Infrastructure.Maps.Themes;

public sealed record ThemeStyleLayer(string Id, bool Visible, bool Enabled, string? Parent,
    IReadOnlyDictionary<string, string> Names, string[] Categories, string[] Overlays)
{
    public string Label(string fallback) => Names.GetValueOrDefault("zh") ??
        Names.GetValueOrDefault("zh-CN") ?? Names.GetValueOrDefault(fallback) ?? Names.Values.FirstOrDefault() ?? Id;
}

public sealed record ThemeInstruction(string Id, int Order, XElement Xml);
public sealed record ThemeRule(string Id, string? ParentId, int Order, XElement Xml,
    ThemeInstruction[] Instructions, ThemeRule[] Children)
{
    public IEnumerable<ThemeRule> Flatten() => new[] { this }.Concat(Children.SelectMany(rule => rule.Flatten()));
}

public sealed record MapsforgeTheme(string Id, string Name, string PackageHash, string XmlPath, XDocument Original,
    int Version, string DefaultMode, string Language, ThemeStyleLayer[] Menu, ThemeRule[] Rules, string? EditRevision = null)
{
    public IEnumerable<ThemeRule> AllRules => Rules.SelectMany(rule => rule.Flatten());
    public string ExportXml() => Original.ToString(SaveOptions.DisableFormatting);
    public IEnumerable<ThemeStyleLayer> Modes => Menu.Where(layer => layer.Visible);
    public string? DeclaredVersion
    {
        get
        {
            var header = string.Join("\n", Original.Nodes().OfType<XComment>().Select(comment => comment.Value));
            var match = Regex.Match(header, @"(?im)^\s*(?:Version|版本)\s*[:：]\s*(\d+(?:\.\d+)+)");
            return match.Success ? match.Groups[1].Value : null;
        }
    }

    public (HashSet<string> Categories, ThemeStyleLayer[] Options) Select(string? mode, IReadOnlyDictionary<string, bool>? overrides)
    {
        var byId = Menu.ToDictionary(layer => layer.Id, StringComparer.Ordinal);
        var categories = new HashSet<string>(StringComparer.Ordinal);
        var options = new Dictionary<string, ThemeStyleLayer>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Add(string id)
        {
            if (!visited.Add(id) || !byId.TryGetValue(id, out var layer)) return;
            if (layer.Parent is { Length: > 0 } parent) Add(parent);
            categories.UnionWith(layer.Categories);
            foreach (string option in layer.Overlays)
            {
                if (!byId.TryGetValue(option, out var child)) continue;
                options.TryAdd(option, child);
                if (overrides?.GetValueOrDefault(option, child.Enabled) ?? child.Enabled) Add(option);
            }
        }
        Add(mode ?? DefaultMode);
        return (categories, options.Values.ToArray());
    }
}

public static class MapsforgeThemeParser
{
    internal static double ReadNumber(XElement element, XName attribute, double fallback)
    {
        var value = ((string?)element.Attribute(attribute))?.Trim();
        // Locus themes allow density-independent lengths. MapLibre paints in logical pixels.
        if (value?.EndsWith("dp", StringComparison.Ordinal) == true && attribute.NamespaceName.Length == 0 &&
            attribute.LocalName is "stroke-width" or "font-size" or "radius" or "dy" or "symbol-width" or
                "symbol-height" or "text-wrap-width" or "repeat-gap")
            value = value[..^2];
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) &&
            double.IsFinite(number) ? number : fallback;
    }

    internal static IEnumerable<string> MenuDependencies(XElement layer)
    {
        if ((string?)layer.Attribute("parent") is { Length: > 0 } parent) yield return parent;
        foreach (var overlay in layer.Elements(layer.Name.Namespace + "overlay"))
            if ((string?)overlay.Attribute("id") is { Length: > 0 } id) yield return id;
    }

    public static XDocument Read(Stream stream, long maxCharacters = 8_000_000)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = maxCharacters
        });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
    }

    public static MapsforgeTheme Parse(Stream xml, string id, string name, string hash, string path,
        bool personal = false, string? editRevision = null)
    {
        var document = Read(xml);
        var root = document.Root;
        if (root?.Name.LocalName != "rendertheme" ||
            root.Name.NamespaceName is not ("" or "http://mapsforge.org/renderTheme") ||
            !int.TryParse((string?)root.Attribute("version"), CultureInfo.InvariantCulture, out var version))
            throw new InvalidDataException("不是有效的 Mapsforge rendertheme。");
        int order = 0;
        var ns = root.Name.Namespace;
        foreach (var rule in root.DescendantsAndSelf())
        {
            const string marker = ThemeEditDocument.MetadataMarker;
            var preceding = rule.PreviousNode;
            while (preceding is XText text && string.IsNullOrWhiteSpace(text.Value)) preceding = preceding.PreviousNode;
            var comment = (rule == root ? rule.FirstNode : preceding) as XComment;
            if (comment?.Value.StartsWith(marker, StringComparison.Ordinal) != true) continue;
            if (comment is null || comment.Value.Length > 4_096) continue;
            try
            {
                using var metadata = new MemoryStream(Convert.FromBase64String(comment.Value[marker.Length..]));
                var style = Read(metadata, 4_096).Root;
                if (style?.Name != "style") continue;
                foreach (var attribute in style.Attributes().Where(attribute =>
                             attribute.Name.NamespaceName.Length == 0 && ThemeEditDocument.PortableStyleMetadata.Contains(attribute.Name.LocalName)))
                    rule.SetAttributeValue(ThemeEditDocument.Extension(attribute.Name.LocalName), attribute.Value);
                comment.Remove();
            }
            catch (Exception error) when (error is FormatException or XmlException) { }
        }
        string? Value(XElement element, string key) => (string?)element.Attribute(key);
        ThemeRule Build(XElement element, string ruleId, string? parent, int depth)
        {
            if (personal) ruleId = (string?)element.Attribute(ThemeEditDocument.Identity) ?? ruleId;
            if (depth > 64 || ++order > 100_000) throw new InvalidDataException("主题规则过深或过多。");
            var sequence = order;
            var instructions = new List<ThemeInstruction>();
            var children = new List<ThemeRule>();
            var index = 0;
            foreach (var child in element.Elements())
            {
                string childId = ruleId + "." + (++index).ToString(CultureInfo.InvariantCulture);
                if (child.Name == ns + "rule") children.Add(Build(child, childId, ruleId, depth + 1));
                else instructions.Add(new(personal ? (string?)child.Attribute(ThemeEditDocument.Identity) ?? childId : childId,
                    ++order, child));
            }
            return new(ruleId, parent, sequence, element, instructions.ToArray(), children.ToArray());
        }
        var menu = root.Element(ns + "stylemenu");
        var layers = menu?.Elements(ns + "layer").Select(layer => new ThemeStyleLayer(
            Value(layer, "id") ?? throw new InvalidDataException("主题菜单 layer 缺少 id。"),
            Value(layer, "visible") == "true", Value(layer, "enabled") == "true", Value(layer, "parent"),
            layer.Elements(ns + "name").GroupBy(n => Value(n, "lang") ?? "").ToDictionary(g => g.Key, g => Value(g.Last(), "value") ?? ""),
            layer.Elements(ns + "cat").Select(n => Value(n, "id")).OfType<string>().ToArray(),
            layer.Elements(ns + "overlay").Select(n => Value(n, "id")).OfType<string>().ToArray())).ToArray() ?? [];
        if (layers.Select(l => l.Id).Distinct().Count() != layers.Length) throw new InvalidDataException("主题菜单 ID 重复。");
        var rules = root.Elements(ns + "rule").Select((element, i) => Build(element, "r" + (i + 1), null, 1)).ToArray();
        var defaultMode = menu?.Attribute("defaultvalue")?.Value ?? "";
        if (!layers.Any(l => l.Id == defaultMode)) defaultMode = layers.FirstOrDefault(l => l.Visible)?.Id ?? "";
        return new(id, name, hash, path, document, version, defaultMode, menu?.Attribute("defaultlang")?.Value ?? "en", layers, rules, editRevision);
    }
}
