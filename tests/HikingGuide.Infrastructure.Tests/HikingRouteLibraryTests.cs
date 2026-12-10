using HikingGuide.Core.Geometry;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using NetTopologySuite.Geometries;

namespace HikingGuide.Infrastructure.Tests;

public sealed class HikingRouteLibraryTests
{
    private static GeoCoordinate Point(double x, double y = 0) => new(y, x);
    private static HikingRouteMember Way(long id, long from, long to, double x, double last, string role = "") =>
        new("way", id, role, from, to, [Point(x), Point(last)]);

    [Fact]
    public void RepeatedWaysAndNestedRolesPreserveOccurrencesWithoutJoiningBranches()
    {
        var main = Way(10, 1, 2, 0, .01);
        var repeat = main with { Role = "backward" };
        var branch = new HikingRouteMember("relation", 70, "alternative",
            Children: [Way(11, 9, 10, .03, .04)]);
        var geometry = HikingRouteGeometryBuilder.Build([main, repeat, branch], false);
        Assert.Equal([Point(0), Point(.01), Point(0)], geometry.Parts[0].Segments.Single());
        Assert.True(geometry.HasBranches);
        Assert.False(geometry.MissingMembers);
        Assert.Equal("alternative", geometry.Parts[1].Role);
        Assert.Equal(2, geometry.ToTracks("测试", "测试源", 1, ["", "alternative"]).Length);
    }

    [Fact]
    public void MissingAndCoincidentButDistinctEndpointsLeaveSeparateSegments()
    {
        var geometry = HikingRouteGeometryBuilder.Build(
            [Way(10, 1, 2, 0, .01), Way(11, 3, 4, .01, .02), new("way", 12, ""),
                Way(13, 4, 5, .02, .03)], false);
        Assert.True(geometry.Noncontinuous);
        Assert.True(geometry.MissingMembers);
        Assert.Equal(3, geometry.Parts.Single().Segments.Length);
        Assert.All(geometry.Parts.Single().Segments, part => Assert.Equal(2, part.Length));
        var track = Assert.Single(geometry.ToTracks("测试", "测试源", 1, [""]));
        Assert.Equal(3, track.Segments.Count);
        Assert.Single(track.GetSplitSections());
    }

    [Fact]
    public void UnforcedWayReversesByRealEndpointAndRetainsLoop()
    {
        var geometry = HikingRouteGeometryBuilder.Build(
            [Way(10, 2, 1, .01, 0), Way(11, 2, 3, .01, .02), Way(12, 1, 3, 0, .02)], false);
        Assert.Equal([Point(0), Point(.01), Point(.02), Point(0)], geometry.Parts.Single().Segments.Single());
    }

    [Fact]
    public void ParallelWaysBecomeOneThroughRouteAndOneSelectableBranch()
    {
        var geometry = HikingRouteGeometryBuilder.Build([
            Way(1, 1, 2, 0, .01),
            Way(2, 2, 3, .01, .03),
            new("way", 3, "", 3, 2, [Point(.03), Point(.02, .003), Point(.01)]),
            Way(4, 3, 4, .03, .04)
        ], false);

        Assert.True(geometry.HasBranches);
        Assert.Equal(0, geometry.RetracedMeters);
        var main = Assert.Single(geometry.Parts, part => part.IsMain);
        var branch = Assert.Single(geometry.Parts, part => part.Role == "spur");
        Assert.Equal([Point(0), Point(.01), Point(.03), Point(.04)], Assert.Single(main.Segments));
        Assert.Equal([Point(.01), Point(.02, .003), Point(.03)], Assert.Single(branch.Segments));
        var exported = geometry.ToExportTracks("岔路测试", "GOL", 42, ["", "spur"]);
        Assert.Equal(2, exported.Length);
        Assert.All(exported, track => Assert.Single(track.Segments));
        Assert.Single(geometry.ToExportTracks("岔路测试", "GOL", 42, [""]));
    }

    [Fact]
    public void OrderedThroughRouteWithAnInsertedLoopHonorsExplicitMainWay()
    {
        var geometry = HikingRouteGeometryBuilder.Build([
            Way(1, 1, 2, 0, .01),
            Way(2, 2, 3, .01, .03),
            new("way", 3, "main", 3, 2, [Point(.03), Point(.02, .004), Point(.01)]),
            Way(4, 2, 3, .01, .03) with { Coordinates = [Point(.01), Point(.02, -.004), Point(.03)] },
            Way(5, 3, 4, .03, .04)
        ], false);

        Assert.Equal([Point(0), Point(.01), Point(.02, .004), Point(.03), Point(.04)],
            Assert.Single(geometry.Parts.Single(part => part.IsMain).Segments));
        Assert.Equal(2, geometry.Parts.Single(part => part.Role == "spur").Segments.Length);
    }

    [Fact]
    public void RepeatedCorridorIsNotMistakenForAnAlternative()
    {
        var repeated = Way(2, 2, 3, .01, .03);
        var geometry = HikingRouteGeometryBuilder.Build([
            Way(1, 1, 2, 0, .01), repeated, repeated, repeated, Way(3, 3, 4, .03, .04)
        ], false);

        Assert.Equal([Point(0), Point(.01), Point(.03), Point(.01), Point(.03), Point(.04)],
            Assert.Single(Assert.Single(geometry.Parts).Segments));
    }

    [Fact]
    public void UnorderedRouteIncludesAnInteriorJunctionAndOnlyRetracesTheShortLeg()
    {
        var geometry = HikingRouteGeometryBuilder.Build([
            Way(1, 0, 0, 0, .01),
            Way(3, 0, 0, .03, .04),
            new("way", 2, "", Coordinates: [Point(.01001), Point(.01), Point(.02), Point(.03)])
        ], false);

        var track = Assert.Single(geometry.ToExportTracks("测试", "GOL", 42, [""]));
        var line = Assert.Single(track.Segments).Points.Select(point => point.Longitude).ToArray();
        Assert.Equal([0, .01, .01001, .01, .02, .03, .04], line);
        Assert.InRange(geometry.RetracedMeters, 1, 2);
        Assert.False(geometry.Noncontinuous);
    }

    [Fact]
    public void NearbyGapsRemainSeparateSegmentsOfTheSameGpxTrack()
    {
        var geometry = HikingRouteGeometryBuilder.Build([
            Way(1, 0, 0, 0, .01), Way(2, 0, 0, .02, .03),
            Way(3, 0, 0, .01023, .01977)
        ], false);

        var track = Assert.Single(geometry.ToExportTracks("测试", "GOL", 42, [""]));
        Assert.Equal(3, track.Segments.Count);
        Assert.All(track.Segments, segment => Assert.Equal(2, segment.Points.Count));
        Assert.Equal(0, geometry.RetracedMeters);
    }

    [Fact]
    public void WideStarKeepsBranchesWhenOneWalkWouldRepeatTooMuch()
    {
        var center = Point(0);
        var ends = new[] { Point(.01), Point(-.01), Point(0, .01), Point(0, -.01) };
        var geometry = HikingRouteGeometryBuilder.Build(ends.Select((point, index) =>
            new HikingRouteMember("way", index + 1, "", Coordinates: [point, center])).ToArray(), false);

        Assert.True(geometry.HasBranches);
        Assert.Equal(0, geometry.RetracedMeters);
        var lines = geometry.Parts.Single().Segments;
        Assert.Equal(2, lines.Length);
        Assert.All(lines, line =>
        {
            Assert.Equal(3, line.Length);
            Assert.Equal(center, line[1]);
        });
        Assert.True(ends.ToHashSet().SetEquals(lines.SelectMany(line => new[] { line[0], line[^1] })));
    }

    [Fact]
    public void AcrossCountryProvinceAndCityRequiresPositiveLineIntersection()
    {
        var boundaries = new HikingRouteRegions(
        [
            Region(1, "国家一", 2, "CN", 0, .04), Region(2, "国家二", 2, "US", .04, .08),
            Region(3, "省一", 4, "CN", 0, .02), Region(4, "省二", 4, "CN", .02, .04),
            Region(5, "市一", 5, "CN", 0, .01), Region(6, "市二", 5, "CN", .01, .02),
            Region(7, "市三", 5, "CN", .02, .04), Region(8, "州", 4, "US", .04, .08),
            Region(9, "郡", 6, "US", .04, .08), Region(10, "仅接触", 5, "CN", .015, .035, 0, .009)
        ]);
        var shape = HikingRouteGeometryBuilder.Build([Way(10, 1, 2, .005, .065, "main")], false);
        // The touching test area meets the route along its lower edge.
        var paths = boundaries.Identify(shape);
        Assert.Equal(2, paths.Select(path => path.Country!.Id).Distinct().Count());
        Assert.Equal(3, paths.Select(path => path.Province!.Id).Distinct().Count());
        Assert.Contains(paths, path => path.City?.Id == 9 && path.Country?.Id == 2);
        Assert.Contains(paths, path => path.City?.Id == 10 && path.OnBoundary);

        var endpointOnly = boundaries.Identify(HikingRouteGeometryBuilder.Build([Way(16, 1, 2, .005, .015)], false));
        Assert.DoesNotContain(endpointOnly, path => path.City?.Id == 10);
    }

    [Fact]
    public void ClippedCountryCanUseConfirmedProvinceFootprintAndExplicitCountryAffiliation()
    {
        var regions = new HikingRouteRegions([new(new(1, "中国"), 2, "CN", null),
            Region(3, "广东省", 4, "CN", 0, .02), Region(5, "某市", 5, null, 0, .02)]);
        var shape = HikingRouteGeometryBuilder.Build([Way(10, 1, 2, .005, .025)], false);
        var paths = regions.Identify(shape);
        Assert.Contains(paths, path => path is { Country.Id: 1, Province.Id: 3, City.Id: 5 } && path.Meters > 1000);
        Assert.Contains(paths, path => path.Country is null && path.Meters > 400);
    }

    [Fact]
    public void SpecialRegionsFollowTheChinaDirectoryAndStillUseTheirOwnFootprints()
    {
        var regions = new HikingRouteRegions([
            new(new(270056, "中国"), 2, "CN", null),
            Region(911844, "广东", 4, "CN", 0, .035) with { SubdivisionCode = "CN-GD" },
            Region(913110, "香港", 3, "HK", .01, .02),
            Region(20044132, "香港", 4, "HK", .01, .02),
            Region(1867188, "澳门", 3, "MO", .02, .03),
            Region(449220, "臺灣", 2, "TW", .04, .06),
            Region(16, "台北市", 4, "TW", .04, .05) with { SubdivisionCode = "TW-TPE" },
            Region(17, "花莲县", 6, "TW", .06, .07) with { SubdivisionCode = "TW-HUA" },
            Region(184633, "尼泊尔", 2, "NP", .08, .09)
        ]);
        var route = HikingRouteGeometryBuilder.Build([Way(10, 1, 2, .005, .085)], false);
        var paths = regions.Identify(route);
        Assert.Equal(2, paths.Select(path => path.Country?.Id).OfType<long>().Distinct().Count());
        Assert.Single(paths, path => path is { Country.Id: 270056, Province.Name: "广东省（含港澳）", City.Id: 913110 });
        Assert.Single(paths, path => path is { Country.Id: 270056, Province.Name: "广东省（含港澳）", City.Id: 1867188 });
        Assert.Contains(paths, path => path is { Country.Id: 270056, Province.Name: "台湾省", City.Id: 16 });
        Assert.Contains(paths, path => path is { Country.Id: 270056, Province.Name: "台湾省", City.Id: 17 });
        Assert.Contains(paths, path => path is { Country.Name: "尼泊尔" });
        Assert.Equal(route.Parts.Single().Length, paths.Sum(path => path.Meters), 2);
    }

    [Fact]
    public void CrossingFoldersCountThreeDistinctAreasWithinTheParent()
    {
        var china = new HikingRouteRegion(270056, "中国");
        var provinces = Enumerable.Range(1, 3).Select(id => new HikingRouteRegion(id, $"省{id}")).ToArray();
        var cities = Enumerable.Range(4, 4).Select(id => new HikingRouteRegion(id, $"市{id}")).ToArray();
        var touches = new[]
        {
            new HikingRouteRegionPath(china, provinces[0], cities[0], 100, false),
            new HikingRouteRegionPath(china, provinces[0], cities[1], 100, false),
            new HikingRouteRegionPath(china, provinces[0], cities[2], 100, false),
            new HikingRouteRegionPath(china, provinces[1], cities[3], 100, false),
            new HikingRouteRegionPath(china, provinces[2], null, 100, false)
        };
        var route = new HikingRouteSummary(1, "路线", "hiking", null, null, true, false, 500,
            Guid.Empty, null, "", [], touches, "", [], false);
        var twoCities = HikingRouteDirectory.Places(route with { Regions = [touches[0], touches[1], touches[1]] });
        Assert.Equal(2, twoCities.Length);
        Assert.All(twoCities, placement => Assert.Equal(HikingRouteDirectoryFolder.Region, placement.Folder));
        var threeCities = HikingRouteDirectory.Places(route with { Regions = touches[..3] });
        Assert.Equal(3, threeCities.Count(placement => placement.Folder == HikingRouteDirectoryFolder.Region));
        Assert.Single(threeCities, placement => placement.Folder == HikingRouteDirectoryFolder.AcrossCities);
        var twoProvinces = HikingRouteDirectory.Places(route with { Regions = touches[..4] });
        Assert.Equal(2, twoProvinces.Length);
        Assert.All(twoProvinces, placement =>
        {
            Assert.Equal(HikingRouteDirectoryFolder.AcrossCities, placement.Folder);
            Assert.Null(placement.Region.City);
        });
        var threeProvinces = HikingRouteDirectory.Places(route);
        Assert.Single(threeProvinces, placement => placement.Folder == HikingRouteDirectoryFolder.AcrossProvinces);
        Assert.Equal(3, threeProvinces.Count(placement => placement.Folder == HikingRouteDirectoryFolder.AcrossCities));
        Assert.DoesNotContain(threeProvinces, placement => placement.Region.City is not null);

        var beijing = new HikingRouteRegion(5, "北京市");
        var noCity = touches[0] with { City = null };
        var municipality = Assert.Single(HikingRouteDirectory.Places(route with { Regions = [noCity with { Province = beijing }] }));
        Assert.Equal(HikingRouteDirectoryFolder.ProvinceDirect, municipality.Folder);
        Assert.Equal("中国 / 北京市", municipality.Label);
        var missingCity = Assert.Single(HikingRouteDirectory.Places(route with { Regions = [noCity] }));
        Assert.Equal(HikingRouteDirectoryFolder.Region, missingCity.Folder);
        Assert.EndsWith("市级地区待识别", missingCity.Label);

        var sharedBoundary = HikingRouteDirectory.Places(route with { Regions =
            [touches[0] with { OnBoundary = true }, touches[1] with { OnBoundary = true }] });
        Assert.Equal(2, sharedBoundary.Length);
        Assert.All(sharedBoundary, placement => Assert.True(placement.Region.OnBoundary));
    }

    [Fact]
    public void ShortRoutesInsideAnAdministrativeAreaRemainClassified()
    {
        var regions = new HikingRouteRegions([Region(184633, "尼泊尔", 2, "NP", 0, .02)]);
        var route = HikingRouteGeometryBuilder.Build([Way(10, 1, 2, .01, .01002)], false);
        var path = Assert.Single(regions.Identify(route));
        Assert.Equal(184633, path.Country?.Id);
        Assert.InRange(path.Meters, 1, 5);
    }

    [Fact]
    public void GpxJoinsReversedOutOfOrderMainLineAndKeepsDisconnectedAndBranchPiecesSeparate()
    {
        var geometry = new HikingRouteGeometry([
            new("", [[Point(0), Point(.01)], [Point(.04), Point(.03)], [Point(.01), Point(.03)], [Point(.06), Point(.07)]]),
            new("spur", [[Point(.03), Point(.03, .01)]])
        ], [], false, true, false, true, []);
        var tracks = geometry.ToExportTracks("路线", "GOL", 42, ["", "spur"]);
        Assert.Equal(3, tracks.Length);
        Assert.Equal(new[] { 0d, .01, .03, .04 }, Assert.Single(tracks[0].Segments).Points.Select(point => point.Longitude));
        Assert.EndsWith("补充路段", tracks[1].Name);
        Assert.Equal(.06, Assert.Single(tracks[1].Segments).Points[0].Longitude);
        Assert.EndsWith("支线", tracks[2].Name);
    }

    [Fact]
    public void CountryWithoutProvinceUsesItsLocalAdministrativeBoundary()
    {
        var regions = new HikingRouteRegions([
            Region(1, "国家", 2, "SG", 0, .04),
            Region(2, "当地市区", 6, "SG", 0, .04)
        ]);
        var route = HikingRouteGeometryBuilder.Build([Way(10, 1, 2, .01, .02)], false);
        Assert.True(Assert.Single(regions.Identify(route)) is { Country.Id: 1, Province: null, City.Id: 2 });
    }

    [Fact]
    public void GpxDeduplicatesSharedStageEndsAndOrdersNearbyActualGapsWithoutAddingPoints()
    {
        var geometry = new HikingRouteGeometry([
            new("", [[Point(0), Point(.01), Point(.02)], [Point(.03), Point(.02), Point(.01)], [Point(.03008), Point(.05)]])
        ], [], false, false, false, true, []);
        var track = Assert.Single(geometry.ToExportTracks("路线", "GOL", 42, [""]));
        Assert.Equal(2, track.Segments.Count);
        Assert.Equal(new[] { 0d, .01, .02, .03 }, track.Segments[0].Points.Select(point => point.Longitude));
        Assert.Equal(new[] { .03008, .05 }, track.Segments[1].Points.Select(point => point.Longitude));
    }

    private static HikingRouteBoundary Region(long id, string name, int level, string? code, double west, double east,
        double south = -.02, double north = .02) =>
        new(new(id, name), level, code, new Polygon(new LinearRing(
            [new(west, south), new(east, south), new(east, north), new(west, north), new(west, south)])));
}
