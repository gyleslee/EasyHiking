using System.IO;
using HikingGuide.App.LocalTracks;
using HikingGuide.App.Services;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Projects;
using HikingGuide.Infrastructure.Media;
using HikingGuide.Application.Media;
using HikingGuide.Application.TrackFiles;

namespace HikingGuide.App.ViewModels;

public sealed partial class MapViewModel
{
    private int _localTrackPreviewRevision;
    private CancellationTokenSource? _localTrackPhotoRequests;
    private sealed record LocalTrackMarkerMedia(string Name, LocalTrackPhotos.Photo[] Local, ExternalMediaReference[] Online);

    private Dictionary<Guid, LocalTrackMarkerMedia> _localTrackPhotos = [];
    private readonly SemaphoreSlim _localTrackThumbnailGate = new(3);
    private readonly SemaphoreSlim _localTrackNetworkThumbnailGate = new(4);
    private static IExternalMediaDownloadService LocalTrackImageDownloader =>
        ((App)System.Windows.Application.Current).FavoriteImageDownloader;
    private readonly ProjectThumbnailService _localTrackThumbnails = new(new ApplicationDataPaths());

    internal Task PrioritizeTrackLayerAsync(string layer) => _bridge?.IsReady == true
        ? _bridge.SendAsync(MapProtocol.SerializeCommand("PrioritizeTrackLayer", new { layer }))
        : Task.CompletedTask;

    internal async Task SetLocalTrackPreviewAsync(IReadOnlyList<TrackImportResult> results, bool fit)
    {
        if (_bridge?.IsReady != true) return;
        var revision = ++_localTrackPreviewRevision;
        _localTrackPhotoRequests?.Cancel();
        _localTrackPhotoRequests?.Dispose();
        _localTrackPhotoRequests = new CancellationTokenSource();
        var images = new Dictionary<Guid, LocalTrackMarkerMedia>();
        var lookups = await Task.Run(() => results.Select(LocalTrackPhotosForFile).ToArray());
        if (revision != _localTrackPreviewRevision) return;
        var features = new List<object>();
        foreach (var (file, photos, linksByOwner) in lookups)
        {
            foreach (var track in file.Tracks)
            foreach (var segment in track.Segments.Where(segment => segment.Points.Count >= 2))
            {
                var stride = Math.Max(1, (segment.Points.Count + 9999) / 10000);
                var coordinates = segment.Points.Where((_, index) => index % stride == 0 || index == segment.Points.Count - 1)
                    .Select(point => new[] { point.Longitude, point.Latitude });
                features.Add(new { type = "Feature", properties = new { name = track.Name, color = TrackDisplayColor.IsValid(track.DisplayColor) ? track.DisplayColor : "#146d89" }, geometry = new { type = "LineString", coordinates } });
            }
            foreach (var point in file.Waypoints.Take(1000))
            {
                var references = linksByOwner[point.Id].ToArray();
                var available = photos[point.Id].ToArray();
                var attachedUrls = available.Select(photo => photo.Url).ToHashSet(StringComparer.Ordinal);
                var online = references.Where(item => !attachedUrls.Contains(item.Url)).ToArray();
                if (available.Length + online.Length > 0)
                    images[point.Id] = new(point.Name ?? "标注", available, online);
                features.Add(new
                {
                    type = "Feature",
                    properties = new
                    {
                        name = point.Name, namedLabel = point.Name, waypointId = point.Id,
                        mediaInternalCount = available.Length, mediaExternalCount = online.Length,
                        description = point.Description, elevation = point.SourceElevation,
                        links = references.Select(item => item.Url).Take(10).ToArray()
                    },
                    geometry = new { type = "Point", coordinates = new[] { point.Longitude, point.Latitude } }
                });
            }
        }
        _localTrackPhotos = images;
        await _bridge.SendAsync(MapProtocol.SerializeCommand("SetLocalTrackPreview", new
        {
            geoJson = new { type = "FeatureCollection", features },
            fit,
            order = revision
        }));
    }
    private static (TrackImportResult File, ILookup<Guid, LocalTrackPhotos.Photo> Photos, ILookup<Guid, ExternalMediaReference> Links)
        LocalTrackPhotosForFile(TrackImportResult file) =>
        (file, LocalTrackPhotos.Find(file), file.ExternalMediaReferences.OrderBy(item => item.DisplayOrder)
            .DistinctBy(item => (item.OwnerId, item.Url)).ToLookup(item => item.OwnerId));

    private void HandleLocalTrackPhotoEvent(MapEventMessage value)
    {
        if (value.RequestId != _localTrackPreviewRevision || value.WaypointId is not { } id ||
            !_localTrackPhotos.TryGetValue(id, out var marker) || _localTrackPhotoRequests is not { } requests) return;
        if (value.Type == "LocalTrackThumbnailRequested")
        {
            _ = SendLocalTrackThumbnailAsync(id, marker, _localTrackPreviewRevision, requests.Token);
            return;
        }
        var imageDownloader = marker.Online.Length > 0 ? LocalTrackImageDownloader : null;
        var items = marker.Local.Select(photo => new FavoriteImageViewItem(photo.Name,
            token => Task.Run(async () => FavoriteImageService.Decode(await photo.ReadAsync(token)), token)))
            .Concat(marker.Online.Select(photo => new FavoriteImageViewItem(photo.DisplayName ?? "网络图片",
                token => Task.Run(async () =>
                {
                    var download = await imageDownloader!.DownloadAsync(photo.Url, cancellationToken: token);
                    return FavoriteImageService.Decode(await File.ReadAllBytesAsync(download.CachePath, token));
                }, token)))).ToArray();
        new FavoriteImageViewerWindow(items, title: marker.Name + " · 标注图片")
        { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
    }

    private async Task SendLocalTrackThumbnailAsync(Guid id, LocalTrackMarkerMedia marker, int order, CancellationToken token)
    {
        byte[]? thumbnail = null;
        try
        {
            if (marker.Local.Length > 0)
            {
                await _localTrackThumbnailGate.WaitAsync(token);
                try
                {
                    foreach (var photo in marker.Local)
                    {
                        try
                        {
                            var bytes = await Task.Run(() => photo.ReadAsync(token), token);
                            thumbnail = await _localTrackThumbnails.GetThumbnailAsync(bytes, token);
                            break;
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
                        { System.Diagnostics.Debug.WriteLine(error); }
                    }
                }
                finally { _localTrackThumbnailGate.Release(); }
            }
            if (thumbnail is null && marker.Online.Length > 0)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(9));
                await _localTrackNetworkThumbnailGate.WaitAsync(timeout.Token);
                try
                {
                    foreach (var photo in marker.Online.Take(2))
                    {
                        try
                        {
                            var downloader = LocalTrackImageDownloader;
                            var download = await Task.Run(() => downloader.DownloadAsync(photo.Url,
                                cancellationToken: timeout.Token), timeout.Token);
                            thumbnail = await _localTrackThumbnails.GetDownloadedThumbnailAsync(download, timeout.Token);
                            break;
                        }
                        catch (ExternalMediaException error) { System.Diagnostics.Debug.WriteLine(error); }
                    }
                }
                finally { _localTrackNetworkThumbnailGate.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
        if (order != _localTrackPreviewRevision || token.IsCancellationRequested || _bridge?.IsReady != true) return;
        var url = thumbnail is not null && _bridge is IMediaMapBridge media
            ? media.RegisterMediaThumbnail(thumbnail) : null;
        await _bridge.SendAsync(MapProtocol.SerializeCommand("SetLocalTrackThumbnail", new { id, url, order }));
    }
}
