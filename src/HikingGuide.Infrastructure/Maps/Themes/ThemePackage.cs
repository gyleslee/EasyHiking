using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace HikingGuide.Infrastructure.Maps.Themes;

public sealed record ThemeAsset(string Id, string Path, string Mime, byte[] Bytes);
public sealed class ThemePackage
{
    public static string EmptyHash { get; } = new('0',64);
    private const long MaxTotal = 128L * 1024 * 1024;
    private const int MaxEntry = 8 * 1024 * 1024;
    private readonly Dictionary<string, byte[]> _files;
    private readonly Dictionary<string, ThemeAsset> _assets = new(StringComparer.OrdinalIgnoreCase);
    public string Hash { get; }
    public IReadOnlyList<MapsforgeTheme> Themes { get; }
    public IReadOnlyList<string> Ignored { get; }
    public IEnumerable<string> Paths => _files.Keys;

    internal ThemePackage(ThemePackage? original, IReadOnlyDictionary<string,byte[]> additions)
    {
        Hash=original?.Hash ?? EmptyHash;
        Themes=[];
        Ignored=[];
        _files=original is null ? new(StringComparer.OrdinalIgnoreCase) : new(original._files,StringComparer.OrdinalIgnoreCase);
        long size=_files.Values.Sum(data=>data.LongLength);
        foreach(var (name,bytes) in additions)
        {
            string path=Normalize(name);
            if(!IsImage(path) || bytes.Length>MaxEntry || (size+=bytes.LongLength)>MaxTotal ||
                _files.Count>=4096) throw new InvalidDataException("个人主题图片超过资源限额。");
            _files[path]=bytes;
        }
    }

    public ThemePackage(string path, string title)
    {
        using var input = File.OpenRead(path);
        if (input.Length > MaxTotal) throw new InvalidDataException("主题包超过 128 MiB。");
        Hash = Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
        input.Position = 0;
        _files = new(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ignored = new List<string>();
        if (Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            if (zip.Entries.Count > 4096) throw new InvalidDataException("主题包文件数量超过上限。");
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                string name = Normalize(entry.FullName.TrimEnd('/', '\\'));
                if (!seen.Add(name)) throw new InvalidDataException("主题包有重复路径：" + name);
                if (((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                    (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("主题包含链接条目：" + name);
                if (entry.Name.Length == 0) continue;
                if (entry.Length > MaxEntry || (total += entry.Length) > MaxTotal ||
                    (entry.Length > 262144 && entry.Length / Math.Max(1, entry.CompressedLength) > 250))
                    throw new InvalidDataException("主题包解压预算超限：" + name);
                if (!Supported(name)) { ignored.Add(name); continue; }
                using var data = entry.Open();
                _files.Add(name, ReadBounded(data));
            }
        }
        else if (Path.GetExtension(path).Equals(".xml", StringComparison.OrdinalIgnoreCase))
        {
            _files.Add(Normalize(Path.GetFileName(path)), ReadBounded(input));
            LoadStandaloneResources(path, _files, ignored);
        }
        else throw new InvalidDataException("请选择 ZIP 或 XML 主题。");
        Ignored = ignored;
        var themes = new List<MapsforgeTheme>();
        foreach (var (name, data) in _files.Where(pair => pair.Key.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = new MemoryStream(data, writable: false);
            var document = MapsforgeThemeParser.Read(stream);
            if (document.Root?.Name.LocalName != "rendertheme") continue;
            stream.Position = 0;
            var themeName = name.Equals("Elements.xml", StringComparison.OrdinalIgnoreCase) && title == "Elevate"
                ? "Elements" : name.Equals("Elevate.xml", StringComparison.OrdinalIgnoreCase) || title != "Elevate" && themes.Count == 0
                    ? title : Path.GetFileNameWithoutExtension(name);
            var id = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Hash + "/" + name))).ToLowerInvariant();
            themes.Add(MapsforgeThemeParser.Parse(stream, id, themeName, Hash, name));
        }
        if (themes.Count == 0) throw new InvalidDataException("主题包内没有可用的 rendertheme XML。");
        Themes = themes;
    }

    private static void LoadStandaloneResources(string path, Dictionary<string, byte[]> files, List<string> ignored)
    {
        using var xml = new MemoryStream(files.Values.Single(), writable: false);
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        long total = files.Values.Single().LongLength;
        foreach (var src in MapsforgeThemeParser.Read(xml).Root!.Descendants().Attributes("src").Select(a => a.Value).Distinct())
        {
            try
            {
                var relative = ResourcePath(Path.GetFileName(path), src);
                if (!IsImage(relative) || files.ContainsKey(relative)) continue;
                var parent = directory;
                var components = relative.Split('/');
                foreach (var part in components)
                {
                    parent = Path.Combine(parent, part);
                    if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("资源路径包含符号链接。");
                }
                using var stream = File.OpenRead(parent);
                if (files.Count >= 4096 || (total += stream.Length) > MaxTotal) throw new InvalidDataException("资源预算超限。");
                files[relative] = ReadBounded(stream);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { ignored.Add(src + " · " + error.Message); }
        }
    }

    private static bool IsImage(string path) => Path.GetExtension(path).ToLowerInvariant() is ".svg" or ".png";
    private static bool Supported(string path) => IsImage(path) ||
        Path.GetExtension(path).ToLowerInvariant() is ".xml" or ".txt" or ".md";

    private static string Normalize(string name)
    {
        name = name.Replace('\\', '/');
        if (name.Length is 0 or > 1024 || name.Any(char.IsControl) || name.Contains(':') ||
            name.Split('/').Any(InvalidSegment))
            throw new InvalidDataException("非法主题路径：" + name);
        return name;
    }

    private static bool InvalidSegment(string part)
    {
        if (part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ')) return true;
        var stem = part.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '0' and <= '9';
    }

    private static byte[] ReadBounded(Stream source)
    {
        using var result = new MemoryStream();
        byte[] buffer = new byte[32768];
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            if (result.Length + read > MaxEntry) throw new InvalidDataException("主题文件超过 8 MiB。");
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }

    internal static string ResourcePath(string xmlPath, string reference)
    {
        // Mapsforge file:/foo is relative to the XML folder in a package.
        if (reference.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            reference = reference[5..];
            if (reference.StartsWith('/') && !reference.StartsWith("//", StringComparison.Ordinal)) reference = reference[1..];
        }
        var relative = Normalize(reference);
        int slash = xmlPath.LastIndexOf('/');
        return slash < 0 ? relative : xmlPath[..(slash + 1)] + relative;
    }

    public ThemeAsset Resolve(MapsforgeTheme theme, string reference) => Resolve(theme.XmlPath,reference);

    internal ThemeAsset Resolve(string xmlPath, string reference)
    {
        var path = ResourcePath(xmlPath, reference);
        if (!IsImage(path) || !_files.TryGetValue(path, out var bytes)) throw new InvalidDataException("未找到 SVG/PNG：" + path);
        lock (_assets)
        {
            if (_assets.TryGetValue(path, out var existing)) return existing;
            bool svg = path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
            if (svg) bytes = SafeSvg(bytes);
            else CheckPng(bytes);
            var id = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return _assets[path] = new(id, path, svg ? "image/svg+xml" : "image/png", bytes);
        }
    }

    internal static ThemeAsset ReadPersonalImage(string name,Stream stream)
    {
        name=Normalize(name);
        if(!IsImage(name)) throw new InvalidDataException("只允许导入 SVG 和 PNG。");
        var bytes=ReadBounded(stream);
        bool svg=name.EndsWith(".svg",StringComparison.OrdinalIgnoreCase);
        if(svg)bytes=SafeSvg(bytes);
        else CheckPng(bytes);
        var hash=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new(hash,name,svg?"image/svg+xml":"image/png",bytes);
    }

    private static byte[] SafeSvg(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        // Legacy icons declare the SVG DTD. Ignore the declaration completely and never resolve entities.
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 2_000_000
        });
        var document = XDocument.Load(reader);
        if (document.Root?.Name != XName.Get("svg", "http://www.w3.org/2000/svg"))
            throw new InvalidDataException("SVG 根节点无效。");
        foreach (var element in document.Root.DescendantsAndSelf())
        {
            if (element.Name.LocalName.ToLowerInvariant() is "script" or "foreignobject" or "image" or "style"
                or "animate" or "animatetransform" or "animatemotion" or "set" or "discard")
                throw new InvalidDataException("SVG 包含未经允许的节点：" + element.Name.LocalName);
            foreach (var attribute in element.Attributes().Where(a => !a.IsNamespaceDeclaration))
            {
                var key = attribute.Name.LocalName;
                var value = attribute.Value.Trim();
                if (key.StartsWith("on", StringComparison.OrdinalIgnoreCase) || key == "base" ||
                    key == "href" && !value.StartsWith('#') ||
                    value.Contains("@import", StringComparison.OrdinalIgnoreCase) ||
                    value.Contains("url(", StringComparison.OrdinalIgnoreCase) &&
                    !System.Text.RegularExpressions.Regex.IsMatch(value, @"^url\(#[A-Za-z0-9_.:-]+\)$"))
                    throw new InvalidDataException("SVG 包含远程资源或活动内容。");
            }
        }
        document.Nodes().OfType<XProcessingInstruction>().Remove();
        return System.Text.Encoding.UTF8.GetBytes(document.Root.ToString(SaveOptions.DisableFormatting));
    }

    private static void CheckPng(byte[] data)
    {
        if (data.Length < 33 || !data.AsSpan(0, 8).SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 }) ||
            !data.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16, 4)) is 0 or > 4096 ||
            BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20, 4)) is 0 or > 4096)
            throw new InvalidDataException("PNG 文件头或图像尺寸无效。");
        bool pixels = false;
        for (int position = 8; position <= data.Length - 12;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(position, 4));
            if (length < 0 || length > data.Length - position - 12) break;
            var kind = data.AsSpan(position + 4, 4);
            if (kind.SequenceEqual("IDAT"u8) && length > 0) pixels = true;
            if (kind.SequenceEqual("IEND"u8) && length == 0 && pixels) return;
            position += length + 12;
        }
        throw new InvalidDataException("PNG 缺少完整图像或结束块。");
    }

    public void SaveStandaloneZip(string destination)
    {
        using var stream = File.Create(destination);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (path, bytes) in _files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var member = zip.CreateEntry(path);
            member.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var entryStream = member.Open();
            entryStream.Write(bytes);
        }
    }
}
