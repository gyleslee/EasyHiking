namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public enum HikingRouteDirectoryFolder { Region, ProvinceDirect, AcrossCities, AcrossProvinces }

public sealed record HikingRouteDirectoryPlacement(HikingRouteRegionPath Region, HikingRouteDirectoryFolder Folder)
{
    public string Label => Folder switch
    {
        HikingRouteDirectoryFolder.AcrossProvinces => $"{Region.Country?.Name} / 跨省路线",
        HikingRouteDirectoryFolder.AcrossCities => $"{Region.Country?.Name} / {Region.Province?.Name} / 跨市路线",
        HikingRouteDirectoryFolder.ProvinceDirect => $"{Region.Country?.Name} / {Region.Province?.Name}",
        _ => Region.Province is null ? $"{Region.Country?.Name ?? "国家待识别"} / {Region.City?.Name ?? "市级地区待识别"}" : Region.Name
    };
}

public static class HikingRouteDirectory
{
    public static HikingRouteDirectoryPlacement[] Places(HikingRouteSummary route)
    {
        var placements = new List<HikingRouteDirectoryPlacement>();
        foreach (var country in KnownRegions(route).GroupBy(region => region.Country?.Id))
        {
            var provinces = country.GroupBy(region => region.Province?.Id).ToArray();
            bool crossesProvinces = country.Key.HasValue && provinces.Count(province => province.Key.HasValue) >= 2;
            if (crossesProvinces && provinces.Length >= 3)
                placements.Add(new(country.First() with { Province = null, City = null }, HikingRouteDirectoryFolder.AcrossProvinces));

            foreach (var province in provinces)
            {
                if (province.Key.HasValue && (crossesProvinces || province.Count(region => region.City is not null) >= 3))
                    placements.Add(new(province.First() with { City = null }, HikingRouteDirectoryFolder.AcrossCities));
                if (!crossesProvinces)
                    placements.AddRange(province.Select(region => new HikingRouteDirectoryPlacement(region,
                        region.City is null && IsMunicipality(region) ? HikingRouteDirectoryFolder.ProvinceDirect : HikingRouteDirectoryFolder.Region)));
            }
        }
        return placements.ToArray();
    }

    private static bool IsMunicipality(HikingRouteRegionPath region) => region.Country?.Id == 270056 &&
        region.Province?.Name is "北京市" or "北京" or "天津市" or "天津" or "上海市" or "上海" or "重庆市" or "重庆";

    public static IEnumerable<HikingRouteRegionPath> KnownRegions(HikingRouteSummary route) =>
        PreferKnown(route.Regions, region => region.Country).GroupBy(region => region.Country?.Id)
            .SelectMany(country => PreferKnown(country, region => region.Province).GroupBy(region => region.Province?.Id)
                .SelectMany(province => PreferKnown(province, region => region.City).DistinctBy(region => region.Key)));

    private static IEnumerable<HikingRouteRegionPath> PreferKnown(IEnumerable<HikingRouteRegionPath> paths,
        Func<HikingRouteRegionPath, HikingRouteRegion?> area)
    {
        var all = paths.ToArray();
        var known = all.Where(path => area(path) is not null).ToArray();
        return known.Length > 0 ? known : all;
    }
}
