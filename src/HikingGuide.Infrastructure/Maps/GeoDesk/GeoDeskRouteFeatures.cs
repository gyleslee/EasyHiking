using System.Text.Json;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

internal static class GeoDeskRouteFeatures
{
    private sealed record Route(long Id, string Kind, string Network, string Colour, string? Name, string? Reference)
    {
        public int Priority => Network switch { "iwn" => 5, "nwn" => 4, "rwn" => 3, "lwn" => 2, _ => 1 };
    }

    private static readonly string[] Colours = ["red", "yellow", "blue", "green", "orange", "purple", "black", "white"];

    internal static IEnumerable<GeoDeskMvtInput> Expand(IEnumerable<GeoDeskMvtInput> source, CancellationToken token)
    {
        var features = source.DistinctBy(item => item.Feature.GetProperty("id").GetString()).ToArray();
        var membership = new Dictionary<long, List<Route>>();
        var relations = new Dictionary<string, Route>(StringComparer.Ordinal);
        foreach (var item in features)
        {
            token.ThrowIfCancellationRequested();
            var feature = item.Feature;
            string id = feature.GetProperty("id").GetString()!;
            var tags = feature.GetProperty("properties");
            if (!id.StartsWith('R') || !long.TryParse(id.AsSpan(1), out long relationId)) continue;
            string? kind = Tag(tags, "route") switch
            {
                "hiking" or "foot" or "walking" => "hiking",
                "bicycle" => "bicycle",
                "mtb" => "mtb",
                _ => null
            };
            if (kind is null) continue;
            string? network = Tag(tags, "network")?.ToLowerInvariant();
            string colour = Tag(tags, "osmc:symbol") ?? Tag(tags, "colour") ?? "";
            var route = new Route(relationId, kind, network ?? "",
                "wmco_" + (Colours.FirstOrDefault(value => colour.Contains(value, StringComparison.OrdinalIgnoreCase)) ?? "red"),
                Tag(tags, "name:zh") ?? Tag(tags, "name"), Tag(tags, "ref"));
            relations.Add(id, route);
            if (!feature.TryGetProperty("memberWayIds", out var members)) continue;
            foreach (var member in members.EnumerateArray())
            {
                long wayId = member.GetInt64();
                if (!membership.TryGetValue(wayId, out var routes)) membership.Add(wayId, routes = []);
                routes.Add(route);
            }
        }

        foreach (var item in features)
        {
            token.ThrowIfCancellationRequested();
            var feature = item.Feature;
            var tags = feature.GetProperty("properties");
            string id = feature.GetProperty("id").GetString()!;
            if (relations.TryGetValue(id, out var relation))
            {
                var properties = Tags(tags);
                Apply(properties, relation);
                yield return WithTags(item, id, properties);
                if (relation.Kind == "hiking" &&
                    (!string.IsNullOrWhiteSpace(relation.Name) || !string.IsNullOrWhiteSpace(relation.Reference)))
                {
                    foreach (string key in new[] { "route_hiking", "route", "type", "name", "name:zh", "ref" })
                        properties.Remove(key);
                    properties["route_label_hiking"] = "yes";
                    if (relation.Name is { } name) properties["name_hike"] = name;
                    if (relation.Reference is { } reference) properties["ref_hike"] = reference;
                    yield return WithTags(item with { MapsforgeLayer = "routes", HasOsmId = false }, id + "-label", properties);
                }
                continue;
            }
            if (ReadRoadMembership(feature, membership) is { } memberRoutes)
            {
                var properties = Tags(tags);
                foreach (var group in memberRoutes.GroupBy(route => route.Kind))
                    Apply(properties, group.OrderByDescending(route => route.Priority).ThenBy(route => route.Id).First());
                yield return WithTags(item with { MapsforgeLayer = "roads" }, id, properties);
                continue;
            }
            yield return item;
            if (Tag(tags, "boundary") is "protected_area" or "national_park" &&
                HasArea(feature.GetProperty("geometry")))
                yield return item with { MapsforgeLayer = "landuse" };
        }
    }

    private static bool HasArea(JsonElement geometry) => Tag(geometry, "type") switch
    {
        "Polygon" or "MultiPolygon" => true,
        "GeometryCollection" => geometry.GetProperty("geometries").EnumerateArray().Any(HasArea),
        _ => false
    };

    private static List<Route>? ReadRoadMembership(JsonElement feature, Dictionary<long, List<Route>> membership)
    {
        string id = feature.GetProperty("id").GetString()!;
        return id.StartsWith('W') && long.TryParse(id.AsSpan(1), out long wayId) &&
            membership.TryGetValue(wayId, out var routes) && Tag(feature.GetProperty("properties"), "highway") is not null
            ? routes : null;
    }

    private static string? Tag(JsonElement tags, string key) =>
        tags.TryGetProperty(key, out var value) ? value.ToString() : null;

    private static Dictionary<string, object> Tags(JsonElement tags) =>
        tags.EnumerateObject().ToDictionary(tag => tag.Name, tag => (object)tag.Value, StringComparer.Ordinal);

    private static void Apply(Dictionary<string, object> tags, Route route)
    {
        if (route.Kind == "bicycle")
        {
            tags["network"] = route.Network is "icn" or "ncn" or "rcn" or "lcn" ? route.Network : "ocn";
            return;
        }
        if (route.Kind == "mtb")
        {
            tags["mtbnetwork"] = route.Network switch
            {
                "imn" or "icn" => "imn",
                "nmn" or "ncn" => "nmn",
                "rmn" or "rcn" => "rmn",
                "lmn" or "lcn" => "lmn",
                "pmn" => "pmn",
                _ => "omn"
            };
            return;
        }
        string network = route.Network is "iwn" or "nwn" or "rwn" or "lwn" ? route.Network : "own";
        tags["route_hiking"] = "yes";
        tags["hknetwork"] = network;
        tags["network_hike"] = network;
        tags["osmc_color"] = route.Colour;
    }

    private static GeoDeskMvtInput WithTags(GeoDeskMvtInput item, string id, Dictionary<string, object> tags) =>
        item with { PreparedId = id, PreparedTags = JsonSerializer.SerializeToElement(tags) };
}
