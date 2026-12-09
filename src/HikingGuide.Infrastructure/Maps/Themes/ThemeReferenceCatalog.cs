using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

namespace HikingGuide.Infrastructure.Maps.Themes;

/// <summary>Optional local Vespucci reference archive. Its assets have independent source and licence notices.</summary>
public sealed class ThemeReferenceCatalog
{
    public const string FileName = "Vespucci-reference.zip";
    private readonly string _path;
    private sealed record Index(ThemeFeatureKind[] Features, IconEntry[] Icons, StyleEntry[] Styles);
    private sealed record IconEntry(string Path, string Tag, string? Name);
    private sealed record StyleEntry(string Source, string Tag, string Color, int Opacity, string Width, string Dash, string Min);
    private readonly Index _index = new([], [], []);
    public string? Error { get; }
    public IReadOnlyList<ThemeFeatureKind> Features { get; } = ThemeFeatureCatalog.All;

    public ThemeReferenceCatalog(string themeDirectory)
    {
        _path = Path.Combine(themeDirectory, FileName);
        if (!File.Exists(_path)) return;
        try
        {
            using var archive = ZipFile.OpenRead(_path);
            var entry = archive.GetEntry("reference.json");
            if (entry is null || entry.Length > 2 * 1024 * 1024)
                throw new InvalidDataException("Vespucci 参考库索引无效。");
            using var input = entry.Open();
            var index = JsonSerializer.Deserialize<Index>(input) ?? throw new InvalidDataException("Vespucci 参考库索引为空。");
            if (index.Features.Length > 4000 || index.Icons.Length > 8000 || index.Styles.Length > 4000)
                throw new InvalidDataException("Vespucci 参考库超出索引限制。");
            _index = index;
            var original = ThemeFeatureCatalog.All.ToDictionary(feature => feature.Id);
            var translated = index.Features
                .Where(feature => !string.IsNullOrWhiteSpace(feature.Name) && !string.IsNullOrWhiteSpace(feature.Group))
                .DistinctBy(feature => feature.Id).ToDictionary(feature => feature.Id);
            Features = translated.Values.Select(feature => original.TryGetValue(feature.Id, out var item)
                    ? feature with { Name = item.Name } : feature)
                .Concat(original.Values.Where(feature => !translated.ContainsKey(feature.Id))).ToArray();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { Error = error.Message; }
    }

    public IReadOnlyList<ThemeIconOption> ReadIcons()
    {
        if (_index.Icons.Length == 0) return [];
        using var archive = ZipFile.OpenRead(_path);
        var result = new List<ThemeIconOption>();
        var names = Features.GroupBy(feature => feature.Key + "=" + feature.Value)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.Ordinal);
        foreach (var group in _index.Icons.GroupBy(icon => icon.Path, StringComparer.Ordinal))
        {
            var path = group.Key;
            if (path != "icons/" + Path.GetFileName(path) || !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                archive.GetEntry(path) is not { Length: > 0 and <= 512 * 1024 } entry) continue;
            using var stream = entry.Open();
            try
            {
                var asset = ThemePackage.ReadPersonalImage("vespucci-" + Path.GetFileName(path), stream);
                var tags = group.Select(icon => icon.Tag).Distinct().ToArray();
                var name = tags.Select(tag => names.GetValueOrDefault(tag)).FirstOrDefault(value => value is not null)
                    ?? group.Select(icon => icon.Name).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                    ?? "OSM 图标";
                result.Add(new($"{name} · {Path.GetFileNameWithoutExtension(path)}", asset, ["Vespucci-GL"], tags));
            }
            catch (InvalidDataException) { }
        }
        return result;
    }

    public IReadOnlyDictionary<string, byte[]> ReadNotices()
    {
        var notices = new Dictionary<string, byte[]>();
        if (!File.Exists(_path)) return notices;
        using var archive = ZipFile.OpenRead(_path);
        foreach (var name in new[] { "SOURCE.txt", "LICENSE.txt", "LICENSE-Apache.txt", "LICENSE-GPL3.txt", "josm-contributors.txt" })
        {
            if (archive.GetEntry(name) is not { Length: > 0 and <= 64 * 1024 } entry) continue;
            using var input = entry.Open();
            using var buffer = new MemoryStream();
            input.CopyTo(buffer);
            notices.Add(name, buffer.ToArray());
        }
        return notices;
    }

    public IEnumerable<ThemeVisualPreset> StylesFor(ThemeFeatureKind feature)
    {
        var basis = ThemeVisualStyle.Default(feature, "shape");
        foreach (var sample in _index.Styles.Where(item => item.Source == feature.Source &&
                     item.Tag == feature.Key + "=" + feature.Value).Distinct())
        {
            var min = int.TryParse(sample.Min, CultureInfo.InvariantCulture, out int threshold) ? Math.Clamp(threshold, 0, 22) : basis.Min;
            var width = double.TryParse(sample.Width, CultureInfo.InvariantCulture, out double factor) && double.IsFinite(factor)
                ? Math.Clamp(factor * 1.4, .1, 28) : basis.Size;
            yield return new("Color Round 地物样式", "Vespucci-GL", basis with
            {
                Color = ThemeVisualStyle.Rgb(sample.Color, basis.Color), Size = width, Min = min,
                Opacity = Math.Clamp(sample.Opacity, 0, 100), Pattern = string.IsNullOrEmpty(sample.Dash) ? "solid" : "custom",
                DashArray = sample.Dash
            });
        }
    }
}
