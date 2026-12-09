using System.Text.Json;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Services;

namespace HikingGuide.Infrastructure.Routing;

internal static class GolFootNetwork
{
    internal const double SnapRadiusMeters = 100;
    private const int MaxEdges = 750_000;
    private static readonly GeoDistanceCalculator Distance = GeoDistanceCalculator.Instance;

    private readonly record struct Junction(long OsmId, GeoCoordinate Point);
    private readonly record struct Edge(int From, int To, double Length, bool Forward, bool Backward);
    private readonly record struct Arc(int To, double Cost);
    private readonly record struct Snap(int EdgeIndex, GeoCoordinate Point, double Fraction, double Offset);

    internal static GeoCoordinate[]? FindRoute(IEnumerable<JsonElement> features, GeoCoordinate start, GeoCoordinate end,
        CancellationToken token, out bool snapped)
    {
        snapped = false;
        var roads = new List<Edge>();
        var points = new List<GeoCoordinate>();
        var ids = new List<long>();
        var junctions = new Dictionary<Junction, int>();
        var barriers = new HashSet<long>();
        foreach (var feature in features)
        {
            token.ThrowIfCancellationRequested();
            var properties = feature.GetProperty("properties");
            var geometry = feature.GetProperty("geometry");
            var featureId = feature.GetProperty("id").GetString();
            if (featureId is { Length: > 1 } && featureId[0] == 'N')
            {
                if (long.TryParse(featureId.AsSpan(1), out long id) && IsBlockedBarrier(properties))
                    barriers.Add(id);
                continue;
            }

            if (geometry.ValueKind != JsonValueKind.Object || geometry.GetProperty("type").GetString() != "LineString" ||
                Tag(properties, "area") == "yes" || !feature.TryGetProperty("routingNodeIds", out var nodeIds))
                continue;
            var (forward, backward) = FootDirections(properties);
            if (!forward && !backward) continue;
            var coordinates = geometry.GetProperty("coordinates");
            if (coordinates.GetArrayLength() != nodeIds.GetArrayLength() || coordinates.GetArrayLength() < 2)
                continue;
            int previous = -1;
            int index = 0;
            foreach (var coordinate in coordinates.EnumerateArray())
            {
                long osmId = nodeIds[index++].GetInt64();
                var point = new GeoCoordinate(coordinate[1].GetDouble(), coordinate[0].GetDouble());
                point.Validate();
                // GeoDesk retains IDs for distinct nodes at the same location.
                // Shared anonymous nodes are represented by their exact vertex.
                var key = osmId > 0 ? new Junction(osmId, default) : new Junction(0, point);
                if (!junctions.TryGetValue(key, out int current))
                {
                    junctions.Add(key, current = points.Count);
                    points.Add(point);
                    ids.Add(osmId);
                }
                if (previous >= 0 && previous != current)
                {
                    double length = Distance.CalculateDistance(points[previous], points[current]);
                    if (length > 0) roads.Add(new(previous, current, length, forward, backward));
                    if (roads.Count > MaxEdges) throw new InvalidOperationException("该段路网超过 GOL 规划上限，请增加途经点并分段规划。");
                }
                previous = current;
            }
        }
        var snappedStart = Nearest(roads, points, start, token);
        var snappedEnd = Nearest(roads, points, end, token);
        if (snappedStart is not { } from || snappedEnd is not { } to) return null;
        snapped = true;
        return ShortestPath(roads, points, ids, barriers, from, to, token);
    }

    private static GeoCoordinate[]? ShortestPath(List<Edge> roads, List<GeoCoordinate> points, List<long> ids,
        HashSet<long> barriers, Snap start, Snap end, CancellationToken token)
    {
        int source = points.Count;
        int destination = source + 1;
        points.Add(start.Point);
        points.Add(end.Point);
        var arcs = new List<Arc>?[points.Count];
        void Connect(int from, int to, double cost) => (arcs[from] ??= []).Add(new(to, cost));
        foreach (var edge in roads)
        {
            if (edge.Forward) Connect(edge.From, edge.To, edge.Length);
            if (edge.Backward) Connect(edge.To, edge.From, edge.Length);
        }
        var a = roads[start.EdgeIndex];
        var b = roads[end.EdgeIndex];
        if (a.Backward || start.Fraction == 0) Connect(source, a.From, a.Length * start.Fraction);
        if (a.Forward || start.Fraction == 1) Connect(source, a.To, a.Length * (1 - start.Fraction));
        if (b.Forward || end.Fraction == 0) Connect(b.From, destination, b.Length * end.Fraction);
        if (b.Backward || end.Fraction == 1) Connect(b.To, destination, b.Length * (1 - end.Fraction));
        if (start.EdgeIndex == end.EdgeIndex && (end.Fraction >= start.Fraction ? a.Forward : a.Backward))
            Connect(source, destination, a.Length * Math.Abs(end.Fraction - start.Fraction));

        var costs = new double[points.Count];
        Array.Fill(costs, double.PositiveInfinity);
        var previous = new int[points.Count];
        Array.Fill(previous, -1);
        var pending = new PriorityQueue<int, double>();
        costs[source] = 0;
        pending.Enqueue(source, 0);
        while (pending.TryDequeue(out int node, out double cost))
        {
            token.ThrowIfCancellationRequested();
            if (cost != costs[node]) continue;
            if (node == destination)
            {
                var route = new List<GeoCoordinate>();
                for (int current = node; current != -1; current = previous[current])
                    if (route.Count == 0 || route[^1] != points[current]) route.Add(points[current]);
                route.Reverse();
                return route.Count >= 2 ? route.ToArray() : null;
            }
            if (node < ids.Count && barriers.Contains(ids[node]) || arcs[node] is not { } outgoing) continue;
            foreach (var link in outgoing)
            {
                double next = cost + link.Cost;
                if (next >= costs[link.To]) continue;
                costs[link.To] = next;
                previous[link.To] = node;
                pending.Enqueue(link.To, next);
            }
        }
        return null;
    }

    private static Snap? Nearest(List<Edge> roads, List<GeoCoordinate> points, GeoCoordinate point, CancellationToken token)
    {
        Snap? best = null;
        double cosine = Math.Cos(point.Latitude * Math.PI / 180);
        for (int index = 0; index < roads.Count; index++)
        {
            if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
            var edge = roads[index];
            var a = points[edge.From];
            var b = points[edge.To];
            if (Math.Min(a.Latitude, b.Latitude) > point.Latitude + .001 ||
                Math.Max(a.Latitude, b.Latitude) < point.Latitude - .001) continue;
            double startLongitude = Math.IEEERemainder(a.Longitude - point.Longitude, 360);
            double deltaLongitude = Math.IEEERemainder(b.Longitude - a.Longitude, 360);
            double dx = deltaLongitude * cosine;
            double dy = b.Latitude - a.Latitude;
            double norm = dx * dx + dy * dy;
            if (norm == 0) continue;
            double fraction = Math.Clamp((-startLongitude * cosine * dx + (point.Latitude - a.Latitude) * dy) / norm, 0, 1);
            var nearest = fraction == 0 ? a : fraction == 1 ? b :
                new GeoCoordinate(a.Latitude + dy * fraction, Math.IEEERemainder(a.Longitude + deltaLongitude * fraction, 360));
            double offset = Distance.CalculateDistance(point, nearest);
            if (offset <= SnapRadiusMeters && (best is null || offset < best.Value.Offset))
                best = new(index, nearest, fraction, offset);
        }
        return best;
    }

    private static (bool Forward, bool Backward) FootDirections(JsonElement tags)
    {
        string foot = Tag(tags, "foot");
        bool defaultAllowed = Tag(tags, "highway") is not ("trunk" or "trunk_link" or "cycleway" or "bridleway");
        bool allowed = IsAllowed(foot, defaultAllowed && IsAllowed(Tag(tags, "access"), true));
        var oneWay = Tag(tags, "oneway:foot");
        return (IsAllowed(Tag(tags, "foot:forward"), allowed) && oneWay != "-1",
            IsAllowed(Tag(tags, "foot:backward"), allowed) && oneWay is not ("yes" or "1" or "true"));
    }

    private static bool IsBlockedBarrier(JsonElement tags)
    {
        string foot = Tag(tags, "foot");
        bool passable = Tag(tags, "barrier") is not ("wall" or "fence" or "hedge" or "retaining_wall" or
            "jersey_barrier" or "ditch" or "block" or "chain");
        return Tag(tags, "locked") == "yes" || !IsAllowed(foot, IsAllowed(Tag(tags, "access"), passable));
    }

    private static bool IsAllowed(string value, bool fallback) => value switch
    {
        "yes" or "designated" or "permissive" or "official" => true,
        "no" or "private" or "customers" or "delivery" or "destination" or "use_sidepath" => false,
        _ => fallback
    };

    private static string Tag(JsonElement properties, string key) =>
        properties.TryGetProperty(key, out var value) ? value.ToString() : "";
}
