using System.Globalization;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;
using NetTopologySuite.Geometries;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public sealed record HikingRouteWaypoints(Waypoint[] Waypoints, string[] Notes);

public static class HikingRouteExport
{
    public static Task<HikingRouteWaypoints> FindAlongTrackWaypointsAsync(string worker, IReadOnlyList<PbfMapSource> sources,
        IReadOnlyList<Track> tracks, double radius, IReadOnlyList<SpatialSearchCategory> categories,
        bool unnamed, CancellationToken token) =>
        FindWaypointsAsync(worker, sources, tracks, null, radius, categories, unnamed, false, token);

    public static async Task<HikingRouteWaypoints> FindWaypointsAsync(string worker, IReadOnlyList<PbfMapSource> sources,
        IReadOnlyList<Track> tracks, HikingRouteGeometry? geometry, double radius, IReadOnlyList<SpatialSearchCategory> categories,
        bool unnamed, bool members, CancellationToken token)
    {
        var candidates = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        var notes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in tracks)
        {
            token.ThrowIfCancellationRequested();
            var lines = Coordinates(track);
            SpatialSearchExtent extent;
            try { extent = SpatialSearchExtent.Along(lines, radius, token); }
            catch (ArgumentException error) when (geometry is null)
            {
                notes.Add($"「{track.Name ?? "未命名轨迹"}」{error.Message}");
                continue;
            }
            var hits = categories.Count > 0
                ? await GolSpatialSearch.SearchAsync(worker, sources, extent, categories, null, token).ConfigureAwait(false)
                : new SpatialSearchResult([], 0, 0, false, null);
            if (hits.Note is { } note) notes.Add(note);
            if (geometry is null && categories.Count > 0 && hits.Queries == 0)
                notes.Add($"「{track.Name ?? "未命名轨迹"}」沿途没有可查询的 GOL 覆盖。");
            foreach (var hit in hits.Hits)
            {
                var name = HikingRouteRegions.ChooseName(hit.Tags);
                if (name is null && !unnamed) continue;
                var point = hit.Match.FeaturePoint;
                string key = string.IsNullOrEmpty(hit.FeatureId) ? $"{point}|{hit.Category}|{name}" : hit.FeatureId;
                Put(key, new(name ?? Unnamed(hit.Tags, hit.Category), hit.Category, point,
                    hit.ElevationMeters, track, hit.Match, hit.Tags));
            }

            if (!members || geometry is null || geometry.Nodes.Length == 0) continue;
            SpatialSearchExtent? relationExtent;
            try { relationExtent = SpatialSearchExtent.Along(lines, SpatialSearchExtent.MaximumRadiusMeters, token); }
            catch (ArgumentException) { relationExtent = extent; }
            foreach (var member in geometry.Nodes.DistinctBy(node => node.Id))
            {
                if (member.Coordinates is not [var point]) continue;
                var tags = member.Tags ?? [];
                var name = HikingRouteRegions.ChooseName(tags);
                if (name is null && !unnamed && string.IsNullOrEmpty(member.Role) && tags.Count == 0) continue;
                var match = relationExtent.Measure(new Point(new Coordinate(point.Longitude, point.Latitude)), token);
                double? elevation = double.TryParse(tags.GetValueOrDefault("ele"), NumberStyles.Float, CultureInfo.InvariantCulture, out var altitude)
                    && double.IsFinite(altitude) ? altitude : null;
                Put($"N{member.Id}", new(name ?? "未命名路线节点", "路线节点", point, elevation, track, match, tags));
            }
        }
        var waypoints = candidates.Values.OrderBy(item => item.Track.Name, StringComparer.CurrentCulture)
            .ThenBy(item => item.Match?.AlongMeters ?? double.PositiveInfinity).Select(item => new Waypoint
            {
                Name = item.Name, Latitude = item.Point.Latitude, Longitude = item.Point.Longitude, SourceElevation = item.Elevation,
                AssociatedTrackId = item.Track.Id,
                Description = $"类别：{item.Category}\n关联轨迹：{item.Track.Name}\n" + (item.Match?.AlongMeters is double along
                    ? $"沿轨迹：{along / 1000:F2} km\n距轨迹：{item.Match.DistanceMeters:F0} m"
                    : "沿轨迹与距轨迹：未能计算") +
                    ((item.Category == "水源" || item.Tags.GetValueOrDefault("natural") == "spring")
                        ? "\n饮用安全：未知" : ""),
                OriginalAttributes = new()
                {
                    ["gpx:type"] = item.Category, ["gpx:sym"] = Symbol(item.Category)
                }
            }).ToArray();
        return new(waypoints, notes.ToArray());

        void Put(string key, Candidate candidate)
        {
            if (!candidates.TryGetValue(key, out var previous))
            { candidates.Add(key, candidate); return; }
            bool closer = (candidate.Match?.DistanceMeters ?? double.PositiveInfinity) <
                (previous.Match?.DistanceMeters ?? double.PositiveInfinity);
            var selected = closer ? candidate : previous;
            candidates[key] = selected with {
                Category = previous.Category != "路线节点" ? previous.Category : candidate.Category };
        }
    }

    private sealed record Candidate(string Name, string Category, GeoCoordinate Point,
        double? Elevation, Track Track, SpatialSearchMatch? Match, IReadOnlyDictionary<string, string> Tags);

    private static IReadOnlyList<GeoCoordinate>[] Coordinates(Track track) => track.Segments.Select(segment =>
        (IReadOnlyList<GeoCoordinate>)segment.Points.Select(point => point.Coordinate).ToArray()).ToArray();

    private static string Unnamed(IReadOnlyDictionary<string, string> tags, string category) =>
        (tags.GetValueOrDefault("natural"), tags.GetValueOrDefault("amenity"), tags.GetValueOrDefault("tourism")) switch
        {
            ("spring" or "hot_spring", _, _) => "未命名泉水", ("peak", _, _) => "未命名山峰",
            ("saddle", _, _) => "未命名垭口", (_, "drinking_water", _) => "未命名饮用水点",
            (_, _, "camp_site") => "未命名营地", (_, _, "viewpoint") => "未命名观景点",
            _ => $"未命名{category}"
        };

    private static string Symbol(string category) => category switch
    {
        "水源" => "Drinking Water", "山峰与地形" => "Summit", "露营与住宿" => "Campground",
        "居民地" => "City (Small)", "道路与交通" => "Flag, Blue", _ => "Waypoint"
    };
}
