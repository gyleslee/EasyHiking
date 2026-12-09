using System.IO;
using System.Text.Json;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.Mapsforge;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App;

public partial class App
{
    internal MapsforgeVectorTiles? MapsforgeTiles { get; private set; }

    internal IReadOnlyDictionary<Guid, string> ConfigureMapsforgeMaps(IEnumerable<Guid> configurations, GlobalSettings settings)
    {
        var ids = configurations.ToArray();
        if (MapsforgeTiles is null && ids.Length == 0) return new Dictionary<Guid, string>();
        var data = new ApplicationDataPaths().RootDirectory;
        var program = AppContext.BaseDirectory;
        MapsforgeTiles ??= new(new MapsforgeCatalog(data), data,
            Path.Combine(program, "BRouter", "runtime", "java", "bin", "java.exe"),
            Path.Combine(program, "Mapsforge"));
        try { return MapsforgeTiles.Configure(ids, settings.MapsforgeCacheCapacityMb); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _loggingService?.Error(error, "无法配置 MAP 矢量图源");
            return MapsforgeTiles.Configure([], 0);
        }
    }
}
