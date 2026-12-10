using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HikingGuide.App.ViewModels;
using HikingGuide.Application.Maps;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Core.Elevation;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Elevation;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Projects;
using HikingGuide.Infrastructure.TrackFiles;
using Microsoft.Win32;

namespace HikingGuide.App;

public partial class OsmHikingRoutesPanel : UserControl
{
    private readonly string _root = new ApplicationDataPaths().RootDirectory;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _filterTimer;
    private HikingRouteSummary[] _library = [];
    private PbfMapSource[] _sources = [];
    private CancellationTokenSource? _refresh;
    private CancellationTokenSource? _selection;
    private CancellationTokenSource? _export;
    private readonly Dictionary<(string Geometry, string Dem), PropertyRow[]> _elevations = [];
    private HikingRouteGeometry? _geometry;
    private HikingRouteSummary? _current;
    private HikingRouteIndex Index => HikingRouteIndex.ForDataDirectory(_root);
    private MainViewModel? Main => DataContext as MainViewModel;
    private MainWindow? Owner => Window.GetWindow(this) as MainWindow;
    private HikingRouteSummary? Selected => (Routes.SelectedItem as RouteNode)?.Route;

    public OsmHikingRoutesPanel()
    {
        InitializeComponent();
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); RefreshLibrary(); };
        _filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _filterTimer.Tick += (_, _) => { _filterTimer.Stop(); ApplyFilter(); };
        Loaded += (_, _) => Index.Changed += IndexChanged;
        Unloaded += (_, _) => { Index.Changed -= IndexChanged; _refresh?.Cancel(); SuspendPreview(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) SuspendPreview(); };
    }

    private void IndexChanged(object? sender, EventArgs args) => Dispatcher.InvokeAsync(() =>
    {
        if (IsVisible) { _refreshTimer.Stop(); _refreshTimer.Start(); }
    });

    internal async void RefreshLibrary()
    {
        _refresh?.Cancel();
        using var request = new CancellationTokenSource();
        _refresh = request;
        try
        {
            var result = await Task.Run(() =>
            {
                var catalog = new PbfMapCatalog(Path.Combine(_root, "pbf-map-catalog.json"), new GeoDeskTool(GeoDeskTool.DefaultPath));
                var inventory = catalog.Read();
                var sources = inventory.Sources.Where(source => source.DatabasePath is not null).ToArray();
                var ranks = inventory.Configurations.SelectMany(config => config.Members).Where(member => member.Enabled)
                    .GroupBy(member => member.SourceId).ToDictionary(group => group.Key, group => group.Min(member => member.Priority));
                sources = sources.OrderBy(source => ranks.GetValueOrDefault(source.Id, int.MaxValue)).ToArray();
                var states = sources.Select(source => Index.Status(source)).ToArray();
                foreach (var source in sources.Zip(states).Where(pair => pair.Second.Status is
                    HikingRouteIndex.MissingIndexStatus or HikingRouteIndex.SourceChangedStatus or HikingRouteIndex.RegionRulesChangedStatus))
                    Index.Queue(source.First);
                return (Sources: sources, States: states, Library: Index.Read(sources, request.Token));
            }, request.Token);
            request.Token.ThrowIfCancellationRequested();
            _sources = result.Sources;
            SourceStatus.Text = result.Sources.Length == 0 ? "先在地图管理挂载或构建 GOL。" :
                string.Join("\n", result.Sources.Zip(result.States).Select(pair => $"{pair.First.DisplayName} · {pair.Second.Status}"));
            bool changed = !_library.Select(route => (route.Id, route.GeometryKey, route.SourceId, route.Label,
                   Regions: string.Join("|", route.Regions.Select(region => (region.Key, region.Name)))))
                .SequenceEqual(result.Library.Select(route => (route.Id, route.GeometryKey, route.SourceId, route.Label,
                   Regions: string.Join("|", route.Regions.Select(region => (region.Key, region.Name))))));
            _library = result.Library;
            if (changed || Routes.ItemsSource is null) ApplyFilter();
            else if (IsVisible && _current is null && Selected is { } route) await ShowRouteAsync(route);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { SourceStatus.Text = "读取路线索引失败：" + error.Message; }
        finally { if (ReferenceEquals(_refresh, request)) _refresh = null; }
    }

    private void OnIndexAll(object sender, RoutedEventArgs e)
    {
        foreach (var source in _sources) Index.Queue(source);
    }

    private void OnCancelIndex(object sender, RoutedEventArgs e)
    {
        foreach (var source in _sources) Index.Cancel(source.Id);
    }

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        if (_filterTimer is null) return;
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private void ApplyFilter()
    {
        if (Routes is null) return;
        var query = Query.Text.Trim();
        var simplifiedQuery = HasHanText(query) ? SimplifiedChinese(query) : null;
        var filtered = _library.Where(route => (route.Type == "hiking" && HikingType.IsChecked == true ||
            route.Type == "foot" && FootType.IsChecked == true) && (RouteFilter.SelectedIndex switch
        {
            1 => route.Network == "iwn", 2 => route.Network == "nwn", 3 => route.Network == "rwn",
            4 => route.Network == "lwn", 5 => route.Named, 6 => !route.Named, 7 => !route.Incomplete,
            8 => route.Incomplete, _ => true
        }) && (query.Length == 0 || Matches(route, query, simplifiedQuery)))
            .OrderBy(route => route.Name, StringComparer.CurrentCulture).ThenBy(route => route.Id).ToArray();
        var references = filtered.ToDictionary(route => route.Id, HikingRouteDirectory.Places);
        Routes.ItemsSource = query.Length == 0
            ? Group(filtered.SelectMany(route => references[route.Id].Select(placement => (route, placement))).ToArray(), 0)
            : filtered.Select(route => new RouteNode(route, string.Join("\n", references[route.Id].Select(placement => placement.Label)))).ToArray();
        Status.Text = _library.Length == 0 ? "暂无路线。可从 GOL 来源补建索引。" :
            $"全库 {_library.Length:N0} 条 · 当前 {filtered.Length:N0} 条\n地区引用 {references.Values.Sum(placements => placements.Length):N0} 个";
    }

    private static bool Matches(HikingRouteSummary route, string query, string? simplifiedQuery)
    {
        var fields = route.Tags.Where(tag => tag.Key == "name" || tag.Key.StartsWith("name:", StringComparison.Ordinal))
            .Select(tag => tag.Value).Append(route.Name).Append(route.Reference).Append(route.Id.ToString(CultureInfo.InvariantCulture))
            .Append($"R{route.Id}").Concat(route.Regions.Select(region => region.Name));
        return fields.OfType<string>().Any(value => value.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            (simplifiedQuery is not null && HasHanText(value) &&
                SimplifiedChinese(value).Contains(simplifiedQuery, StringComparison.CurrentCultureIgnoreCase)));
    }

    private static bool HasHanText(string text) => text.Any(character => character is >= '\u3400' and <= '\u9fff');

    private static string SimplifiedChinese(string text)
    {
        const uint mapSimplifiedChinese = 0x02000000;
        int size = LCMapStringEx("zh-CN", mapSimplifiedChinese, text, text.Length, null, 0, 0, 0, 0);
        if (size == 0) return text;
        var buffer = new char[size];
        int written = LCMapStringEx("zh-CN", mapSimplifiedChinese, text, text.Length, buffer, size, 0, 0, 0);
        return written > 0 ? new string(buffer, 0, written) : text;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int LCMapStringEx(string locale, uint flags, string source, int length,
        [Out] char[]? destination, int capacity, nint version, nint reserved, nint sortHandle);

    internal static RouteNode[] Group((HikingRouteSummary Route, HikingRouteDirectoryPlacement Placement)[] routes, int depth)
    {
        if (depth == 3) return routes.Select(item => item.Route).DistinctBy(route => route.Id).Select(route => new RouteNode(route)).ToArray();
        if (depth == 1 && routes.All(item => item.Placement.Region.Province is null &&
                item.Placement.Folder == HikingRouteDirectoryFolder.Region)) return Group(routes, 2);
        HikingRouteDirectoryFolder? folder = depth switch
        {
            1 => HikingRouteDirectoryFolder.AcrossProvinces, 2 => HikingRouteDirectoryFolder.AcrossCities, _ => null
        };
        HikingRouteRegion? Area(HikingRouteRegionPath path) => depth switch
        {
            0 => path.Country, 1 => path.Province, _ => path.City
        };
        var areas = routes.Where(item => item.Placement.Folder != folder &&
                !(depth == 2 && item.Placement.Folder == HikingRouteDirectoryFolder.ProvinceDirect))
            .GroupBy(item => Area(item.Placement.Region)?.Id)
            .Select(group => (Region: Area(group.First().Placement.Region), Items: group.ToArray()))
            .OrderBy(group => group.Region is null).ThenBy(group => group.Region?.Name, StringComparer.CurrentCulture)
            .Select(group => new RouteNode(group.Region?.Name ?? (depth switch
            {
                0 => "国家待识别", 1 => "省级地区待识别", _ => "市级地区待识别"
            }), group.Items.Select(item => item.Route.Id).Distinct().Count(), group.Region?.Id ?? 0, () => Group(group.Items, depth + 1))).ToList();
        if (depth is 1 or 2)
        {
            var crossing = routes.Where(item => item.Placement.Folder == folder)
                .Select(item => item.Route).DistinctBy(route => route.Id).ToArray();
            if (crossing.Length > 0)
                areas.Insert(0, new RouteNode(depth == 1 ? "跨省路线" : "跨市路线", crossing.Length, long.MinValue,
                    () => crossing.Select(route => new RouteNode(route)).ToArray()));
        }
        if (depth == 2)
            areas.AddRange(routes.Where(item => item.Placement.Folder == HikingRouteDirectoryFolder.ProvinceDirect)
                .Select(item => item.Route).DistinctBy(route => route.Id).Select(route => new RouteNode(route)));
        return areas.ToArray();
    }

    public sealed class RouteNode : System.ComponentModel.INotifyPropertyChanged
    {
        private Func<RouteNode[]>? _load;
        public RouteNode(HikingRouteSummary route, string? location = null)
        { Route = route; Label = route.Label; Location = location; }
        public RouteNode(string label, int count, long id, Func<RouteNode[]> load)
        { Label = $"{label}（{count:N0}）"; RegionId = id; _load = load; Children.Add(new RouteNode()); }
        private RouteNode() { Label = ""; }
        public string Label { get; }
        public string ToolTip => string.IsNullOrWhiteSpace(Location) ? Label : $"{Label}\n{Location}";
        private string? Location { get; }
        public long RegionId { get; }
        private bool _expanded;
        public bool Expanded
        {
            get => _expanded;
            set
            {
                if (_expanded == value) return;
                _expanded = value;
                PropertyChanged?.Invoke(this, new(nameof(Expanded)));
            }
        }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public HikingRouteSummary? Route { get; }
        public ObservableCollection<RouteNode> Children { get; } = [];
        public void Load()
        {
            if (_load is null) return;
            var children = _load();
            _load = null;
            Children.Clear();
            foreach (var child in children) Children.Add(child);
        }
    }

    private void OnExpand(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: RouteNode node }) node.Load();
    }

    private void OnRouteContext(object sender, MouseButtonEventArgs e)
    {
        var visual = e.OriginalSource as DependencyObject;
        while (visual is Visual && visual is not TreeViewItem) visual = VisualTreeHelper.GetParent(visual);
        if (visual is TreeViewItem { DataContext: RouteNode { Route: not null } } item)
            item.IsSelected = true;
    }

    private void OnOpenMenu(object sender, RoutedEventArgs e)
    {
        if (Selected is null && sender is ContextMenu menu) menu.IsOpen = false;
    }

    private async void OnSelectRoute(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (Selected is { } route) await ShowRouteAsync(route);
        else SuspendPreview();
    }

    internal void SuspendPreview()
    {
        _selection?.Cancel();
        _current = null;
        _geometry = null;
        if (Main is { } main)
        {
            main.SetOsmRouteProperties(null);
            _ = main.Map.SetOsmHikingRoutePreviewAsync(null);
        }
    }

    private async Task ShowRouteAsync(HikingRouteSummary route)
    {
        _selection?.Cancel();
        using var request = new CancellationTokenSource();
        _selection = request;
        _current = route;
        _geometry = null;
        try
        {
            if (Main is { } viewModel) await viewModel.Map.PrioritizeTrackLayerAsync("osm");
            Main?.SetOsmRouteProperties([new("路线名称", route.Name), new("状态", "正在读取路线…")]);
            if (Owner is { } owner) await owner.ShowOsmRoutePropertiesAsync(request.Token);
            var source = SourceName(route);
            var (geometry, tracks) = await Task.Run(() =>
            {
                var shape = Index.LoadGeometry(route);
                return (shape, shape.ToExportTracks(route.Name, source, route.Id, shape.Parts.Select(part => part.Role)));
            }, request.Token);
            request.Token.ThrowIfCancellationRequested();
            _geometry = geometry;
            var mainTrack = geometry.Parts.Any(part => part.IsMain) ? tracks.FirstOrDefault() : null;
            var properties = Describe(route, geometry, mainTrack, tracks);
            Main?.SetOsmRouteProperties(properties);
            if (Main is { } main) await main.Map.SetOsmHikingRoutePreviewAsync(geometry, true);
            request.Token.ThrowIfCancellationRequested();
            var elevations = await ReadElevationPropertiesAsync(route, mainTrack, request.Token);
            request.Token.ThrowIfCancellationRequested();
            Main?.SetOsmRouteProperties([.. properties, .. elevations]);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!request.IsCancellationRequested)
                Main?.SetOsmRouteProperties([new("路线名称", route.Name), new("状态", "读取路线失败：" + error.Message)]);
        }
        finally { if (ReferenceEquals(_selection, request)) _selection = null; }
    }

    private string SourceName(HikingRouteSummary route) => _sources.FirstOrDefault(source => source.Id == route.SourceId)?.DisplayName ?? "GOL";
    private PropertyRow[] Describe(HikingRouteSummary route, HikingRouteGeometry geometry, Track? main, Track[] tracks)
    {
        var rows = new List<PropertyRow>
        {
            new("路线名称", route.Name),
            new("类型", route.Tags.GetValueOrDefault("type") == "superroute" ? "徒步长线" : route.Type == "foot" ? "步行" : "徒步"),
            new("主线里程", main is null ? "无主线" : $"{main.GetTotalLength() / 1000:F2} km"),
            new("路线总长", $"{tracks.Sum(track => track.GetTotalLength()) / 1000:F2} km"),
            new("连续路段", tracks.Sum(track => track.Segments.Count).ToString(CultureInfo.CurrentCulture))
        };
        if (main?.Segments is { Count: > 0 } segments)
        {
            var first = segments[0].Points[0];
            var last = segments[^1].Points[^1];
            rows.Add(new("起点坐标", CoordinateDisplay.Pair(first.Latitude, first.Longitude)));
            rows.Add(new("终点坐标", CoordinateDisplay.Pair(last.Latitude, last.Longitude)));
        }
        rows.Add(new("所在地区", string.Join("\n", HikingRouteDirectory.KnownRegions(route).Select(path =>
            string.Join(" / ", new[] { path.Country?.Name, path.Province?.Name, path.City?.Name }.OfType<string>())).Distinct())));
        rows.Add(new("数据来源", SourceName(route)));
        if (geometry.RetracedMeters > 0)
            rows.Add(new("拼接折返", $"沿原路 {geometry.RetracedMeters / 1000:F2} km，计入路线里程"));
        if (geometry.MissingMembers) rows.Add(new("路线状态", "部分路段缺失"));
        return rows.ToArray();
    }

    private async void OnPreview(object sender, RoutedEventArgs e)
    { if (Selected is { } route) await ShowRouteAsync(route); }

    private void OnCopyName(object sender, RoutedEventArgs e) { if (Selected is { } route) Clipboard.SetText(route.Name); }

    private Track[] Tracks(HikingRouteSummary route, HikingRouteGeometry geometry, IEnumerable<string> roles) =>
        geometry.ToTracks(route.Name, SourceName(route), route.Id, roles);

    private async void OnAlong(object sender, RoutedEventArgs e)
    {
        if (_current is not { } route || _geometry is not { } geometry || Owner is not { } owner) return;
        var main = Tracks(route, geometry, [""]).FirstOrDefault() ??
            Tracks(route, geometry, geometry.Parts.Take(1).Select(part => part.Role)).FirstOrDefault();
        if (main is null) { ActionStatus.Text = "没有可搜索的路线几何。"; return; }
        await owner.ShowOsmTrackSearchAsync(main);
    }

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        if (_current is not { } route || _geometry is not { } geometry || Main is not { } main) return;
        var owner = Owner;
        if (geometry.Parts.Length == 0) { ActionStatus.Text = "没有可加入的路线几何。"; return; }
        if (geometry.MissingMembers && MessageBox.Show(owner, "路线存在缺失成员。加入已取得的路线段？", "加入当前项目",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            if (await main.AddOsmHikingTracksAsync(Tracks(route, geometry, geometry.Parts.Select(part => part.Role))))
                owner?.ShowProjectTree();
            else if (main.MapContextProject is not null)
                ActionStatus.Text = "项目正在处理其它操作，请稍后再试。";
        }
        catch (Exception error) { ActionStatus.Text = "加入路线失败：" + error.Message; }
    }

    private async Task<PropertyRow[]> ReadElevationPropertiesAsync(HikingRouteSummary route, Track? track, CancellationToken token)
    {
        if (System.Windows.Application.Current is not App app || app.DemProvider is null ||
            app.GlobalSettingsService.Current.Terrain3D?.TerrainDemDatabaseId is not Guid databaseId ||
            app.DemCatalog.Databases.FirstOrDefault(database => database.Id == databaseId) is not { } dem)
            return [];
        if (track is null) return [];
        var key = (route.GeometryKey, dem.Fingerprint);
        if (_elevations.TryGetValue(key, out var old)) return old;
        try
        {
            var project = new HikingProject();
            project.AddTrack(track);
            var source = new LocusTerrainDistanceProfile();
            var coordinator = new ElevationAnalysisCoordinator(app.DemCatalog, app.DemProvider);
            var result = await coordinator.AnalyzeDemAsync(project, ElevationAnalysisCoordinator.ForTrack(project, track), databaseId,
                new ElevationAnalysisProfile(source.SampleSpacingMeters, source.SmoothingDistanceMeters, source.SlopeWindowMeters),
                cancellationToken: token);
            static string F(double? value) => value is double height ? $"{height:F0} m" : "未知";
            PropertyRow[] rows =
            [
                new("最高海拔", F(result.Summary.MaximumElevationMeters)),
                new("最低海拔", F(result.Summary.MinimumElevationMeters)),
                new("累计爬升", F(result.Summary.AscentMeters)),
                new("累计下降", F(result.Summary.DescentMeters)),
                new("高程来源", $"地形 DEM · {dem.Name}" + (result.Summary.Availability == ElevationAvailability.Partial ? " · 覆盖不完整" : ""))
            ];
            if (_elevations.Count >= 32) _elevations.Clear();
            return _elevations[key] = rows;
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        { return [new("DEM 高程", error.Message)]; }
    }

    private async void OnExport(object sender, RoutedEventArgs e) => await ExportAsync(false);
    private async void OnExportWaypoints(object sender, RoutedEventArgs e) => await ExportAsync(true);
    private void OnCancelExport(object sender, RoutedEventArgs e) => _export?.Cancel();

    private async Task ExportAsync(bool includeWaypoints)
    {
        if (_export is not null || _current is not { } route || _geometry is not { } geometry || Owner is not { } owner) return;
        var options = new OsmHikingRouteExportOptions(route, geometry, includeWaypoints) { Owner = owner };
        if (options.ShowDialog() != true) return;
        var tracks = geometry.ToExportTracks(route.Name, SourceName(route), route.Id, options.Roles);
        using var request = new CancellationTokenSource();
        _export = request;
        CancelExport.Visibility = Visibility.Visible;
        try
        {
            ActionStatus.Text = "正在准备 GPX…";
            var waypoints = includeWaypoints ? await Task.Run(() => HikingRouteExport.FindWaypointsAsync(GeoDeskQueryWorker.DefaultExecutable,
                _sources, tracks, geometry, options.Radius, options.Categories, options.IncludeUnnamed, options.IncludeMembers, request.Token), request.Token)
                : new HikingRouteWaypoints([], []);
            if (options.UseDem) await FillDemAsync(tracks, request.Token);
            request.Token.ThrowIfCancellationRequested();
            var info = $"{route.Name}\n{tracks.Sum(track => track.GetTotalLength()) / 1000:F2} km · {tracks.Sum(track => track.Segments.Count)} 段 · " +
                $"{tracks.Length} 条轨迹 · {waypoints.Waypoints.Length} 个航点\n{geometry.State}\n" +
                string.Join("、", waypoints.Waypoints.GroupBy(point => point.OriginalAttributes["gpx:type"])
                    .Select(group => $"{group.Key} {group.Count()}")) + "\n" + string.Join("\n", waypoints.Notes);
            if (MessageBox.Show(owner, info + "\n继续保存 GPX？", "GPX 导出预览", MessageBoxButton.YesNo,
                route.Incomplete || waypoints.Notes.Length > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information) != MessageBoxResult.Yes) return;
            var dialog = new SaveFileDialog { Title = "导出 OSM 徒步路线", Filter = "GPX 轨迹|*.gpx", DefaultExt = ".gpx",
                FileName = string.Concat(route.Name.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)) };
            if (dialog.ShowDialog(owner) != true) return;
            await new GpxTrackExporter().ExportAsync(new TrackExportRequest
            {
                DocumentName = route.Name, Description = $"来源为 OpenStreetMap 路线关系 R{route.Id}\n" +
                    "© OpenStreetMap contributors · https://www.openstreetmap.org/copyright", Tracks = tracks, Waypoints = waypoints.Waypoints
            }, dialog.FileName, overwrite: true, cancellationToken: request.Token);
            ActionStatus.Text = $"已导出 {tracks.Length} 条轨迹、{waypoints.Waypoints.Length} 个航点。";
        }
        catch (OperationCanceledException) { ActionStatus.Text = "已取消导出。"; }
        catch (Exception error) { ActionStatus.Text = "GPX 导出失败：" + error.Message; }
        finally { _export = null; CancelExport.Visibility = Visibility.Collapsed; }
    }

    private async Task FillDemAsync(Track[] tracks, CancellationToken token)
    {
        if (System.Windows.Application.Current is not App app || app.DemProvider is null ||
            app.GlobalSettingsService.Current.Terrain3D?.TerrainDemDatabaseId is not Guid databaseId) return;
        await Task.Run(async () =>
        {
            foreach (var point in tracks.SelectMany(track => track.Segments).SelectMany(segment => segment.Points))
            {
                token.ThrowIfCancellationRequested();
                point.SourceElevation = await app.DemProvider.SampleAsync(databaseId, point.Coordinate, token);
                point.SourceElevationFromDem = point.SourceElevation.HasValue;
            }
        }, token);
    }
}
