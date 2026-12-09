using System.Text.Json;
using HikingGuide.Application.Maps;
using HikingGuide.Application.Routing;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Services;
using HikingGuide.Infrastructure.Maps.GeoDesk;

namespace HikingGuide.Infrastructure.Routing;

/// <summary>Queries the mounted GOL on demand and routes on its pedestrian network.</summary>
public sealed class GolRoutingProvider(Func<IReadOnlyList<PbfMapSource>> sources, string workerExecutable) : IRoutingProvider
{
    private const string Query =
        "w[highway=footway,path,pedestrian,steps,track,bridleway,living_street,residential,service,unclassified,tertiary,tertiary_link,secondary,secondary_link,primary,primary_link,trunk,trunk_link,road,cycleway,corridor],n[barrier]";
    private const int MaxWaysAndBarriers = 90_000;
    private const double MaxLatitude = 85.051128;
    private static readonly GeoDistanceCalculator Distance = GeoDistanceCalculator.Instance;

    public async Task<RoutingResult> RouteFootShortestAsync(GeoCoordinate start, GeoCoordinate end,
        CancellationToken cancellationToken = default)
    {
        start.Validate();
        end.Validate();
        double direct = Distance.CalculateDistance(start, end);
        if (direct < 0.1) throw new InvalidOperationException("起点和终点过近，请重新选点。");
        if (Math.Abs(start.Latitude) > MaxLatitude || Math.Abs(end.Latitude) > MaxLatitude)
            throw new InvalidOperationException("规划点超出 GOL 支持的纬度范围。");
        var maps = sources().Where(source => File.Exists(source.DatabasePath))
            .DistinctBy(source => source.DatabasePath, StringComparer.OrdinalIgnoreCase).ToArray();
        if (maps.Length == 0) throw new InvalidOperationException("请先在地图管理中挂载可用的 GOL 地图。");
        var eligible = maps.Where(source => source.Coverage is null ||
            Covers(source.Coverage, start) && Covers(source.Coverage, end)).ToArray();
        if (eligible.Length == 0)
            throw new InvalidOperationException("这两个规划点需要落在同一份已挂载 GOL 地图的覆盖范围内。");

        await using var worker = new GeoDeskQueryWorker(workerExecutable);
        bool budgetExceeded = false;
        bool bothSnapped = false;
        foreach (var source in eligible)
        {
            var features = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (double padding in new[] { Math.Max(450, direct * .12), Math.Max(1500, direct * .32), Math.Max(4400, direct * .65) })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await ReadRoadsAsync(worker, source, Bounds(start, end, padding), features, cancellationToken).ConfigureAwait(false))
                {
                    budgetExceeded = true;
                    break;
                }
                var route = GolFootNetwork.FindRoute(features.Values, start, end, cancellationToken, out bool snapped);
                bothSnapped |= snapped;
                if (route is { Length: >= 2 })
                    return new(route, "foot-shortest", $"{source.DisplayName} ({source.Id:N})");
            }
        }
        if (budgetExceeded)
            throw new InvalidOperationException("该段附近道路过多，已达到 GOL 的单段查询上限。请增加途经点，将路线分段规划。");
        throw new InvalidOperationException(bothSnapped
            ? "当前 GOL 路网中找不到连接这两个点的可通行步行路线。"
            : "未能在两个规划点附近找到可通行的步行道路，请把规划点移近步道。");
    }

    private static bool Covers(VectorCoverage box, GeoCoordinate point)
    {
        double latPad = GolFootNetwork.SnapRadiusMeters / 110_000;
        double lonPad = latPad / Math.Max(.08, Math.Cos(point.Latitude * Math.PI / 180));
        return point.Latitude >= box.South - latPad && point.Latitude <= box.North + latPad &&
            new[] { point.Longitude, point.Longitude - 360, point.Longitude + 360 }
                .Any(lon => lon >= box.West - lonPad && lon <= box.East + lonPad);
    }

    private static VectorCoverage[] Bounds(GeoCoordinate start, GeoCoordinate end, double padding)
    {
        double south = Math.Max(-MaxLatitude, Math.Min(start.Latitude, end.Latitude) - padding / 110_000);
        double north = Math.Min(MaxLatitude, Math.Max(start.Latitude, end.Latitude) + padding / 110_000);
        double lonPad = padding / (110_000 * Math.Cos(Math.Max(Math.Abs(south), Math.Abs(north)) * Math.PI / 180));
        double adjustedEnd = start.Longitude + Math.IEEERemainder(end.Longitude - start.Longitude, 360);
        double west = Math.Min(start.Longitude, adjustedEnd) - lonPad;
        double east = Math.Max(start.Longitude, adjustedEnd) + lonPad;
        if (east - west >= 360) return [new(-180, south, 180, north)];
        if (west < -180) return [new(-180, south, east, north), new(west + 360, south, 180, north)];
        if (east > 180) return [new(west, south, 180, north), new(-180, south, east - 360, north)];
        return [new(west, south, east, north)];
    }

    private static async Task<bool> ReadRoadsAsync(GeoDeskQueryWorker worker, PbfMapSource source,
        VectorCoverage[] bounds, Dictionary<string, JsonElement> features, CancellationToken token)
    {
        var queue = new Queue<(VectorCoverage Area, int Depth)>(bounds.Select(area => (area, 0)));
        int calls = 0;
        while (queue.TryDequeue(out var row))
        {
            token.ThrowIfCancellationRequested();
            if (++calls > 85) return false;
            var result = await worker.QueryAsync(source, row.Area, Query, 6_000, token, includeRoutingNodes: true).ConfigureAwait(false);
            if (!result.Limited)
            {
                foreach (var feature in result.Features)
                {
                    features.TryAdd(feature.GetProperty("id").GetString()!, feature);
                    if (features.Count > MaxWaysAndBarriers) return false;
                }
                continue;
            }
            if (row.Depth >= 12) return false;
            var area = row.Area;
            if ((area.East - area.West) * Math.Cos((area.South + area.North) * Math.PI / 360) > area.North - area.South)
            {
                double middle = (area.East + area.West) / 2;
                queue.Enqueue((area with { East = middle }, row.Depth + 1));
                queue.Enqueue((area with { West = middle }, row.Depth + 1));
            }
            else
            {
                double middle = (area.North + area.South) / 2;
                queue.Enqueue((area with { North = middle }, row.Depth + 1));
                queue.Enqueue((area with { South = middle }, row.Depth + 1));
            }
        }
        return true;
    }
}
