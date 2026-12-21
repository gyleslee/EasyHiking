using HikingGuide.Application.Maps;
using HikingGuide.Infrastructure.Maps.GeoDesk;

namespace HikingGuide.App.ViewModels;

public sealed partial class MapViewModel
{
    private int _osmRoutePreviewRevision;
    internal int RoutePreviewRevision => _osmRoutePreviewRevision;

    internal Task SetOsmHikingRoutePreviewAsync(HikingRouteGeometry? route, bool fit = false)
    {
        if (_bridge?.IsReady != true) return Task.CompletedTask;
        var features = route?.Parts.Select(part => new
        {
            type = "Feature",
            properties = new { main = part.IsMain },
            geometry = new
            {
                type = "MultiLineString",
                coordinates = part.Segments.Select(segment => segment.Select(point => new[] { point.Longitude, point.Latitude }))
            }
        }).ToArray();
        return _bridge.SendAsync(MapProtocol.SerializeCommand("SetOsmHikingRoutePreview", new
        {
            geoJson = new { type = "FeatureCollection", features },
            fit,
            order = ++_osmRoutePreviewRevision
        }));
    }
}
