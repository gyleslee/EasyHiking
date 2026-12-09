using System.IO;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Projects;
using HikingGuide.Infrastructure.Maps.Themes;
using HikingGuide.Infrastructure.Routing;

namespace HikingGuide.App;

public partial class App
{
    private GeoDeskVectorTiles? _geoDeskTiles;
    internal GeoDeskVectorTiles? GeoDeskTiles => _geoDeskTiles;
    private ThemeRegistry? _vectorThemes;
    internal ThemeRegistry VectorThemes => _vectorThemes ??= new(new ApplicationDataPaths().RootDirectory);
    internal ThemeRegistry? ActiveVectorThemes => _vectorThemes;

    private GolRoutingProvider CreateGolRoutingProvider(string rootDirectory)
    {
        var catalog = new PbfMapCatalog(Path.Combine(rootDirectory, "pbf-map-catalog.json"),
            new GeoDeskTool(GeoDeskTool.DefaultPath));
        return new GolRoutingProvider(() =>
        {
            var maps = catalog.Read();
            var selected = GlobalSettingsService.Current.MapLayerStack?.BaseSourceId;
            var priority = maps.Configurations.FirstOrDefault(configuration => configuration.Id == selected)?.Members
                .Where(member => member.Enabled).GroupBy(member => member.SourceId)
                .ToDictionary(group => group.Key, group => group.Min(member => member.Priority));
            return maps.Sources.OrderByDescending(source => source.Id == selected)
                .ThenBy(source => priority?.GetValueOrDefault(source.Id, int.MaxValue) ?? int.MaxValue).ToArray();
        }, GeoDeskQueryWorker.DefaultExecutable);
    }

    internal CompiledTheme? ResolveVectorTheme(Guid configuration)
    {
        try { return VectorThemes.Compile(configuration); }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Xml.XmlException
            or UnauthorizedAccessException or ArgumentException)
        {
            _loggingService?.Error(error, "矢量主题不可用，使用 G2 验证样式");
            return null;
        }
    }

    internal IReadOnlyDictionary<Guid, string> ConfigureGeoDeskMaps(IEnumerable<Guid> configurations, GlobalSettings settings)
    {
        var ids = configurations.ToArray();
        if (_geoDeskTiles is null && ids.Length == 0) return new Dictionary<Guid, string>();
        var root = new ApplicationDataPaths().RootDirectory;
        _geoDeskTiles ??= new GeoDeskVectorTiles(
            new PbfMapCatalog(Path.Combine(root, "pbf-map-catalog.json"), new GeoDeskTool(GeoDeskTool.DefaultPath)),
            new GeoDeskQueryWorker(GeoDeskQueryWorker.DefaultExecutable), root,
            message => _loggingService?.Warning("[GeoDesk] " + message));
        try { return _geoDeskTiles.Configure(ids, settings.GeoDeskCacheCapacityMb, settings.GeoDeskCacheDirectory); }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException or ArgumentException)
        {
            _loggingService?.Error(error, "无法读取 GOL 矢量地图配置");
            return _geoDeskTiles.Configure([], 0, null);
        }
    }
}
