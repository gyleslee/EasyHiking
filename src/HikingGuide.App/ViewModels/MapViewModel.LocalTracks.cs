using System.IO;
using System.Security.Cryptography;
using System.Text;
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
    internal Track[] VisibleLibraryTracks { get; private set; } = [];
    internal bool IsRevealed(Guid id) => _temporaryVisibleTrackId == id;
    private int _localTrackPreviewRevision;
    private CancellationTokenSource? _localTrackPhotoRequests;
    private sealed record LocalTrackMarkerMedia(Waypoint Point, TrackImportResult File,
        LocalTrackPhotos.Photo[] Local, ExternalMediaReference[] Online);
    private bool _localTrackViewerOpen;

    private Dictionary<Guid, LocalTrackMarkerMedia> _localTrackPhotos = [];
    private readonly SemaphoreSlim _localTrackThumbnailGate = new(3);
    private readonly SemaphoreSlim _localTrackNetworkThumbnailGate = new(4);
    private static IExternalMediaDownloadService LocalTrackImageDownloader =>
        ((App)System.Windows.Application.Current).FavoriteImageDownloader;
    private readonly ProjectThumbnailService _localTrackThumbnails = new(new ApplicationDataPaths());

    internal Task PrioritizeTrackLayerAsync(string layer) => _bridge?.IsReady == true
        ? _bridge.SendAsync(MapProtocol.SerializeCommand("PrioritizeTrackLayer", new { layer }))
        : Task.CompletedTask;

    internal event EventHandler<MapEventMessage>? LocalTrackPicked;

    internal static Guid LocalTrackMapId(string path) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())).AsSpan(0, 16));

    internal Task SetLocalTrackSelectionAsync(Guid[] selected) => _bridge?.IsReady == true
        ? _bridge.SendAsync(MapProtocol.SerializeCommand("SetLocalTrackSelection",
            new { selected, order = _localTrackPreviewRevision }))
        : Task.CompletedTask;

    internal async Task SetLocalTrackPreviewAsync(IReadOnlyList<TrackImportResult> results, bool fit,
        Guid[]? selected = null, Guid[]? focus = null)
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
        var segments = results.Sum(file => file.TrackSegmentCount);
        var segmentBudget = Math.Max(2, Math.Min(10000, 240000 / Math.Max(1, segments)));
        foreach (var (file, photos, linksByOwner) in lookups)
        {
            var trackId = file.SourceFile is { } path ? LocalTrackMapId(path) : Guid.Empty;
            foreach (var track in file.Tracks)
            foreach (var segment in track.Segments.Where(segment => segment.Points.Count >= 2))
            {
                var stride = Math.Max(1, (segment.Points.Count + segmentBudget - 1) / segmentBudget);
                var coordinates = segment.Points.Where((_, index) => index % stride == 0 || index == segment.Points.Count - 1)
                    .Select(point => new[] { point.Longitude, point.Latitude });
                features.Add(new { type = "Feature", properties = new { name = track.Name, trackId }, geometry = new { type = "LineString", coordinates } });
            }
            foreach (var point in file.Waypoints.Take(1000))
            {
                var references = linksByOwner[point.Id].ToArray();
                var available = photos[point.Id].ToArray();
                var attachedUrls = available.Select(photo => photo.Url).ToHashSet(StringComparer.Ordinal);
                var online = references.Where(item => !attachedUrls.Contains(item.Url)).ToArray();
                if (available.Length + online.Length > 0)
                    images[point.Id] = new(point, file, available, online);
                features.Add(new
                {
                    type = "Feature",
                    properties = new
                    {
                        name = point.Name, namedLabel = point.Name, waypointId = point.Id, trackId,
                        mediaInternalCount = available.Length, mediaExternalCount = online.Length,
                        description = point.Description, elevation = point.SourceElevation,
                        links = references.Select(item => item.Url).Take(10).ToArray()
                    },
                    geometry = new { type = "Point", coordinates = new[] { point.Longitude, point.Latitude } }
                });
            }
        }
        _localTrackPhotos = images;
        VisibleLibraryTracks = results.SelectMany(f => f.Tracks).ToArray();
        await _bridge.SendAsync(MapProtocol.SerializeCommand("SetLocalTrackPreview", new
        {
            geoJson = new { type = "FeatureCollection", features },
            fit, selected, focus,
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
        if (!_localTrackViewerOpen) _ = OpenLocalTrackPhotosAsync(marker, _localTrackPreviewRevision);
    }

    private async Task OpenLocalTrackPhotosAsync(LocalTrackMarkerMedia selected, int order)
    {
        _localTrackViewerOpen = true;
        try
        {
            var track = selected.Point.AssociatedTrackId is { } trackId
                ? selected.File.Tracks.FirstOrDefault(item => item.Id == trackId)
                : selected.File.Tracks.Count == 1 ? selected.File.Tracks[0] : null;
            var candidates = selected.File.Waypoints.Where(point =>
                _localTrackPhotos.TryGetValue(point.Id, out var media) && ReferenceEquals(media.File, selected.File) &&
                (point.AssociatedTrackId == track?.Id || point.AssociatedTrackId is null && selected.File.Tracks.Count == 1))
                .ToArray();
            var album = track is not null && track.Segments.Any(segment => segment.Points.Count >= 2)
                ? await Task.Run(() => MarkerPhotoNavigation.OrderAlongTrack(track, candidates))
                : [selected.Point];
            if (order != _localTrackPreviewRevision) return;
            var index = album.ToList().FindIndex(point => point.Id == selected.Point.Id);
            bool CanMove(int step) => order == _localTrackPreviewRevision && index >= 0 &&
                index + step >= 0 && index + step < album.Count;
            ImageViewerGroup? Navigate(int step)
            {
                if (!CanMove(step) || !_localTrackPhotos.TryGetValue(album[index + step].Id, out var next)) return null;
                index += step;
                _ = SetPhotoViewerMarkerAsync(next.Point);
                return new(PhotoTitle(next), BuildLocalTrackPhotoItems(next));
            }
            var viewer = new FavoriteImageViewerWindow(BuildLocalTrackPhotoItems(selected),
                title: PhotoTitle(selected), navigate: Navigate, canNavigate: CanMove)
            { Owner = System.Windows.Application.Current.MainWindow };
            await SetPhotoViewerMarkerAsync(selected.Point);
            try { viewer.ShowDialog(); }
            finally { await SetPhotoViewerMarkerAsync(null); }
        }
        catch (Exception error)
        {
            _log.Error(error, "打开本地轨迹标注图片失败");
            UserMessage?.Invoke(this, "打开标注图片失败。");
        }
        finally { _localTrackViewerOpen = false; }
    }

    private static string PhotoTitle(LocalTrackMarkerMedia marker) => (marker.Point.Name ?? "标注") + "｜图片";

    private static FavoriteImageViewItem[] BuildLocalTrackPhotoItems(LocalTrackMarkerMedia marker) =>
        marker.Local.Select(photo => new FavoriteImageViewItem(photo.Name,
            token => Task.Run(async () => ProjectPhotoDecoder.Decode(await photo.ReadAsync(token)), token)))
            .Concat(marker.Online.Select(photo => new FavoriteImageViewItem(photo.DisplayName ?? "网络图片",
                token => Task.Run(async () =>
                {
                    var download = await LocalTrackImageDownloader.DownloadAsync(photo.Url, cancellationToken: token);
                    return ProjectPhotoDecoder.Decode(await File.ReadAllBytesAsync(download.CachePath, token));
                }, token)))).ToArray();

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
