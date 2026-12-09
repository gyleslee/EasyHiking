using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace HikingGuide.Infrastructure.Maps.Themes;

public sealed record ThemeIconOption(string Name, ThemeAsset Asset, IReadOnlyList<string> Sources, IReadOnlyList<string> Tags)
{
    public string Display => $"{Name}  ·  {string.Join("、", Sources)}";
}

public static class ThemeIconCatalog
{
    public const string PersonalIconRequirements =
        "PNG 或静态 SVG，单个文件不超过 1 MiB。PNG 宽高各 1–512 像素，推荐 48×48 或 64×64 透明底。SVG 须有有效 viewBox 或明确的宽高，尺寸各不超过 4096，可使用 px。SVG 请内嵌矢量路径，去除脚本、动画、外链和嵌入图片。";

    public static ThemeIconOption ImportPersonal(string source, string library)
    {
        var icon = ReadPersonalIcon(source);
        Directory.CreateDirectory(library);
        string stem = Path.GetFileNameWithoutExtension(source);
        string filename = icon.Asset.Id + "-" + stem[..Math.Min(100, stem.Length)] + Path.GetExtension(source).ToLowerInvariant();
        string path = Directory.EnumerateFiles(library, icon.Asset.Id + "-*").FirstOrDefault() ?? Path.Combine(library, filename);
        if (!File.Exists(path))
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, icon.Asset.Bytes);
                File.Move(temporary, path);
            }
            catch (IOException) when (File.Exists(path)) { }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return ReadPersonalIcon(path);
    }

    public static IEnumerable<ThemeIconOption> ReadPersonal(string library)
    {
        if (!Directory.Exists(library)) yield break;
        foreach (var file in Directory.EnumerateFiles(library).Where(file =>
                     Path.GetExtension(file).ToLowerInvariant() is ".png" or ".svg"))
        {
            ThemeIconOption icon;
            try { icon = ReadPersonalIcon(file); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
            { continue; }
            yield return icon;
        }
    }

    private static ThemeIconOption ReadPersonalIcon(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 1024 * 1024) throw new InvalidDataException("图标文件超过 1 MiB。");
        string name = Path.GetFileName(path);
        var asset = ThemePackage.ReadPersonalImage(name, stream);
        if (asset.Mime == "image/png")
        {
            if (BinaryPrimitives.ReadUInt32BigEndian(asset.Bytes.AsSpan(16)) > 512 ||
                BinaryPrimitives.ReadUInt32BigEndian(asset.Bytes.AsSpan(20)) > 512)
                throw new InvalidDataException("PNG 的宽和高都须在 1–512 像素之间。");
        }
        else
        {
            var element = XElement.Parse(Encoding.UTF8.GetString(asset.Bytes));
            var box = ((string?)element.Attribute("viewBox"))?.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries);
            bool Number(string? raw, out double number) =>
                double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);
            bool Dimension(string? raw) => Number(raw?.Trim().Replace("px", "", StringComparison.Ordinal), out double size) &&
                size is > 0 and <= 4096;
            if (box is not null
                ? box.Length != 4 || !Number(box[0], out _) || !Number(box[1], out _) || !Dimension(box[2]) || !Dimension(box[3])
                : !Dimension((string?)element.Attribute("width")) || !Dimension((string?)element.Attribute("height")))
                throw new InvalidDataException("SVG 需要有效的 viewBox 或明确的宽和高，尺寸须大于 0 且不超过 4096。");
        }
        string title = Path.GetFileNameWithoutExtension(name);
        if (title.StartsWith(asset.Id + "-", StringComparison.Ordinal)) title = title[(asset.Id.Length + 1)..];
        return new(title, asset with { Path = title + Path.GetExtension(name) }, ["个人图标"], []);
    }

    public static IReadOnlyList<ThemeIconOption> Read(IEnumerable<(MapsforgeTheme Theme, ThemePackage Package)> sources,
        bool patterns = false)
    {
        var icons = new Dictionary<string, (ThemeAsset Asset, HashSet<string> Origins, HashSet<string> Tags)>(StringComparer.Ordinal);
        foreach (var (theme, package) in sources)
        {
            foreach (var rule in theme.Rules) Walk(rule, [], theme, package);
        }
        return icons.Values.Select(icon =>
        {
            var name = ThemeFeatureCatalog.All.FirstOrDefault(feature => icon.Tags.Contains(feature.Key + "=" + feature.Value))?.Name;
            var file = Path.GetFileNameWithoutExtension(icon.Asset.Path);
            return new ThemeIconOption(name is null ? file : $"{name} · {file}", icon.Asset, icon.Origins.Order().ToArray(), icon.Tags.Order().ToArray());
        }).OrderBy(option => option.Name, StringComparer.CurrentCulture).ToArray();

        void Walk(ThemeRule rule, string[] inherited, MapsforgeTheme theme, ThemePackage package)
        {
            var keys = ((string?)rule.Xml.Attribute("k") ?? "").Split('|');
            var values = ((string?)rule.Xml.Attribute("v") ?? "").Split('|');
            var tags = inherited.Concat(from key in keys where key.Length > 0 && key != "*"
                                        from value in values where value.Length > 0 && value is not ("*" or "~" or "-")
                                        select key + "=" + value).Distinct().ToArray();
            foreach (var instruction in rule.Instructions)
            {
                var node = instruction.Xml;
                bool use = patterns ? node.Name.LocalName == "area" : node.Name.LocalName is "symbol" or "lineSymbol";
                if (!use || (string?)node.Attribute("src") is not { } reference) continue;
                try
                {
                    var asset = package.Resolve(theme, reference);
                    var hash = asset.Mime == "image/svg+xml" ? CanonicalSvgHash(asset) : asset.Id;
                    if (!icons.TryGetValue(hash, out var option))
                        icons.Add(hash, option = (asset, new(StringComparer.Ordinal), new(StringComparer.Ordinal)));
                    option.Origins.Add(theme.Name);
                    option.Tags.UnionWith(tags);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or System.Xml.XmlException or ArgumentException) { }
            }
            foreach (var child in rule.Children) Walk(child, tags, theme, package);
        }
    }

    private static string CanonicalSvgHash(ThemeAsset asset)
    {
        // SafeSvg has already stripped the DTD and rejected active or external content.
        var root = XElement.Parse(Encoding.UTF8.GetString(asset.Bytes));
        var key = new StringBuilder();
        Append(root);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())));

        void Token(string value) => key.Append(value.Length).Append(':').Append(value);
        void Append(XElement node)
        {
            key.Append('<');
            Token(node.Name.ToString());
            foreach (var attribute in node.Attributes().Where(a => !a.IsNamespaceDeclaration).OrderBy(a => a.Name.ToString(), StringComparer.Ordinal))
            {
                Token(attribute.Name.ToString());
                Token(attribute.Value.Trim());
            }
            key.Append('>');
            foreach (var content in node.Nodes())
            {
                if (content is XElement child) Append(child);
                else if (content is XText text) Token(text.Value);
            }
            key.Append('/');
        }
    }
}
