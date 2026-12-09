using System.Text.Json;
using HikingGuide.Infrastructure.Maps.OfflineTiles;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App;

public partial class App
{
    internal MountedTileCatalog MountedCatalog { get; } = new(new ApplicationDataPaths().RootDirectory);
    internal MountedTileService MountedTiles { get; private set; } = null!;
    internal IReadOnlyDictionary<Guid,MountedLayer[]> ConfigureMountedMaps(IEnumerable<Guid> ids)
    {
        MountedTiles ??= new(MountedCatalog);
        try{return MountedTiles.Configure(ids);}
        catch(Exception e) when(e is System.IO.IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _loggingService?.Error(e,"读取本地离线地图清单失败");
            return MountedTiles.Configure([]);
        }
    }
    internal object MountedPayload(Guid configuration,MountedLayer layer)
    {
        var info=layer.Source.Info;
        var theme=info.IsVector?ResolveVectorTheme(configuration):null;
        var mapping=layer.Schema??new();
        return new
        {
            source=layer.Source.Id, layer.Revision, info.IsVector, info.TileSize, info.MinZoom, info.MaxZoom,info.Bounds,info.Layers,
            opacity=layer.Member.Opacity, layer.Member.AboveContours, layer.Member.Priority,
            url=$"https://hikingguide-mounted.local/{layer.Source.Id:N}/{layer.Revision}/{{z}}/{{x}}/{{y}}.tile",
            schema=mapping,fields=layer.Fields,
            theme=theme is null?null:new{theme.Revision,theme.Name,theme.Mode,theme.Background,theme.Layers,theme.Images}
        };
    }
}
