using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.App.ViewModels;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App;

public partial class PlaceSearchPanel
{
    private sealed record TrackOption(Track Track)
    {
        public string Name => string.IsNullOrWhiteSpace(Track.Name) ? "未命名轨迹" : Track.Name!;
    }

    private GeoCoordinate? _nearbyCenter;
    private Track? _externalTrack;
    private int _configuredKind = -1;
    private string _alongRadius = "200", _nearbyRadius = "1000";
    private bool IsSpatial => SearchKind?.SelectedIndex > 0;
    private MainViewModel? Main => DataContext as MainViewModel;

    private void InitializeSpatialSearch()
    {
        foreach (var category in GolSpatialSearch.Categories)
            Categories.Children.Add(new CheckBox { Content = category.Name, Tag = category,
                IsChecked = category.SelectedByDefault, Margin = new Thickness(0, 0, 8, 3) });
        ConfigureSearchKind();
    }

    internal Task OpenTrackAsync(Track track)
    {
        _externalTrack = null;
        return SelectTrackAndSearchAsync(track);
    }

    internal Task OpenExternalTrackAsync(Track track)
    {
        _externalTrack = track;
        return SelectTrackAndSearchAsync(track);
    }

    private Task SelectTrackAndSearchAsync(Track track)
    {
        SearchKind.SelectedIndex = 1;
        RefreshTracks(track);
        ResetForModeChange();
        return SearchAsync();
    }

    internal Task OpenNearbyAsync(GeoCoordinate center)
    {
        _nearbyCenter = center;
        SearchKind.SelectedIndex = 2;
        ShowCenter();
        ResetForModeChange();
        return SearchAsync();
    }

    private void OnSearchKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KeywordOptions is not null && SpatialDetails is not null) ConfigureSearchKind();
    }

    private void ConfigureSearchKind()
    {
        int kind = SearchKind.SelectedIndex;
        if (_configuredKind == kind) return;
        if (_configuredKind == 1) _alongRadius = RadiusChoice.Text;
        if (_configuredKind == 2) _nearbyRadius = RadiusChoice.Text;
        _configuredKind = kind;
        KeywordOptions.Visibility = kind == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchHistory.Visibility = KeywordOptions.Visibility;
        SpatialOptions.Visibility = kind == 0 ? Visibility.Collapsed : Visibility.Visible;
        SpatialSort.Visibility = SpatialOptions.Visibility;
        TrackChoice.Visibility = kind == 1 ? Visibility.Visible : Visibility.Collapsed;
        CenterText.Visibility = kind == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (kind == 1)
        {
            RefreshTracks(Main?.PrimarySelectedTrack);
            RadiusLabel.Text = "沿途距离（米）";
            RadiusChoice.ItemsSource = new[] { "100", "200", "500", "1000" };
            RadiusChoice.Text = _alongRadius;
        }
        if (kind == 2)
        {
            ShowCenter();
            RadiusLabel.Text = "搜索半径（米）";
            RadiusChoice.ItemsSource = new[] { "100", "500", "1000", "2000", "5000" };
            RadiusChoice.Text = _nearbyRadius;
        }
        ResetForModeChange();
    }

    private void ShowCenter() => CenterText.Text = _nearbyCenter is { } center
        ? "中心 " + CoordinateDisplay.Pair(center.Latitude, center.Longitude)
        : "在地图上右击，选择「探索周边地物」设置中心。";

    private void RefreshTracks(Track? selection)
    {
        var tracks = (Main?.MapContextProject?.Tracks as IEnumerable<Track>) ?? [];
        if (_externalTrack is { } temporary) tracks = tracks.Prepend(temporary);
        var choices = tracks.Select(track => new TrackOption(track)).ToArray();
        TrackChoice.ItemsSource = choices;
        TrackChoice.SelectedItem = choices.FirstOrDefault(item => ReferenceEquals(item.Track, selection));
    }

    private void ResetForModeChange()
    {
        var previous = _search;
        _search = null;
        previous?.Cancel();
        SetSearchBusy(false);
        _places = [];
        ClearSpatialDetails();
        RefreshResults();
        Status.Text = SearchKind.SelectedIndex switch
        {
            1 => "选择一条轨迹与沿途距离后搜索。",
            2 => "使用地图右键坐标作为周边搜索中心。",
            _ => "输入地点名称或地址。"
        };
    }

    private async Task<SearchResult> SearchSpatialAsync(Func<Place[], Task> publish, CancellationToken token)
    {
        if (!double.TryParse(RadiusChoice.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double radius))
            throw new ArgumentException("请输入有效的距离（米）。");
        var categories = Categories.Children.OfType<CheckBox>().Where(option => option.IsChecked == true)
            .Select(option => (SpatialSearchCategory)option.Tag).ToArray();
        if (categories.Length == 0) throw new ArgumentException("请至少选择一种地物类别。");

        IReadOnlyList<GeoCoordinate>[]? segments = null;
        var center = _nearbyCenter;
        if (SearchKind.SelectedIndex == 1)
        {
            if (TrackChoice.SelectedItem is not TrackOption option ||
                (!ReferenceEquals(option.Track, _externalTrack) && Main?.MapContextProject?.Tracks.Contains(option.Track) != true))
            {
                RefreshTracks(Main?.PrimarySelectedTrack);
                throw new ArgumentException("请从列表选择一条要搜索的轨迹。");
            }
            // Coordinates are copied on the dispatcher before the analysis moves off the UI thread.
            segments = option.Track.Segments.Select(segment => (IReadOnlyList<GeoCoordinate>)segment.Points
                .Select(point => point.Coordinate).ToArray()).ToArray();
        }
        else if (center is null) throw new ArgumentException("请先在地图上右击，选择「探索周边地物」。");

        return await Task.Run(async () =>
        {
            var extent = segments is not null ? SpatialSearchExtent.Along(segments, radius, token)
                : SpatialSearchExtent.Around(center!.Value, radius);
            var root = new ApplicationDataPaths().RootDirectory;
            var catalog = new PbfMapCatalog(Path.Combine(root, "pbf-map-catalog.json"), new GeoDeskTool(GeoDeskTool.DefaultPath));
            var sources = catalog.Read().Sources.Where(source => File.Exists(source.DatabasePath)).ToArray();
            var result = await GolSpatialSearch.SearchAsync(GeoDeskQueryWorker.DefaultExecutable, sources, extent, categories,
                hits => publish(hits.Select(ToPlace).ToArray()), token).ConfigureAwait(false);
            return new SearchResult(result.Hits.Select(ToPlace).ToArray(), result.Note);
        }, token);
    }

    private static Place ToPlace(SpatialSearchHit hit)
    {
        var point = hit.Match.FeaturePoint;
        var elevation = hit.ElevationMeters is double meters ? $"海拔 {meters:F0} m（OSM）" : "海拔未知";
        return new Place(hit.Name, $"{hit.Category} · GOL {hit.Source}\n{CoordinateDisplay.Pair(point.Latitude, point.Longitude)} · {elevation}",
            point, 16) { Spatial = hit };
    }

    private IEnumerable<Place> SortSpatial(IEnumerable<Place> places) => SpatialSort.SelectedIndex switch
    {
        1 => places.OrderBy(place => place.Spatial!.Match.DistanceMeters).ThenBy(place => place.Name, StringComparer.CurrentCulture),
        2 => places.OrderBy(place => place.Spatial!.Category, StringComparer.CurrentCulture).ThenBy(place => place.Name, StringComparer.CurrentCulture),
        3 => places.OrderBy(place => place.Name, StringComparer.CurrentCulture),
        _ => places.OrderBy(place => place.Spatial!.Match.AlongMeters ?? place.Spatial.Match.DistanceMeters)
            .ThenBy(place => place.Spatial!.Match.DistanceMeters).ThenBy(place => place.Spatial!.FeatureId, StringComparer.Ordinal)
    };

    private void ShowSpatialDetails(SpatialSearchHit hit)
    {
        var identity = string.IsNullOrEmpty(hit.FeatureId) ? "OSM 对象编号未知" : "OSM " + hit.FeatureId;
        var alternate = hit.OtherSources.Length == 0 ? "" : "\n其它来源 " + string.Join("、", hit.OtherSources);
        FeatureTags.Text = identity + alternate + "\n" + string.Join("\n", hit.Tags.OrderBy(tag => tag.Key)
            .Select(tag => $"{tag.Key}={tag.Value}"));
        SpatialDetails.Visibility = Visibility.Visible;
        SpatialDetails.IsExpanded = true;
    }

    private void ClearSpatialDetails()
    {
        FeatureTags.Clear();
        SpatialDetails.Visibility = Visibility.Collapsed;
        SpatialDetails.IsExpanded = false;
    }

    private void OnCopyCoordinate(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: Place place })
            Clipboard.SetText(FormattableString.Invariant($"{place.Coordinate.Latitude:F6}, {place.Coordinate.Longitude:F6}"));
    }

    private void OnPlaceWeather(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: Place place } item && Window.GetWindow(this) is MainWindow host)
            host.WeatherAt(new(place.Name, place.Coordinate.Latitude, place.Coordinate.Longitude),
                item.Tag is "favorite" ? "搜索结果关注" : "查询此处天气");
    }

    private void OnAddWaypoint(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: Place place } && Main is not null)
            Main.CopyPlace(place.Name,place.Coordinate);
    }
}
