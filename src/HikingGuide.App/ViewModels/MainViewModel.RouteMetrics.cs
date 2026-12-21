using HikingGuide.Application.Routing;
using HikingGuide.Core.Elevation;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Elevation;

namespace HikingGuide.App.ViewModels;

public sealed partial class MainViewModel
{
    private sealed record PlanningLegGeometry(Guid Id, GeoCoordinate[] Coordinates);
    private sealed record PlanningLegElevation(PlanningLegGeometry Geometry, ElevationSummary? Summary);
    private readonly Dictionary<Guid, PlanningLegElevation> _planningElevations = [];
    private (Guid PlanId, Guid DatabaseId, string Fingerprint)? _planningElevationSource;
    private PlanningLegGeometry[] _planningElevationGeometry = [];
    private CancellationTokenSource? _planningElevationRequest;
    private string _planningElevationState = "";
    private string _routePlanningTotals = "";
    public string RoutePlanningTotals
    {
        get => _routePlanningTotals;
        private set => SetField(ref _routePlanningTotals, value);
    }

    private void RefreshRouteMetrics()
    {
        var plan = _routePlan?.Plan;
        var app = System.Windows.Application.Current as App;
        var id = app?.GlobalSettingsService.Current.Terrain3D?.TerrainDemDatabaseId;
        var database = app?.DemCatalog.Sources.FirstOrDefault(item => item.Id == id);
        if (plan is null || plan.Legs.Count == 0 || database is not { Status: DemDatabaseStatus.Ready } ||
            app?.DemProvider is not { } provider)
        {
            _planningElevationRequest?.Cancel();
            _planningElevationRequest = null;
            _planningElevationSource = null;
            _planningElevationGeometry = [];
            _planningElevations.Clear();
            _planningElevationState = plan?.Legs.Count > 0
                ? (id is null ? "未选择地形 DEM" : "地形 DEM 不可用") : "";
            return;
        }

        var source = (plan.Id, database.Id, database.Fingerprint);
        var geometry = plan.Legs.Select(leg => new PlanningLegGeometry(leg.Id,
            RoutePlanService.GetPlannedGeometry(leg).ToArray())).ToArray();
        if (_planningElevationSource == source && geometry.Length == _planningElevationGeometry.Length &&
            geometry.Zip(_planningElevationGeometry).All(pair => SameLeg(pair.First, pair.Second))) return;

        _planningElevationRequest?.Cancel();
        _planningElevationRequest = null;
        if (_planningElevationSource != source) _planningElevations.Clear();
        _planningElevationSource = source;
        _planningElevationGeometry = geometry;
        var pending = geometry.Where(leg => !_planningElevations.TryGetValue(leg.Id, out var cached) ||
            !SameLeg(leg, cached.Geometry)).ToArray();
        _planningElevationState = pending.Length == 0 ? database.Name : "正在计算 DEM 高程…";
        if (pending.Length == 0) return;

        var request = CancellationTokenSource.CreateLinkedTokenSource(_routeLifetime.Token);
        _planningElevationRequest = request;
        _ = CalculatePlanningElevationsAsync(plan.ProjectId, database, provider, pending, request);
    }

    private static bool SameLeg(PlanningLegGeometry a, PlanningLegGeometry b) =>
        a.Id == b.Id && a.Coordinates.AsSpan().SequenceEqual(b.Coordinates);

    private async Task CalculatePlanningElevationsAsync(Guid projectId, DemDatabase database,
        IElevationProvider provider, PlanningLegGeometry[] pending, CancellationTokenSource request)
    {
        var token = request.Token;
        bool failed = false;
        try
        {
            var settings = new LocusTerrainDistanceProfile();
            var profile = new ElevationAnalysisProfile(settings.SampleSpacingMeters,
                settings.SmoothingDistanceMeters, settings.SlopeWindowMeters);
            var source = new ElevationSourceDescriptor(ElevationSourceType.Dem, database.Id,
                database.Name, database.Fingerprint, database.VerticalDatumName);
            var analysis = new StandardElevationAnalysisV1();
            foreach (var leg in pending)
            {
                ElevationSummary? summary = null;
                try
                {
                    summary = await Task.Run(async () =>
                    {
                        var part = new TrackSegment { Id = leg.Id, Points = leg.Coordinates.Select(point =>
                            new TrackPoint { Latitude = point.Latitude, Longitude = point.Longitude }).ToList() };
                        var target = new ElevationTargetDescriptor(projectId, ElevationTargetType.Track,
                            leg.Id, leg.Id, "规划分段", [part]);
                        return (await analysis.AnalyzeAsync(target, source, profile, provider,
                            cancellationToken: token)).Summary;
                    }, token);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    failed = true;
                    _log.Error(error, "[RoutePlan] 规划分段 DEM 高程计算失败");
                }

                if (!ReferenceEquals(_planningElevationRequest, request) || token.IsCancellationRequested) return;
                _planningElevations[leg.Id] = new(leg, summary);
            }
            _planningElevationState = failed ? $"{database.Name} · 部分分段读取失败" : database.Name;
            _planningElevationRequest = null;
            RenderRoutePlanningPoints();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_planningElevationRequest, request)) _planningElevationRequest = null;
            request.Dispose();
        }
    }

    private void RenderRoutePlanningPoints()
    {
        RoutePlanningPoints.Clear();
        if (_routePlan?.Plan is not { } plan) { RoutePlanningTotals = ""; return; }

        double totalDistance = 0, totalAscent = 0, totalDescent = 0;
        int measured = 0;
        bool partial = false;
        foreach (var point in plan.ControlPoints)
        {
            var index = point.Order;
            var leg = index < plan.Legs.Count ? plan.Legs[index] : null;
            ElevationSummary? summary = null;
            if (leg is not null)
            {
                totalDistance += leg.DistanceMeters;
                if (_planningElevations.TryGetValue(leg.Id, out var cached) &&
                    _planningElevationGeometry.ElementAtOrDefault(index) is { } planned && SameLeg(planned, cached.Geometry))
                    summary = cached.Summary;
            }
            if (summary is { AscentMeters: double ascent, DescentMeters: double descent })
            {
                measured++;
                totalAscent += ascent;
                totalDescent += descent;
                partial |= summary.Availability != ElevationAvailability.Complete;
            }
            var pending = leg is not null && summary is null && _planningElevationRequest is not null;
            var incomplete = summary?.Availability == ElevationAvailability.Partial ? "*" : "";
            RoutePlanningPoints.Add(new(index + 1,
                point.Type switch { RouteControlPointType.Start => "起点", RouteControlPointType.End => "终点", _ => "途经点" },
                CoordinateDisplay.Pair(point.Coordinate.Latitude, point.Coordinate.Longitude),
                leg?.Mode switch { RouteLegMode.VisibleTracks => "轨迹路由", RouteLegMode.Manual => "手绘", RouteLegMode.Gol => "GOL", RouteLegMode.BRouter => "BRouter", _ => "—" },
                leg is null ? "—" : FormatPlanningDistance(leg.DistanceMeters),
                summary?.AscentMeters is double up ? $"{up:F0} m{incomplete}" : pending ? "计算中" : "—",
                summary?.DescentMeters is double down ? $"{down:F0} m{incomplete}" : pending ? "计算中" : "—"));
        }
        var suffix = measured > 0 && (partial || measured < plan.Legs.Count) ? " · * 仅计入有 DEM 覆盖的区段" : "";
        var climb = measured == 0 ? "—" : $"{totalAscent:F0} m";
        var drop = measured == 0 ? "—" : $"{totalDescent:F0} m";
        var elevationState = _planningElevationState.Length == 0 ? "" : "  ·  " + _planningElevationState;
        RoutePlanningTotals = $"总距离 {FormatPlanningDistance(totalDistance)}    总爬升 {climb}    总下降 {drop}{elevationState}{suffix}";
    }

    private static string FormatPlanningDistance(double meters) =>
        meters < 1000 ? $"{meters:F0} m" : $"{meters / 1000:F2} km";
}
