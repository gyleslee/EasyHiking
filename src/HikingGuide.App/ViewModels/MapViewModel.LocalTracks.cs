using HikingGuide.Application.Maps;
using HikingGuide.Application.TrackFiles;

namespace HikingGuide.App.ViewModels;

public sealed partial class MapViewModel
{
    private int _localTrackPreviewRevision;

    internal Task PrioritizeTrackLayerAsync(string layer) => _bridge?.IsReady == true
        ? _bridge.SendAsync(MapProtocol.SerializeCommand("PrioritizeTrackLayer", new { layer }))
        : Task.CompletedTask;

    internal Task SetLocalTrackPreviewAsync(IReadOnlyList<TrackImportResult> results, bool fit)
    {
        if (_bridge?.IsReady != true) return Task.CompletedTask;
        var features = new List<object>();
        foreach (var file in results)
        {
            foreach (var track in file.Tracks)
            foreach (var segment in track.Segments.Where(segment => segment.Points.Count >= 2))
            {
                var stride = Math.Max(1, (segment.Points.Count + 9999) / 10000);
                var coordinates = segment.Points.Where((_, index) => index % stride == 0 || index == segment.Points.Count - 1)
                    .Select(point => new[] { point.Longitude, point.Latitude });
                features.Add(new { type = "Feature", properties = new { name = track.Name }, geometry = new { type = "LineString", coordinates } });
            }
            foreach (var point in file.Waypoints.Take(1000))
            {
                var links = file.ExternalMediaReferences.Where(item => item.OwnerId == point.Id)
                    .Select(item => item.Url).Distinct().Take(10).ToArray();
                features.Add(new
                {
                    type = "Feature",
                    properties = new { name = point.Name, description = point.Description, elevation = point.SourceElevation, links },
                    geometry = new { type = "Point", coordinates = new[] { point.Longitude, point.Latitude } }
                });
            }
        }
        return _bridge.SendAsync(MapProtocol.SerializeCommand("SetLocalTrackPreview", new
        {
            geoJson = new { type = "FeatureCollection", features },
            fit,
            order = ++_localTrackPreviewRevision
        }));
    }
}
