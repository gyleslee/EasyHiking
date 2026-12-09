using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HikingGuide.Application.Maps;
using NetTopologySuite.Geometries;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public sealed record SpatialSearchCategory(string Name, string Selector, bool SelectedByDefault = true)
{
    public override string ToString() => Name;
}

public sealed record SpatialSearchHit(string FeatureId, string Name, string Category, SpatialSearchMatch Match,
    string Source, string[] OtherSources, double? ElevationMeters, IReadOnlyDictionary<string, string> Tags);

public sealed record SpatialSearchResult(SpatialSearchHit[] Hits, int Queries, int Candidates, bool Partial, string? Note);

public static class GolSpatialSearch
{
    private const int QueryBudget = 768;
    private const int CandidateBudget = 80_000;
    private const int ResultBudget = 5_000;
    private const int BatchSize = 512;
    public static IReadOnlyList<SpatialSearchCategory> Categories { get; } =
    [
        new("水源", "*[natural=spring,hot_spring],*[amenity=drinking_water,water_point],*[man_made=water_well],*[drinking_water=yes]"),
        new("山峰与地形", "*[natural=peak,saddle,volcano,cliff,rock,bare_rock],*[mountain_pass=yes]"),
        new("露营与住宿", "*[tourism=camp_site,caravan_site,alpine_hut,wilderness_hut,hotel,hostel,guest_house,motel],*[amenity=shelter]"),
        new("居民地", "*[place=city,town,village,hamlet,isolated_dwelling,suburb,neighbourhood]"),
        new("道路与交通", "w[highway=motorway,trunk,primary,secondary,tertiary,unclassified,residential,service,track,path,footway,cycleway],n[highway=traffic_signals,crossing,motorway_junction,bus_stop,trailhead],*[amenity=parking,bicycle_parking,bus_station],*[public_transport=platform,stop_position],*[railway=station,halt]", false),
        new("自然地物", "*[waterway=river,stream,waterfall],*[natural=water,cave_entrance,wetland],*[water=lake,pond,reservoir],*[tourism=viewpoint]"),
        new("其它兴趣点", "*[tourism=information,picnic_site,attraction],*[historic],*[shop],*[amenity=restaurant,cafe,toilets,pharmacy,hospital,clinic,bench],*[emergency]", false)
    ];

    public static async Task<SpatialSearchResult> SearchAsync(
        string workerPath, IReadOnlyList<PbfMapSource> sources, SpatialSearchExtent extent,
        IReadOnlyList<SpatialSearchCategory> categories, Func<SpatialSearchHit[], Task>? publish, CancellationToken token)
    {
        if (sources.Count == 0) return new([], 0, 0, false, "请先在地图管理 → PBF 矢量地图挂载可用的 GOL。");
        if (categories.Count == 0 || categories.Any(category => !Categories.Contains(category)))
            throw new ArgumentException("请至少选择一种地物类别。");
        string selector = string.Join(",", categories.Select(category => category.Selector));
        var classifiers = categories.SelectMany(category => category.Selector.Split("],", StringSplitOptions.RemoveEmptyEntries)
            .Select(clause =>
            {
                var condition = clause[(clause.IndexOf('[') + 1)..].TrimEnd(']').Split('=', 2);
                return (category.Name, Element: char.ToUpperInvariant(clause[0]), Key: condition[0],
                    Values: condition.Length == 1 ? null : condition[1].Split(',').ToHashSet(StringComparer.Ordinal));
            })).ToArray();
        var hits = new Dictionary<string, SpatialSearchHit>(StringComparer.Ordinal);
        var failures = new List<string>();
        int queries = 0, candidates = 0, geometryErrors = 0, published = 0;
        bool partial = false;
        await using var worker = new GeoDeskQueryWorker(workerPath);
        foreach (var source in sources)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var window in extent.Windows)
                {
                    token.ThrowIfCancellationRequested();
                    if (source.Coverage is { } coverage && !Overlaps(window, coverage)) continue;
                    var pending = new Stack<(VectorCoverage Box, int Depth)>();
                    pending.Push((window, 0));
                    while (pending.TryPop(out var part))
                    {
                        if (queries >= QueryBudget || candidates >= CandidateBudget || hits.Count >= ResultBudget)
                        { partial = true; break; }
                        queries++;
                        var batch = await worker.QueryAsync(source, part.Box, selector, BatchSize, token).ConfigureAwait(false);
                        foreach (var feature in batch.Features)
                        {
                            token.ThrowIfCancellationRequested();
                            if (candidates >= CandidateBudget || hits.Count >= ResultBudget) { partial = true; break; }
                            candidates++;
                            if (!feature.TryGetProperty("properties", out var properties) ||
                                !feature.TryGetProperty("geometry", out var rawGeometry) || properties.ValueKind != JsonValueKind.Object) continue;
                            string id = FeatureId(feature);
                            if (id.Length > 0 && !seen.Add(id)) continue;
                            var tags = properties.EnumerateObject().ToDictionary(item => item.Name, item => item.Value.ToString(), StringComparer.Ordinal);
                            string key = id.Length > 0 ? id : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                                rawGeometry.GetRawText() + "\n" + string.Join("\n", tags.OrderBy(pair => pair.Key, StringComparer.Ordinal)))));
                            if (id.Length == 0 && !seen.Add(key)) continue;
                            string? category = classifiers.FirstOrDefault(rule =>
                                (rule.Element == '*' || id.Length == 0 || id[0] == rule.Element) &&
                                tags.TryGetValue(rule.Key, out var value) &&
                                (rule.Values is null || rule.Values.Contains(value))).Name;
                            if (category is null) continue;
                            SpatialSearchMatch? match;
                            try
                            {
                                var geometry = GeoDeskMvtCodec.ReadWgs84Geometry(rawGeometry);
                                if (geometry is null) { geometryErrors++; continue; }
                                match = extent.Measure(geometry, token);
                            }
                            catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                                TopologyException or KeyNotFoundException)
                            { geometryErrors++; continue; }
                            if (match is null) continue;
                            string? name = tags.GetValueOrDefault("name:zh-Hans");
                            if (string.IsNullOrWhiteSpace(name)) name = tags.GetValueOrDefault("name:zh");
                            if (string.IsNullOrWhiteSpace(name)) name = tags.GetValueOrDefault("name");
                            var hit = new SpatialSearchHit(id, string.IsNullOrWhiteSpace(name) ? "未命名地物" : name,
                                category, match, source.DisplayName, [],
                                ParseElevation(tags.GetValueOrDefault("ele")), tags);
                            if (hits.TryGetValue(key, out var previous))
                            {
                                bool closer = match.DistanceMeters < previous.Match.DistanceMeters - .001 ||
                                    Math.Abs(match.DistanceMeters - previous.Match.DistanceMeters) <= .001 &&
                                    match.AlongMeters < previous.Match.AlongMeters;
                                var chosen = closer ? hit : previous;
                                hits[key] = chosen with { OtherSources = previous.OtherSources.Append(previous.Source)
                                    .Append(hit.Source).Where(item => item != chosen.Source).Distinct().ToArray() };
                            }
                            else hits.Add(key, hit);
                        }
                        if (publish is not null && (published == 0 && hits.Count > 0 || hits.Count - published >= 50))
                        { published = hits.Count; await publish(hits.Values.ToArray()).ConfigureAwait(false); }
                        if (partial) break;
                        if (!batch.Limited) continue;
                        if (part.Depth >= 12) { partial = true; continue; }
                        var box = part.Box;
                        if (box.East - box.West > box.North - box.South)
                        {
                            double mid = (box.West + box.East) / 2;
                            pending.Push((box with { West = mid }, part.Depth + 1));
                            pending.Push((box with { East = mid }, part.Depth + 1));
                        }
                        else
                        {
                            double mid = (box.South + box.North) / 2;
                            pending.Push((box with { South = mid }, part.Depth + 1));
                            pending.Push((box with { North = mid }, part.Depth + 1));
                        }
                    }
                    if (partial) break;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { failures.Add(source.DisplayName + "（" + error.Message + "）"); }
            if (partial) break;
        }
        var notes = new List<string>();
        if (partial) notes.Add("结果不完整，查询已达到范围或数量预算。请缩小范围或减少类别。");
        if (failures.Count > 0) notes.Add("部分 GOL 查询失败：" + string.Join("；", failures));
        if (geometryErrors > 0) notes.Add($"{geometryErrors:N0} 个对象的距离无法计算，已跳过。");
        return new(hits.Values.ToArray(), queries, candidates, partial || failures.Count > 0 || geometryErrors > 0,
            notes.Count == 0 ? null : string.Join(" ", notes));
    }

    private static bool Overlaps(VectorCoverage a, VectorCoverage b) =>
        a.West <= b.East && a.East >= b.West && a.South <= b.North && a.North >= b.South;

    private static string FeatureId(JsonElement feature)
    {
        if (!feature.TryGetProperty("id", out var id)) return "";
        var text = id.ToString();
        return text.Length >= 2 && char.ToUpperInvariant(text[0]) is 'N' or 'W' or 'R' && text[1..].All(char.IsAsciiDigit)
            ? text.ToUpperInvariant() : "";
    }

    private static double? ParseElevation(string? value)
    {
        if (value is null) return null;
        value = value.Trim();
        double factor = value.EndsWith(" ft", StringComparison.OrdinalIgnoreCase) ? .3048 : 1;
        if (factor != 1) value = value[..^3].TrimEnd();
        else if (value.EndsWith(" m", StringComparison.OrdinalIgnoreCase)) value = value[..^2].TrimEnd();
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var altitude) &&
            double.IsFinite(altitude) ? altitude * factor : null;
    }

}
