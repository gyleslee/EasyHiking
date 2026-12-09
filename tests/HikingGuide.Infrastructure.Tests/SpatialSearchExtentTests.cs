using HikingGuide.Core.Geometry;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using NetTopologySuite.Geometries;
using Xunit.Abstractions;

namespace HikingGuide.Infrastructure.Tests;

public sealed class SpatialSearchExtentTests(ITestOutputHelper output)
{
    private const double DegreesPerMeter = 1 / 111_195.08;
    private static GeoCoordinate G(double east, double north = 0) => new(north * DegreesPerMeter, east * DegreesPerMeter);
    private static Coordinate C(double east, double north = 0) => new(east * DegreesPerMeter, north * DegreesPerMeter);
    private static Point Point(double east, double north = 0) => new(C(east, north));

    private void Check(string label, SpatialSearchMatch? result, double distance, double along, double tolerance = .05)
    {
        Assert.NotNull(result);
        Assert.NotNull(result.AlongMeters);
        output.WriteLine($"{label}: distance {result.DistanceMeters:F3} m (expected {distance}), " +
            $"along {result.AlongMeters:F3} m (expected {along}), tolerance ±{tolerance} m");
        Assert.InRange(result.DistanceMeters, distance - tolerance, distance + tolerance);
        Assert.InRange(result.AlongMeters.Value, along - tolerance, along + tolerance);
    }

    [Fact]
    public void PointProjectionIsIndependentFromAlongMileage()
    {
        var route = SpatialSearchExtent.Along([[G(0), G(3000), G(7000)]], 200);
        Check("Point beside vertex interval", route.Measure(Point(5000, 100)), 100, 5000);
        Check("Point on line", route.Measure(Point(4500)), 0, 4500);
        Assert.Null(route.Measure(Point(5000, 201)));
    }

    [Fact]
    public void CrossingsLoopsAndReturnsChooseEarliestAlong()
    {
        var crossing = SpatialSearchExtent.Along([[G(-100, -100), G(100, 100), G(-100, 100), G(100, -100)]], 200);
        Check("Self intersection", crossing.Measure(Point(0)), 0, Math.Sqrt(20_000));
        var returning = SpatialSearchExtent.Along([[G(0), G(1000), G(0)]], 200);
        Check("Out and back", returning.Measure(Point(500, 85)), 85, 500);
        var loop = SpatialSearchExtent.Along([[G(0), G(1000), G(500, 500), G(0)]], 200);
        Check("Closed loop origin", loop.Measure(Point(0)), 0, 0);
    }

    [Fact]
    public void LineAndPolygonAreMeasuredUsingTheirGeometry()
    {
        var route = SpatialSearchExtent.Along([[G(0), G(1000)]], 200);
        var line = new LineString([C(150, 85), C(300, 1000)]);
        Check("Distant line center but near endpoint", route.Measure(line), 85, 150);
        var parallel = new LineString([C(800, 85), C(200, 85)]);
        Check("Parallel line chooses earliest equal position", route.Measure(parallel), 85, 200);
        var ring = new LinearRing([C(400, -100), C(600, -100), C(600, 200), C(400, 200), C(400, -100)]);
        Check("Intersected area uses first entry", route.Measure(new Polygon(ring)), 0, 400);
        var multiple = new GeometryCollection([Point(700), new Polygon(ring)]);
        Check("Collection uses first intersected member", route.Measure(multiple), 0, 400);
    }

    [Fact]
    public void SegmentsPreserveGapsAndAddOnlyRealLengths()
    {
        var route = SpatialSearchExtent.Along([[G(0), G(1000)], [G(2000)], [G(3000), G(4000)]], 150);
        Assert.Null(route.Measure(Point(2000)));
        Check("Mileage restarts after gap", route.Measure(Point(3500, 85)), 85, 1500);
        Assert.Equal(2, route.Windows.Count);
        Assert.Throws<ArgumentException>(() => SpatialSearchExtent.Along([[G(0)], [G(2000)]], 150));
    }

    [Fact]
    public void LongSparseTrackUsesMultipleWindowsAndWrappedRangesAreExplicit()
    {
        var route = SpatialSearchExtent.Along([[G(0), G(160_000)]], 200);
        Assert.True(route.Windows.Count > 10);
        Check("Sparse 160 km line", route.Measure(Point(75_100, 100)), 100, 75_100, .15);
        Assert.Throws<ArgumentException>(() => SpatialSearchExtent.Along([[new(20, 179), new(20, -179)]], 1000));
        Assert.Throws<ArgumentException>(() => SpatialSearchExtent.Around(new(20, 179.999), 1000));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(500)]
    [InlineData(1000)]
    [InlineData(5000)]
    public void NearbyDistanceIsToTheFeatureAndHasNoMileage(int radius)
    {
        var center = SpatialSearchExtent.Around(G(0), radius);
        var line = new LineString([C(radius - 10), C(radius * 5)]);
        var measured = center.Measure(line);
        Assert.NotNull(measured);
        Assert.Null(measured.AlongMeters);
        output.WriteLine($"Radius {radius} m: distance {measured.DistanceMeters:F3} m (expected {radius - 10}, tolerance ±0.05 m)");
        Assert.InRange(measured.DistanceMeters, radius - 10.05, radius - 9.95);
        Assert.Null(center.Measure(Point(radius + 10)));
    }
}
