using HikingGuide.Application.Maps;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Services;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Operation.Distance;
using NetTopologySuite.Geometries.Utilities;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public sealed record SpatialSearchMatch(double DistanceMeters, double? AlongMeters, GeoCoordinate FeaturePoint, GeoCoordinate SearchPoint);

public sealed class SpatialSearchExtent
{
    public const int MaximumRadiusMeters = 20_000;
    private const double MetersPerDegree = 111_195.08;
    private const double TieToleranceMeters = .001;
    private readonly STRtree<Edge>? _index;
    private readonly GeoCoordinate? _center;
    public IReadOnlyList<VectorCoverage> Windows { get; }
    public double RadiusMeters { get; }

    private SpatialSearchExtent(double radius, IReadOnlyList<VectorCoverage> windows, STRtree<Edge>? index, GeoCoordinate? center)
    {
        RadiusMeters = radius;
        Windows = windows;
        _index = index;
        _center = center;
    }

    public static SpatialSearchExtent Around(GeoCoordinate center, double radius)
    {
        ValidateRadius(radius);
        ValidateLatitude(center);
        return new(radius, [Coverage(Buffered(center, center, radius))], null, center);
    }

    public static SpatialSearchExtent Along(IEnumerable<IReadOnlyList<GeoCoordinate>> segments, double radius, CancellationToken token = default)
    {
        ValidateRadius(radius);
        var index = new STRtree<Edge>();
        var windows = new List<VectorCoverage>();
        Envelope? pending = null;
        double cumulative = 0;
        int count = 0;
        foreach (var segment in segments)
        {
            for (int i = 1; i < segment.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var start = segment[i - 1];
                var end = segment[i];
                ValidateLatitude(start);
                ValidateLatitude(end);
                if (Math.Abs(start.Longitude - end.Longitude) > 180)
                    throw new ArgumentException("这条轨迹跨越国际日期变更线，当前无法执行沿途搜索。");
                double length = GeoDistanceCalculator.Instance.CalculateDistance(start, end);
                if (length <= 0) continue;
                // Short pieces keep the local meter projection accurate, even on sparsely sampled tracks.
                int pieces = (int)Math.Ceiling(length / 5_000);
                var a = start;
                for (int j = 1; j <= pieces; j++)
                {
                    var b = j == pieces ? end : Interpolate(start, end, length, j / (double)pieces);
                    var bounds = Buffered(a, b, radius);
                    index.Insert(bounds, new Edge(a, b, cumulative + (j - 1) * length / pieces, length / pieces));
                    var combined = pending is null ? new Envelope(bounds) : new Envelope(pending);
                    combined.ExpandToInclude(bounds);
                    if (pending is not null && (combined.Width > Math.Max(bounds.Width, .08) ||
                        combined.Height > Math.Max(bounds.Height, .08)))
                    {
                        windows.Add(Coverage(pending));
                        pending = new Envelope(bounds);
                    }
                    else pending = combined;
                    a = b;
                    count++;
                }
                cumulative += length;
            }
            // Continuation starts at the same accumulated mileage, without a link across the gap.
            if (pending is not null) { windows.Add(Coverage(pending)); pending = null; }
        }
        if (count == 0) throw new ArgumentException("所选轨迹没有有效线段，无法搜索沿途地物。");
        index.Build();
        return new(radius, windows.Distinct().ToArray(), index, null);
    }

    public SpatialSearchMatch? Measure(Geometry feature, CancellationToken token = default)
    {
        if (feature.IsEmpty) return null;
        if (_center is { } center)
            return MeasureProjected(feature, center, center, null);

        SpatialSearchMatch? best = null;
        foreach (var edge in _index!.Query(feature.EnvelopeInternal))
        {
            token.ThrowIfCancellationRequested();
            var candidate = MeasureProjected(feature, edge.Start, edge.End, edge);
            if (candidate is not null && (best is null || candidate.DistanceMeters < best.DistanceMeters - TieToleranceMeters ||
                Math.Abs(candidate.DistanceMeters - best.DistanceMeters) <= TieToleranceMeters && candidate.AlongMeters < best.AlongMeters))
                best = candidate;
        }
        return best;
    }

    private SpatialSearchMatch? MeasureProjected(Geometry feature, GeoCoordinate start, GeoCoordinate end, Edge? edge)
    {
        var projection = new LocalMeters(start, end);
        if (feature is Point point)
        {
            var (x, y) = projection.Project(point.X, point.Y);
            var (dx, dy) = projection.Project(end.Longitude, end.Latitude);
            double fraction = edge is null ? 0 :
                Math.Clamp((x * dx + y * dy) / (dx * dx + dy * dy), 0, 1);
            double closestX = dx * fraction, closestY = dy * fraction;
            double offsetX = x - closestX, offsetY = y - closestY;
            double pointDistance = Math.Sqrt(offsetX * offsetX + offsetY * offsetY);
            if (!double.IsFinite(pointDistance) || pointDistance > RadiusMeters + TieToleranceMeters) return null;
            return new(pointDistance, edge is null ? null : edge.Offset + edge.Length * fraction,
                projection.Inverse(x, y), projection.Inverse(closestX, closestY));
        }

        var geometry = feature.Copy();
        geometry.Apply(projection);
        if (geometry.IsEmpty) return null;
        var a = projection.Project(start);
        var b = projection.Project(end);
        Geometry reference = edge is null ? geometry.Factory.CreatePoint(a) : geometry.Factory.CreateLineString([a, b]);
        if (geometry.EnvelopeInternal.Distance(reference.EnvelopeInternal) > RadiusMeters + TieToleranceMeters) return null;
        var nearest = DistanceOp.NearestPoints(reference, geometry);
        if (nearest.Length != 2) return null;
        var distance = nearest[0].Distance(nearest[1]);
        if (!double.IsFinite(distance) || distance > RadiusMeters + TieToleranceMeters) return null;
        double? along = null;
        if (edge is not null)
        {
            double fraction = Fraction(nearest[0]);
            if (distance <= TieToleranceMeters && fraction > 0)
            {
                var first = Intersections(geometry).MinBy(Fraction);
                if (first is not null)
                {
                    fraction = Fraction(first);
                    nearest[0] = nearest[1] = first;
                    distance = 0;
                }
            }
            else if (fraction > 0 && geometry is not Point)
            {
                // For disjoint segments an earliest equal minimum occurs at a feature
                // vertex projected onto this edge, or at this edge's start.
                var startPair = DistanceOp.NearestPoints(geometry.Factory.CreatePoint(a), geometry);
                if (startPair.Length == 2 && startPair[0].Distance(startPair[1]) <= distance + TieToleranceMeters)
                {
                    fraction = 0;
                    nearest = startPair;
                }
                else
                {
                    foreach (var vertex in geometry.Coordinates)
                    {
                        double projected = Fraction(vertex);
                        if (projected >= fraction) continue;
                        var pointOnTrack = new Coordinate(a.X + (b.X - a.X) * projected, a.Y + (b.Y - a.Y) * projected);
                        if (pointOnTrack.Distance(vertex) > distance + TieToleranceMeters) continue;
                        fraction = projected;
                        nearest[0] = pointOnTrack;
                        nearest[1] = vertex;
                    }
                }
                distance = nearest[0].Distance(nearest[1]);
            }
            along = edge.Offset + edge.Length * fraction;
        }
        return new(distance, along, projection.Inverse(nearest[1]), projection.Inverse(nearest[0]));

        IEnumerable<Coordinate> Intersections(Geometry item)
        {
            if (item is GeometryCollection)
                return Enumerable.Range(0, item.NumGeometries).SelectMany(i => Intersections(item.GetGeometryN(i)));
            return reference.Intersection(item.IsValid ? item : GeometryFixer.Fix(item)).Coordinates;
        }

        double Fraction(Coordinate point)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            return Math.Clamp(((point.X - a.X) * dx + (point.Y - a.Y) * dy) / (dx * dx + dy * dy), 0, 1);
        }
    }

    private sealed record Edge(GeoCoordinate Start, GeoCoordinate End, double Offset, double Length);

    private sealed class LocalMeters(GeoCoordinate start, GeoCoordinate end) : ICoordinateSequenceFilter
    {
        private readonly double _scaleX = MetersPerDegree * Math.Cos((start.Latitude + end.Latitude) / 2 * Math.PI / 180);
        public bool Done => false;
        public bool GeometryChanged => true;
        public void Filter(CoordinateSequence sequence, int i)
        {
            sequence.SetX(i, (sequence.GetX(i) - start.Longitude) * _scaleX);
            sequence.SetY(i, (sequence.GetY(i) - start.Latitude) * MetersPerDegree);
        }
        public Coordinate Project(GeoCoordinate point) =>
            new((point.Longitude - start.Longitude) * _scaleX, (point.Latitude - start.Latitude) * MetersPerDegree);
        public (double X, double Y) Project(double longitude, double latitude) =>
            ((longitude - start.Longitude) * _scaleX, (latitude - start.Latitude) * MetersPerDegree);
        public GeoCoordinate Inverse(Coordinate point) =>
            Inverse(point.X, point.Y);
        public GeoCoordinate Inverse(double x, double y) =>
            new(start.Latitude + y / MetersPerDegree, start.Longitude + x / _scaleX);
    }

    private static Envelope Buffered(GeoCoordinate a, GeoCoordinate b, double radius)
    {
        double dy = radius / MetersPerDegree * 1.002;
        double highestLatitude = Math.Max(Math.Abs(a.Latitude), Math.Abs(b.Latitude)) + dy;
        if (highestLatitude > 85.05112878)
            throw new ArgumentException("搜索范围超出地图支持的纬度。");
        double dx = dy / Math.Cos(highestLatitude * Math.PI / 180);
        var box = new Envelope(a.Longitude, b.Longitude, a.Latitude, b.Latitude);
        box.ExpandBy(dx, dy);
        if (box.MinX < -180 || box.MaxX > 180)
            throw new ArgumentException("搜索范围跨越国际日期变更线，当前无法执行空间搜索。");
        return box;
    }

    private static VectorCoverage Coverage(Envelope box) => new(box.MinX, box.MinY, box.MaxX, box.MaxY);

    private static void ValidateRadius(double radius)
    {
        if (!double.IsFinite(radius) || radius < 1 || radius > MaximumRadiusMeters)
            throw new ArgumentException($"搜索距离须在 1 至 {MaximumRadiusMeters:N0} 米之间。");
    }

    private static void ValidateLatitude(GeoCoordinate point)
    {
        point.Validate();
        if (Math.Abs(point.Latitude) > 85.05112878)
            throw new ArgumentException("搜索坐标超出地图支持的纬度。");
    }

    private static GeoCoordinate Interpolate(GeoCoordinate a, GeoCoordinate b, double length, double fraction)
    {
        const double radians = Math.PI / 180;
        double latitude = a.Latitude * radians;
        double endLatitude = b.Latitude * radians;
        double delta = (b.Longitude - a.Longitude) * radians;
        double heading = Math.Atan2(Math.Sin(delta) * Math.Cos(endLatitude),
            Math.Cos(latitude) * Math.Sin(endLatitude) - Math.Sin(latitude) * Math.Cos(endLatitude) * Math.Cos(delta));
        double angle = length / 6_371_008.8 * fraction;
        double nextLatitude = Math.Asin(Math.Sin(latitude) * Math.Cos(angle) + Math.Cos(latitude) * Math.Sin(angle) * Math.Cos(heading));
        double longitude = a.Longitude * radians + Math.Atan2(Math.Sin(heading) * Math.Sin(angle) * Math.Cos(latitude),
            Math.Cos(angle) - Math.Sin(latitude) * Math.Sin(nextLatitude));
        return new(nextLatitude / radians, longitude / radians);
    }
}
