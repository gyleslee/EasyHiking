using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Maps.Themes;
using NetTopologySuite.Geometries;

namespace HikingGuide.Infrastructure.Maps.Mapsforge;

internal static class MapsforgeTileFeatures
{
    private static readonly GeometryFactory Factory = new();
    private static readonly Lazy<HashSet<string>> PrefectureNames = new(() =>
    {
        // OSM admin_level=5 names from the China 261123 dataset (© OpenStreetMap contributors).
        using var stream = typeof(MapsforgeTileFeatures).Assembly.GetManifestResourceStream("ChinaPrefectureNames.txt")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
    });

    internal static bool IsPrefecturePoint(MapsforgeFeature feature) =>
        feature.IsPoint && feature.Tags.GetValueOrDefault("place") == "city" &&
        (PrefectureNames.Value.Contains(feature.Tags.GetValueOrDefault("name:zh") ?? "") ||
         PrefectureNames.Value.Contains(feature.Tags.GetValueOrDefault("name") ?? ""));

    public static IEnumerable<GeoDeskMvtInput> ToInputs(MapsforgeFeature feature, MapsforgeMember member, MapsforgeCombination combination,
        Guid fileId, GeoDeskTile tile)
    {
        var tags = feature.Tags;
        string? Tag(string key) => tags.GetValueOrDefault(key);
        bool Has(string key) => tags.ContainsKey(key);
        var contour = Has("contour_ext") || Has("contour");
        if (contour && !combination.ShowContours) yield break;
        bool area = !feature.IsPoint && Tag("area") != "no" && feature.Parts.All(IsRing) &&
            (Tag("area") == "yes" || Has("building") || Has("building:part") || Has("landuse") || Has("landcover") ||
             Has("leisure") || Tag("natural") is "water" or "wood" or "grassland" or "scrub" or "wetland" or "bare_rock" or "heath" ||
             Tag("waterway") == "riverbank" ||
             !Has("highway") && tags.Keys.Any(key => LocusMapDisplayProfile.IsSymbolWayKey(key) &&
                 key is not ("barrier" or "power" or "aerialway")));
        string? layer;
        if (contour) layer = "contours";
        else if (feature.IsPoint) layer = Has("place") ? "places" : "pois";
        else if (area)
        {
            if (Has("building") || Has("building:part")) layer = "buildings";
            else if (Tag("natural") == "water" || Has("water") || Tag("waterway") == "riverbank" || Tag("landuse") == "reservoir") layer = "water";
            else if (Has("natural") || Has("landcover") || Tag("landuse") is "forest" or "meadow" or "grass") layer = "landcover";
            else layer = "landuse";
        }
        else if (IsHikingLabelCarrier(tags) || Has("route") || IsHikingRoute(tags) && !Has("highway")) layer = "routes";
        else if (Has("highway") || Has("tracknet") || Has("railway")) layer = "roads";
        else if (Has("waterway")) layer = "waterways";
        else if (Has("boundary")) layer = "boundaries";
        else layer = "map_lines";

        var hiking = layer is "roads" or "routes" && IsHikingRoute(tags);
        bool Allowed(string candidate) => Permits(candidate, tags, combination.CategoryFilter) &&
            Permits(candidate, tags, member.Categories);
        var includeBase = Allowed(layer);
        var includeRoute = hiking && layer != "routes" && Allowed("routes");
        if (!includeBase && !includeRoute) yield break;
        var parts = feature.Parts.Select(part => part.Select(point => tile.Project(point.Longitude, point.Latitude)).ToArray()).ToArray();
        if (area) foreach (var ring in parts) ring[^1] = ring[0];
        Geometry geometry = feature.IsPoint ? Factory.CreatePoint(parts[0][0])
            : area ? Factory.CreatePolygon(Factory.CreateLinearRing(parts[0]), parts.Skip(1).Select(Factory.CreateLinearRing).ToArray())
            : parts.Length == 1 ? Factory.CreateLineString(parts[0])
            : Factory.CreateMultiLineString(parts.Select(Factory.CreateLineString).ToArray());
        var bounds = geometry.EnvelopeInternal;
        if (bounds.MinX > GeoDeskTile.Extent + GeoDeskTile.Buffer || bounds.MaxX < -GeoDeskTile.Buffer ||
            bounds.MinY > GeoDeskTile.Extent + GeoDeskTile.Buffer || bounds.MaxY < -GeoDeskTile.Buffer) yield break;
        // MAP has no format-wide OSM IDs. An exact fingerprint cannot conflate differently
        // clipped versions; keep both until their provenance can be proved.
        string hash = Fingerprint(feature, tags);
        string id = combination.Overlap == MapsforgeOverlap.StackAll ? $"{fileId:N}-{hash}" : hash;
        GeoDeskMvtInput Create(string target, Dictionary<string, string> properties) =>
            new(fileId, default, target, false)
            { PreparedGeometry = geometry, PreparedTags = JsonSerializer.SerializeToElement(properties), PreparedId = id };

        Dictionary<string, string> RouteTags() => new(tags)
        {
            ["route"] = tags.GetValueOrDefault("route") == "foot" ? "foot" : "hiking",
            ["route_hiking"] = "yes"
        };

        if (includeBase) yield return Create(layer, hiking && layer == "routes" ? RouteTags() : tags);
        if (includeBase && tile.Z == 5 && IsPrefecturePoint(feature))
            yield return Create("city_admin_labels", tags);
        if (includeRoute) yield return Create("routes", RouteTags());
    }

    private static string Fingerprint(MapsforgeFeature feature, Dictionary<string, string> tags)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> coordinates = stackalloc byte[2048];
        foreach (var part in feature.Parts)
        {
            BinaryPrimitives.WriteInt32LittleEndian(coordinates, part.Length);
            int length = sizeof(int);
            foreach (var point in part)
            {
                if (length + 2 * sizeof(int) > coordinates.Length)
                {
                    hash.AppendData(coordinates[..length]);
                    length = 0;
                }
                BinaryPrimitives.WriteInt32LittleEndian(coordinates[length..], (int)Math.Round(point.Longitude * 10_000_000));
                BinaryPrimitives.WriteInt32LittleEndian(coordinates[(length + sizeof(int))..], (int)Math.Round(point.Latitude * 10_000_000));
                length += 2 * sizeof(int);
            }
            hash.AppendData(coordinates[..length]);
        }
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(tags.OrderBy(pair => pair.Key, StringComparer.Ordinal)));
        return Convert.ToHexString(hash.GetHashAndReset().AsSpan(0, 16)).ToLowerInvariant();
    }

    private static bool IsRing(MapsforgePosition[] points) => points.Length >= 4 &&
        Math.Abs(points[0].Longitude - points[^1].Longitude) < .0000001 &&
        Math.Abs(points[0].Latitude - points[^1].Latitude) < .0000001;

    internal static bool IsHikingLabelCarrier(Dictionary<string, string> tags) =>
        tags.GetValueOrDefault("route_label_hiking") == "yes" && !tags.ContainsKey("highway");

    internal static bool IsHikingRoute(Dictionary<string, string> tags)
    {
        if (IsHikingLabelCarrier(tags)) return false;
        if (tags.GetValueOrDefault("route") is "hiking" or "foot" ||
            tags.GetValueOrDefault("route_hiking") == "yes") return true;
        return tags.GetValueOrDefault("hknetwork") is "iwn" or "nwn" or "rwn" or "lwn" or "own" ||
            tags.GetValueOrDefault("network_hike") is "iwn" or "nwn" or "rwn" or "lwn" or "own";
    }

    private static bool Permits(string layer, Dictionary<string, string> tags, string[] filters)
    {
        if (filters.Length == 0) return true;
        bool Matches(string filter)
        {
            var parts = filter.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2)
                return tags.TryGetValue(parts[0], out var value) && value.Equals(parts[1], StringComparison.OrdinalIgnoreCase);
            if (layer.Equals(filter, StringComparison.OrdinalIgnoreCase) || tags.ContainsKey(filter)) return true;
            var natural = tags.GetValueOrDefault("natural");
            var amenity = tags.GetValueOrDefault("amenity");
            return filter switch
            {
                "道路" => layer == "roads",
                "徒步路线" => layer == "routes" && (IsHikingRoute(tags) || IsHikingLabelCarrier(tags)),
                "河流" or "水系" => layer is "water" or "waterways",
                "山峰" => natural == "peak",
                "垭口" => natural == "saddle" || tags.ContainsKey("mountain_pass"),
                "水源" => natural == "spring" || amenity == "drinking_water",
                "营地" => tags.GetValueOrDefault("tourism") == "camp_site",
                "等高线" => layer == "contours",
                _ => false
            };
        }
        if (filters.Where(filter => filter.StartsWith('!')).Any(filter => Matches(filter[1..]))) return false;
        var includes = filters.Where(filter => !filter.StartsWith('!')).ToArray();
        return includes.Length == 0 || includes.Any(Matches);
    }
}
