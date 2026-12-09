using System.IO.Compression;
using System.Text.Json;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Services;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Operation.OverlayNG;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public sealed record HikingRouteRegion(long Id, string Name);
public sealed record HikingRouteRegionPath(HikingRouteRegion? Country, HikingRouteRegion? Province,
    HikingRouteRegion? City, double Meters, bool OnBoundary)
{
    public string Name => string.Join(" / ", Country?.Name ?? "国家待识别", Province?.Name ?? "省级地区待识别",
        City?.Name ?? "市级地区待识别");
    public string Key => $"{Country?.Id ?? 0}/{Province?.Id ?? 0}/{City?.Id ?? 0}";
}

public sealed record HikingRouteBoundary(HikingRouteRegion Region, int Level, string? CountryCode, Geometry? Area,
    string? SubdivisionCode = null);

public sealed class HikingRouteRegions
{
    private static readonly GeometryFactory Factory = new();
    private const double MinimumPassageMeters = 5;
    private static readonly HikingRouteRegion China = new(270056, "中国");
    private static readonly HikingRouteRegion Guangdong = new(911844, "广东省（含港澳）");
    private static readonly HikingRouteRegion Taiwan = new(449220, "台湾省");
    private static readonly HikingRouteRegion HongKong = new(913110, "香港");
    private static readonly HikingRouteRegion Macau = new(1867188, "澳门");
    private static readonly HikingRouteRegion Tibet = new(153292, "西藏自治区");
    // R153292 explicitly lists these prefectures as subarea members.
    private static readonly HashSet<long> TibetSubareas =
        [2745046, 2744623, 2734866, 2743978, 2744938, 1997914, 2734427];
    private static readonly Lazy<HikingRouteBoundary[]> BoundaryFallbacks = new(ReadBoundaryFallbacks);
    // Levels reflect the country whose admin-2 polygon actually intersects the route.
    private static readonly IReadOnlyDictionary<string, (int Province, int City)> Levels =
        new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase)
        {
            ["CN"] = (4, 5), ["US"] = (4, 6), ["CA"] = (4, 6), ["DE"] = (4, 6), ["FR"] = (4, 6),
            ["GB"] = (4, 6), ["JP"] = (4, 7), ["IT"] = (4, 6), ["ES"] = (4, 6), ["AU"] = (4, 6),
            ["AT"] = (4, 6), ["CH"] = (4, 6), ["NZ"] = (4, 6), ["KR"] = (4, 6), ["TW"] = (4, 6),
            ["NP"] = (4, 6), ["IN"] = (4, 6), ["BT"] = (4, 6), ["PK"] = (4, 6),
            ["SG"] = (0, 6), ["LU"] = (0, 8), ["MC"] = (0, 8), ["VA"] = (0, 0)
        };
    private readonly STRtree<HikingRouteBoundary> _areas = new();
    private readonly Dictionary<string, HikingRouteBoundary> _countries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, IPreparedGeometry> _prepared = [];
    private static (int Province, int City) RegionLevels(string? countryCode) =>
        Levels.GetValueOrDefault(countryCode ?? "", (0, 6));
    internal static int CityLevel(string? countryCode) => RegionLevels(countryCode).City;

    internal static void AddBoundaryFallbacks(List<HikingRouteBoundary> boundaries, VectorCoverage extent)
    {
        var usable = new Dictionary<long, int>();
        for (int i = 0; i < boundaries.Count; i++)
            if (boundaries[i].Area is not null)
                usable.TryAdd(boundaries[i].Region.Id, i);
        var bounds = new Envelope(extent.West, extent.East, extent.South, extent.North);
        foreach (var fallback in BoundaryFallbacks.Value)
        {
            var full = fallback.Area!;
            if (!full.EnvelopeInternal.Intersects(bounds)) continue;
            if (!usable.TryGetValue(fallback.Region.Id, out int index))
            {
                usable.Add(fallback.Region.Id, boundaries.Count);
                boundaries.Add(fallback);
                continue;
            }
            var mounted = boundaries[index];
            var fragment = mounted.Area!;
            // A clipped extract can retain a valid ring that is only a fragment
            // of the same administrative relation.
            if (fragment.Area >= full.Area / 2) continue;
            try
            {
                var expanded = OverlayNGRobust.Union([fragment, full]);
                if (expanded is Polygon or MultiPolygon && expanded.IsValid)
                    boundaries[index] = mounted with { Area = expanded };
            }
            catch (TopologyException) { }
        }
        if (usable.ContainsKey(Tibet.Id)) return;
        var subareas = boundaries.Where(boundary => boundary.Level == 5 && TibetSubareas.Contains(boundary.Region.Id))
            .Select(boundary => boundary.Area).OfType<Geometry>().ToArray();
        if (subareas.Length == 0) return;
        try
        {
            var footprint = OverlayNGRobust.Union(subareas);
            if (footprint is Polygon or MultiPolygon && !footprint.IsEmpty && footprint.IsValid)
                boundaries.Add(new(Tibet, 4, "CN", footprint, "CN-XZ"));
        }
        catch (TopologyException) { }
    }

    private static HikingRouteBoundary[] ReadBoundaryFallbacks()
    {
        using var resource = typeof(HikingRouteRegions).Assembly.GetManifestResourceStream("HikingRouteAdminBoundaries.geojsonl.gz");
        using var gzip = new GZipStream(resource!, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        var boundaries = new List<HikingRouteBoundary>();
        while (reader.ReadLine() is { } line)
        {
            using var feature = JsonDocument.Parse(line);
            if (Read(feature.RootElement) is { Area: not null } boundary)
                boundaries.Add(boundary);
        }
        return boundaries.ToArray();
    }

    public HikingRouteRegions(IEnumerable<HikingRouteBoundary> areas)
    {
        foreach (var area in areas)
        {
            if (area.Area is { } shape) _areas.Insert(shape.EnvelopeInternal, area);
            if (area.Level == 2 && area.CountryCode is { } code &&
                (!_countries.TryGetValue(code, out var old) || old.Area is null))
                _countries[code] = area;
        }
        _areas.Build();
    }

    public static HikingRouteBoundary? Read(JsonElement feature)
    {
        var tags = HikingRouteGeometryBuilder.ReadTags(feature.GetProperty("properties"));
        if (!int.TryParse(tags.GetValueOrDefault("admin_level"), out int level)) return null;
        var name = ChooseName(tags);
        if (name is null || feature.GetProperty("id").GetString() is not { Length: > 1 } id ||
            !long.TryParse(id.AsSpan(1), out long relationId)) return null;
        string? subdivision = tags.GetValueOrDefault("ISO3166-2")?.Trim().ToUpperInvariant();
        string? country = tags.GetValueOrDefault("wikidata") switch
        {
            "Q148" => "CN", "Q865" => "TW", "Q8646" => "HK", "Q14773" => "MO",
            _ => tags.GetValueOrDefault("ISO3166-1:alpha2") ?? tags.GetValueOrDefault("ISO3166-1")
                ?? subdivision?.Split('-')[0]
        };
        country = (id[0], relationId) switch
        {
            ('R', 449220) => "TW", ('R', 913110) => "HK", ('R', 1867188) => "MO",
            _ => country?.Trim().ToUpperInvariant()
        };
        if (subdivision is "CN-HK" or "CN-MO")
            country = subdivision[3..];
        var shape = GeoDeskMvtCodec.ReadWgs84Geometry(feature.GetProperty("geometry"));
        bool usable = shape is Polygon or MultiPolygon && !shape.IsEmpty && shape.IsValid;
        return usable || level == 2 && country is not null
            ? new(new(char.ToUpperInvariant(id[0]) == 'W' ? -relationId : relationId, name), level, country,
                usable ? shape : null, subdivision) : null;
    }

    internal static string? ChooseName(IReadOnlyDictionary<string, string> tags) =>
        new[] { "name:zh-Hans", "name:zh", "name", "name:en" }.Select(tags.GetValueOrDefault)
            .Concat(tags.OrderBy(tag => tag.Key, StringComparer.Ordinal)
                .Where(tag => tag.Key.StartsWith("name:", StringComparison.Ordinal)).Select(tag => tag.Value))
            .FirstOrDefault(label => !string.IsNullOrWhiteSpace(label));

    public HikingRouteRegionPath[] Identify(HikingRouteGeometry geometry)
    {
        var lines = geometry.Parts.SelectMany(part => part.Segments)
            .Where(segment => segment.Length >= 2 && !segment.Zip(segment.Skip(1), (a, b) => Math.Abs(a.Longitude - b.Longitude) > 180).Any(crossing => crossing))
            .Select(segment => Factory.CreateLineString(segment.Select(point => new Coordinate(point.Longitude, point.Latitude)).ToArray())).ToArray();
        if (lines.Length == 0) return [new(null, null, null, 0, false)];
        var route = Factory.CreateMultiLineString(lines);
        double minimum = Length(route) <= MinimumPassageMeters ? 0 : MinimumPassageMeters;
        Geometry? Intersect(Geometry line, HikingRouteBoundary area) => Clip(line, area, minimum);
        var hits = _areas.Query(route.EnvelopeInternal);
        var paths = new List<HikingRouteRegionPath>();
        var confirmed = new List<Geometry>();
        var china = Country("CN")!;
        foreach (var (code, city) in new[] { ("HK", HongKong), ("MO", Macau) })
        {
            var outsideSpecial = Remaining(route, confirmed);
            foreach (var area in hits.Where(area => area.CountryCode == code && area.Level is 2 or 3 or 4)
                         .OrderBy(area => area.Region.Id == city.Id ? 0 : 1).ThenBy(area => area.Level))
            {
                if (Intersect(outsideSpecial, area) is not { } part) continue;
                paths.Add(new(china.Region, Guangdong, city, Length(part), OnBoundary(part, area)));
                confirmed.Add(part);
                outsideSpecial = Remaining(outsideSpecial, [part]);
            }
        }
        var outsideTaiwan = Remaining(route, confirmed);
        var taiwanCities = hits.Where(area => area.Level is 4 or 5 or 6 &&
            area.SubdivisionCode?.StartsWith("TW-", StringComparison.Ordinal) == true).ToArray();
        foreach (var island in hits.Where(area => area.CountryCode == "TW" && area.Level is 2 or 3))
        {
            if (Intersect(outsideTaiwan, island) is not { } part) continue;
            confirmed.Add(part);
            outsideTaiwan = Remaining(outsideTaiwan, [part]);
            AddCities(china, island with { Region = Taiwan }, part, taiwanCities, island);
        }
        foreach (var city in taiwanCities)
        {
            if (Intersect(outsideTaiwan, city) is not { } part) continue;
            confirmed.Add(part);
            paths.Add(new(china.Region, Taiwan, city.Region, Length(part), OnBoundary(part, city)));
        }
        var regular = Remaining(route, confirmed);
        var touched = hits.Where(area => area.Level == 2 && area.CountryCode is not ("HK" or "MO" or "TW"))
            .Select(area => (Area: area, Part: Intersect(regular, area))).Where(item => item.Part is not null).ToArray();
        foreach (var (country, part) in touched)
        {
            confirmed.Add(part!);
            var levels = RegionLevels(country.CountryCode);
            var provinces = hits.Where(area => levels.Province > 0 && area.Level == levels.Province &&
                Compatible(country, area)).Select(area => (Area: area, Part: Intersect(part!, area)))
                .Where(item => item.Part is not null).ToArray();
            var unmatched = Remaining(part!, provinces.Select(item => item.Part!));
            // Where a neighboring country's boundary is clipped, its explicitly tagged
            // provinces still take precedence over a residual country-only match.
            var otherProvinces = hits.Where(area => area.CountryCode is { } code &&
                code is not ("HK" or "MO" or "TW") && country.CountryCode is not null &&
                code != country.CountryCode && Levels.TryGetValue(code, out var otherLevels) &&
                area.Level == otherLevels.Province).Select(area => Intersect(unmatched, area)).OfType<Geometry>();
            unmatched = Remaining(unmatched, otherProvinces);
            if (Length(unmatched) > minimum)
                AddCities(country, null, unmatched, Cities(country, levels.City));
            foreach (var (province, inProvince) in provinces)
                AddCities(country, province, inProvince!, Cities(country, levels.City));
        }
        // A regional extract can omit the country's outer ring. A genuine
        // province polygon with an ISO 3166-2 affiliation is still spatial evidence.
        foreach (var province in hits.Where(area => area.CountryCode is { } code &&
                     code is not ("HK" or "MO" or "TW") &&
                     Levels.TryGetValue(code, out var levels) && area.Level == levels.Province))
        {
            var country = Country(province.CountryCode!);
            var remaining = country is { Area: not null } ?
                Remaining(regular, touched.Where(item => item.Area.Region == country.Region).Select(item => item.Part!)) : regular;
            if (Intersect(remaining, province) is not { } part) continue;
            confirmed.Add(part);
            AddCities(country, province, part, Cities(country, Levels[province.CountryCode!].City));
        }
        var unassigned = Remaining(route, confirmed);
        if (paths.Count == 0 || Length(unassigned) > minimum)
            paths.Add(new(null, null, null, Length(unassigned), false));
        return paths.GroupBy(path => path.Key).Select(group => group.First() with
            { Meters = group.Sum(path => path.Meters), OnBoundary = group.Any(path => path.OnBoundary) }).ToArray();

        IEnumerable<HikingRouteBoundary> Cities(HikingRouteBoundary? country, int level) =>
            hits.Where(city => level > 0 && city.Level == level && (country is null || Compatible(country, city)));

        void AddCities(HikingRouteBoundary? country, HikingRouteBoundary? province, Geometry area,
            IEnumerable<HikingRouteBoundary> candidates, HikingRouteBoundary? provinceShape = null)
        {
            var cities = candidates
                .Select(city => (Area: city, Part: Intersect(area, city))).Where(item => item.Part is not null).ToArray();
            provinceShape ??= province;
            var place = province is { SubdivisionCode: "CN-GD" } || province?.Region.Id == Guangdong.Id
                ? Guangdong : province?.Region;
            var unmatched = Remaining(area, cities.Select(item => item.Part!));
            if (cities.Length == 0 || Length(unmatched) > minimum)
                paths.Add(new(country?.Region, place, null, Length(unmatched),
                    country?.Area is not null && OnBoundary(unmatched, country) ||
                    provinceShape?.Area is not null && OnBoundary(unmatched, provinceShape)));
            foreach (var (city, inCity) in cities)
                paths.Add(new(country?.Region, place, city.Region, Length(inCity!),
                    OnBoundary(inCity!, city) || provinceShape?.Area is not null && OnBoundary(inCity!, provinceShape) ||
                    country?.Area is not null && OnBoundary(inCity!, country)));
        }
    }

    private HikingRouteBoundary? Country(string code) => _countries.GetValueOrDefault(code) ?? (code switch
    {
        "CN" => new(China, 2, code, null),
        "NP" => new(new(184633, "尼泊尔"), 2, code, null),
        "IN" => new(new(304716, "印度"), 2, code, null),
        _ => null
    });

    private static bool Compatible(HikingRouteBoundary country, HikingRouteBoundary child) =>
        child.CountryCode is null || country.CountryCode is null ||
        child.CountryCode.Equals(country.CountryCode, StringComparison.OrdinalIgnoreCase);

    private IPreparedGeometry Prepared(HikingRouteBoundary area)
    {
        if (!_prepared.TryGetValue(area.Region.Id, out var prepared))
            _prepared.Add(area.Region.Id, prepared = PreparedGeometryFactory.Prepare(area.Area!));
        return prepared;
    }

    private Geometry? Clip(Geometry lines, HikingRouteBoundary area, double minimum)
    {
        var polygon = area.Area!;
        if (!lines.EnvelopeInternal.Intersects(polygon.EnvelopeInternal)) return null;
        try
        {
            var prepared = Prepared(area);
            if (!prepared.Intersects(lines)) return null;
            if (prepared.Covers(lines)) return Length(lines) > minimum ? lines : null;
            var overlap = lines.Intersection(polygon);
            return Length(overlap) > minimum ? AsLines(overlap) : null;
        }
        catch (TopologyException) { return null; }
    }

    private bool OnBoundary(Geometry lines, HikingRouteBoundary area)
    {
        if (lines.IsEmpty) return false;
        try { return !Prepared(area).ContainsProperly(lines) && Length(lines.Intersection(area.Area!.Boundary)) > MinimumPassageMeters; }
        catch (TopologyException) { return false; }
    }

    private static Geometry Remaining(Geometry lines, IEnumerable<Geometry> pieces)
    {
        try
        {
            foreach (var piece in pieces)
            {
                if (ReferenceEquals(lines, piece)) return Factory.CreateMultiLineString();
                if (!lines.IsEmpty) lines = AsLines(lines.Difference(piece));
            }
        }
        catch (TopologyException) { }
        return lines;
    }

    private static Geometry AsLines(Geometry geometry) => Factory.CreateMultiLineString(ExtractLines(geometry).ToArray());
    private static IEnumerable<LineString> ExtractLines(Geometry geometry)
    {
        if (geometry is LineString line && !line.IsEmpty) yield return line;
        else if (geometry is GeometryCollection)
            for (int i = 0; i < geometry.NumGeometries; i++)
                foreach (var child in ExtractLines(geometry.GetGeometryN(i))) yield return child;
    }

    private static double Length(Geometry shape) => ExtractLines(shape).Sum(line =>
    {
        var points = line.Coordinates.Select(point => new GeoCoordinate(point.Y, point.X)).ToArray();
        return points.Zip(points.Skip(1), GeoDistanceCalculator.Instance.CalculateDistance).Sum();
    });
}
