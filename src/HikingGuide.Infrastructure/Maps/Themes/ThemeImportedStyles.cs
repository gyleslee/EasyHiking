using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace HikingGuide.Infrastructure.Maps.Themes;

public sealed record ThemePresetPass(int Min, int Max, XElement[] Conditions, XElement[] Instructions)
{
    public XElement ToRule(XNamespace ns, Func<XElement, XElement> copy)
    {
        var rule = new XElement(ns + "rule", new XAttribute("e", "any"), new XAttribute("k", "*"),
            new XAttribute("v", "*"), new XAttribute("zoom-min", Min), new XAttribute("zoom-max", Max));
        var parent = rule;
        foreach (var condition in Conditions)
        {
            var child = new XElement(ns + "rule", condition.Attributes().Select(a => new XAttribute(a)));
            parent.Add(child);
            parent = child;
        }
        foreach (var item in Instructions) parent.Add(copy(item));
        return rule;
    }
}

public sealed record ThemeImportedStyle(string Id, MapsforgeTheme Theme, ThemePackage Package,
    string[] Modes, ThemePresetPass[] Shape, ThemePresetPass[] Names, string? Variant = null)
{
    public string Label => Theme.Name + (Variant is null ? "" : $"（{Variant}）") +
        (Modes.Length is 0 ? "" : " · " + string.Join("／", Modes));
    public int Minimum => Shape.Concat(Names).Min(pass => pass.Min);
    public int Maximum => Shape.Concat(Names).Max(pass => pass.Max);

    public IEnumerable<XElement> RulesFor(string channel, XNamespace ns, Func<XElement, XElement> copy) =>
        (channel == "name" ? Names : Shape).Select(pass => pass.ToRule(ns, copy));
}

/// <summary>Extracts all matching rendering passes for a feature in each stylemenu mode.</summary>
public static class ThemeImportedStyles
{
    public static (ThemePresetPass[] Shape, ThemePresetPass[] Names) ReadCurrent(ThemeFeatureKind feature,
        MapsforgeTheme theme, string mode, IReadOnlyDictionary<string, bool>? options)
    {
        var active = theme.Select(mode, options).Categories;
        bool Allowed(XElement item) =>
            (string?)item.Attribute(ThemeEditDocument.Extension("enabled")) != "false" &&
            ((string?)item.Attribute("cat") is not { Length: > 0 } category ||
                theme.Menu.Length == 0 || active.Contains(category));
        var shape = new List<ThemePresetPass>();
        var names = new List<ThemePresetPass>();
        foreach (var rule in theme.Rules.Where(rule => rule.Xml.Attribute(ThemeFeatureCatalog.Channel) is null))
            Walk(rule, 0, 22, false, null, [], feature, Allowed, shape, names);
        foreach (var rule in theme.Rules.Where(rule => (string?)rule.Xml.Attribute(ThemeFeatureCatalog.Element) == feature.Id))
        {
            if ((string?)rule.Xml.Attribute(ThemeFeatureCatalog.Channel) == "name")
            {
                names.Clear();
                Walk(rule, 0, 22, false, null, [], feature, Allowed, [], names);
            }
            else if ((string?)rule.Xml.Attribute(ThemeFeatureCatalog.Channel) == "shape")
            {
                shape.Clear();
                Walk(rule, 0, 22, false, null, [], feature, Allowed, shape, []);
            }
        }
        return (shape.ToArray(), names.ToArray());
    }

    public static IReadOnlyList<ThemeImportedStyle> For(ThemeFeatureKind feature,
        IEnumerable<(MapsforgeTheme Theme, ThemePackage Package)> sources)
    {
        var results = new Dictionary<(string Package, string Theme, string Hash), ThemeImportedStyle>();
        foreach (var (theme, package) in sources)
        {
            var modes = theme.Modes.Select(mode => (mode.Id, ModeLabel(mode.Label(theme.Language)))).ToList();
            if (modes.Count == 0) modes.Add((theme.DefaultMode, ""));
            foreach (var (id, label) in modes)
            {
                var (shape, names) = ReadCurrent(feature, theme, id, null);
                if (shape.Length + names.Length == 0) continue;

                var hash = Signature(shape, names, theme, package);
                var key = (theme.PackageHash, theme.Name, hash);
                string[] labels = label.Length == 0 ? [] : [label];
                if (results.TryGetValue(key, out var previous))
                    results[key] = previous with { Modes = previous.Modes.Concat(labels).Distinct().ToArray() };
                else
                    results.Add(key, new(theme.PackageHash + ":" + feature.Id + ":" + hash,
                        theme, package, labels, shape, names));
            }
        }
        return results.Values.GroupBy(style => style.Label).SelectMany(group => group.Count() == 1 ? group :
            group.Select(style => style with { Variant = Path.GetFileNameWithoutExtension(style.Theme.XmlPath) }))
            .OrderBy(p => p.Label, StringComparer.CurrentCulture).ToArray();
    }

    private static string ModeLabel(string label) => label.ToLowerInvariant() switch
    {
        "hiking" => "徒步", "cycling" => "骑行", "city" => "城市",
        "mountain bike" => "山地骑行", _ => label
    };

    public static bool MatchesPreview(XElement condition, ThemeFeatureKind feature)
    {
        if ((string?)condition.Attribute("closed") == "yes" && feature.Geometry != "面") return false;
        string[] keys = ((string?)condition.Attribute("k") ?? "*").Split('|');
        string[] values = ((string?)condition.Attribute("v") ?? "*").Split('|');
        if (keys.Contains("*")) return true;
        var tags = keys.Select(key => (Key: key, Value: key == feature.Key ? feature.Value :
            feature.Tags.FirstOrDefault(tag => tag.Key == key).Value ?? (key switch
        {
            "surface" when feature.Key == "highway" => feature.Value is "path" or "track" ? "unpaved" : "asphalt",
            "route_hiking" or "route_label_hiking" when feature.Key == "route" => "yes",
            _ => null
        }))).Where(tag => tag.Value is not null).ToArray();
        bool hit = tags.Any(tag => values.Contains("*") ||
            LocusMapDisplayProfile.EquivalentValues(tag.Key, tag.Value!).Any(values.Contains));
        return values.Contains("-") ? !hit : hit || values.Contains("~") && tags.Length == 0;
    }

    private static void Walk(ThemeRule rule, int min, int max, bool matched, string[]? parentKeys,
        XElement[] conditions, ThemeFeatureKind feature, Func<XElement, bool> allowed,
        List<ThemePresetPass> shape, List<ThemePresetPass> names)
    {
        var node = rule.Xml;
        if (!allowed(node) || (string?)node.Attribute("e") is { } e &&
            e != "any" && e != (feature.Geometry == "点" ? "node" : "way") ||
            feature.Geometry == "面" && (string?)node.Attribute("closed") == "no") return;
        min = Math.Max(min, (int)ThemeVisualStyle.ReadNumber(node, "zoom-min", 0));
        max = Math.Min(max, (int)ThemeVisualStyle.ReadNumber(node, "zoom-max", 22));
        if (min > max) return;

        string[] keys = ((string?)node.Attribute("k") ?? "*").Split('|');
        string[] values = ((string?)node.Attribute("v") ?? "*").Split('|');
        if (keys.Contains("*") && !values.Contains("*"))
        {
            if (parentKeys is null) return;
            keys = parentKeys;
        }
        bool negative = values.Contains("-");
        bool optional = values.Contains("~");
        bool featureKey = keys.Contains(feature.Key);
        bool knownValue = featureKey && (values.Contains("*") ||
            LocusMapDisplayProfile.EquivalentValues(feature.Key, feature.Value).Any(values.Contains));
        bool hiking = feature.Key == "route" && feature.Value is "hiking" or "foot" or "walking" &&
            keys.Any(key => key is "route_hiking" or "route_label_hiking") && values.Any(v => v is "*" or "yes");
        if (keys.Length == 1 && featureKey && (negative ? knownValue : !knownValue)) return;
        matched |= !negative && (knownValue || hiking);
        var closure = (string?)node.Attribute("closed");
        // Once the outer override selects the feature, exact tag and geometry
        // predicates add no further condition. Keep access, surface and other refinements.
        if (closure is "yes" or "no" && feature.Geometry != "面" ||
            !(keys.Contains("*") && values.Contains("*")) &&
            !(keys.Length == 1 && featureKey && !negative && !optional &&
                (values.Contains(feature.Value) || values.Contains("*"))))
        {
            var condition = new XElement("rule",
                new XAttribute("e", "any"), new XAttribute("k", string.Join("|", keys)),
                new XAttribute("v", string.Join("|", values)));
            if (closure is "yes" or "no") condition.SetAttributeValue("closed", closure);
            conditions = [.. conditions, condition];
        }

        if (matched)
        {
            var instructions = rule.Instructions.Select(entry => entry.Xml).Where(item => allowed(item) &&
                (string?)item.Attribute("display") != "never").ToArray();
            bool Name(XElement item) => item.Name.LocalName is "caption" or "pathText" &&
                (string?)item.Attribute("k") is { Length: > 0 };
            bool Shape(XElement item) => feature.Geometry switch
            {
                "点" => item.Name.LocalName is "symbol" or "circle",
                "面" => item.Name.LocalName is "area" or "line" or "symbol",
                _ => item.Name.LocalName is "line" or "lineSymbol" or "symbol"
            };
            Append(shape, instructions.Where(Shape));
            Append(names, instructions.Where(Name));
            void Append(List<ThemePresetPass> target, IEnumerable<XElement> items)
            {
                var selected = items.ToArray();
                if (selected.Length > 0) target.Add(new(min, max, conditions, selected));
            }
        }
        var childKeys = keys.Contains("*") || negative || optional ? parentKeys : keys;
        foreach (var child in rule.Children)
            Walk(child, min, max, matched, childKeys, conditions, feature, allowed, shape, names);
    }

    private static string Signature(ThemePresetPass[] shape, ThemePresetPass[] names,
        MapsforgeTheme theme, ThemePackage package)
    {
        var buffer = new StringBuilder();
        foreach (string attribute in new[] { "base-stroke-width", "base-text-size" })
            buffer.Append(ThemeVisualStyle.ReadNumber(theme.Original.Root!, attribute, 1).ToString("R", CultureInfo.InvariantCulture)).Append('|');
        foreach (var channel in new[] { shape, names })
        {
            var parts = channel.Select(pass => (Pass: pass, Conditions: string.Concat(pass.Conditions.Select(Xml).Order(StringComparer.Ordinal)),
                Draw: pass.Instructions.Select(Xml).ToArray())).ToArray();
            for (int zoom = 0; zoom <= 22; zoom++)
            {
                buffer.Append('Z').Append(zoom).Append(':');
                foreach (var part in parts.Where(part => zoom >= part.Pass.Min && zoom <= part.Pass.Max))
                    foreach (var draw in part.Draw) buffer.Append(part.Conditions).Append(draw);
                buffer.AppendLine();
            }
            buffer.AppendLine();
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buffer.ToString()))).ToLowerInvariant();

        string Xml(XElement element) => new XElement(element.Name.LocalName,
            element.Attributes().Where(a => !a.IsNamespaceDeclaration && a.Name.LocalName != "cat" &&
                a.Name != ThemeEditDocument.Extension("id"))
                .OrderBy(a => a.Name.ToString(), StringComparer.Ordinal)
                .Select(a => new XAttribute(a.Name, Normalize(a, element.Name.LocalName == "rule"))))
            .ToString(SaveOptions.DisableFormatting);
        string Normalize(XAttribute attribute, bool condition)
        {
            string value = attribute.Value;
            return attribute.Name.LocalName switch
            {
                "k" or "v" when condition => string.Join("|", value.Split('|').Distinct().Order(StringComparer.Ordinal)),
                "src" => AssetIdentity(value),
                "stroke" or "fill" => value.ToLowerInvariant(),
                "stroke-width" or "radius" or "symbol-width" or "symbol-height" or "symbol-percent" or
                    "dy" or "font-size" or "text-wrap-width" or "priority" or "repeat-gap" or "repeat-start" =>
                    double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                        ? number.ToString("R", CultureInfo.InvariantCulture) : value,
                _ => value
            };
        }
        string AssetIdentity(string reference)
        {
            try { return package.Resolve(theme, reference).Id; }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or System.Xml.XmlException)
            { return reference; }
        }
    }
}
