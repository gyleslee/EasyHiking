using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HikingGuide.App.ViewModels;
using HikingGuide.Core.Geometry;
using HikingGuide.Application.Maps;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using NetTopologySuite.Algorithm.Locate;
using NetTopologySuite.Geometries;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App;

public partial class PlaceSearchPanel : UserControl
{
    private const int HistoryLimit = 20;
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 1024 * 1024
    };
    private readonly string _historyPath = Path.Combine(new ApplicationDataPaths().RootDirectory, "place-search-history.json");
    private readonly List<string> _history = [];
    private CancellationTokenSource? _search;
    private bool _historyLoaded;
    private bool _updatingFilters;
    private Place[] _places = [];
    private const string AllProvinces = "全部省份";
    private const string AllCities = "全部城市";
    private const string Unknown = "未识别";
    private static readonly string[] NameKeys = ["name:zh-Hans", "name:zh", "name", "alt_name", "loc_name",
        "official_name", "name:zh-Hant", "name:en", "old_name", "short_name", "int_name"];

    public PlaceSearchPanel()
    {
        InitializeComponent();
        InitializeSpatialSearch();
        RefreshResults();
        Loaded += (_, _) => LoadHistory();
        Unloaded += (_, _) => _search?.Cancel();
    }

    private async void OnSearch(object sender, RoutedEventArgs e)
    {
        if (_search is { } current) current.Cancel();
        else await SearchAsync();
    }

    private async void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchAsync();
    }

    private async void OnHistory(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: string query })
        {
            SearchKind.SelectedIndex = 0;
            Query.Text = query;
            await SearchAsync();
        }
    }

    private async Task SearchAsync()
    {
        if (_search is not null) return;
        var query = Query.Text.Trim();
        bool spatial = IsSpatial;
        if (!spatial && query.Length == 0) { Status.Text = "请输入地点名称或地址。"; return; }
        using var search = new CancellationTokenSource();
        _search = search;
        SetSearchBusy(true);
        _places = [];
        ClearSpatialDetails();
        _updatingFilters = true;
        ProvinceFilter.SelectedIndex = CityFilter.SelectedIndex = 0;
        _updatingFilters = false;
        RefreshResults();
        Status.Text = "正在搜索…";
        try
        {
            if (Main is { } main) await main.Map.ClearPlaceSearchHighlightAsync();
            search.Token.ThrowIfCancellationRequested();
            var offline = SearchSource.SelectedIndex == 0;
            var exact = SearchMode.SelectedIndex == 1;
            var result = spatial ? await SearchSpatialAsync(Publish, search.Token) : offline
                ? await SearchGolAsync(query, exact, Publish, search.Token)
                : new SearchResult(await SearchOnlineAsync(query, exact, search.Token), null);
            if (!ReferenceEquals(_search, search)) return;
            search.Token.ThrowIfCancellationRequested();
            _places = spatial ? result.Places : result.Places.OrderBy(place => !MatchesName(place.Name, query))
                .ThenBy(place => place.Name.Length).ToArray();
            RefreshResults();
            Status.Text = result.Places.Length == 0 ? (spatial ? "当前范围内没有匹配的地物。" : "没有找到地点，可试试更短或更具体的地名。")
                : $"找到 {result.Places.Length} 个候选，点击即可定位。";
            if (result.Note is not null) Status.Text += " " + result.Note;
            if (spatial) return;
            _history.RemoveAll(item => string.Equals(item, query, StringComparison.OrdinalIgnoreCase));
            _history.Insert(0, query);
            if (_history.Count > HistoryLimit) _history.RemoveAt(HistoryLimit);
            SaveHistory();
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_search, search)) Status.Text = search.IsCancellationRequested
                ? $"搜索已取消，保留已显示的 {_places.Length} 项。" : "搜索超时，请稍后重试。";
        }
        catch (HttpRequestException)
        {
            if (ReferenceEquals(_search, search)) Status.Text = "暂时无法连接在线地点服务，请检查网络后重试。";
        }
        catch (ArgumentException error)
        {
            if (ReferenceEquals(_search, search)) Status.Text = error.Message;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or IOException or UnauthorizedAccessException)
        {
            if (ReferenceEquals(_search, search)) Status.Text = "未能读取地点结果，请稍后重试。";
        }
        finally
        {
            if (ReferenceEquals(_search, search))
            {
                _search = null;
                SetSearchBusy(false);
            }
        }

        Task Publish(Place[] places) => Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_search, search) || search.IsCancellationRequested) return;
            _places = places;
            RefreshResults();
            Status.Text = $"正在搜索，已找到 {_places.Length} 项…";
        }).Task;
    }

    private void SetSearchBusy(bool busy)
    {
        KeywordOptions.IsEnabled = SpatialOptions.IsEnabled = !busy;
        SearchButton.Content = busy ? "取消" : "搜索";
    }

    private void OnRegionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingFilters) RefreshResults();
    }

    private void RefreshResults()
    {
        if (ProvinceFilter is null || CityFilter is null || Results is null) return;
        if (IsSpatial)
        {
            Results.ItemsSource = SortSpatial(_places).ToArray();
            return;
        }
        _updatingFilters = true;
        try
        {
            var province = SelectOptions(ProvinceFilter, AllProvinces, _places.Select(place => place.Province ?? Unknown));
            var provinceRows = _places.Where(place => province == AllProvinces || (place.Province ?? Unknown) == province).ToArray();
            var city = SelectOptions(CityFilter, AllCities, provinceRows.Select(place => place.City ?? Unknown));
            Results.ItemsSource = provinceRows.Where(place => city == AllCities || (place.City ?? Unknown) == city).ToArray();
        }
        finally { _updatingFilters = false; }
    }

    private static string SelectOptions(ComboBox box, string all, IEnumerable<string> names)
    {
        var selected = box.SelectedItem as string;
        var choices = names.Distinct().OrderBy(name => name, StringComparer.Create(
            System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), true)).Prepend(all).ToArray();
        if (box.ItemsSource is not string[] old || !choices.SequenceEqual(old)) box.ItemsSource = choices;
        var choice = selected is not null && choices.Contains(selected) ? selected : all;
        box.SelectedItem = choice;
        return choice;
    }

    private static bool MatchesName(string name, string query) =>
        string.Equals(name.Trim(), query, StringComparison.OrdinalIgnoreCase);

    private static async Task<Place[]> SearchOnlineAsync(string query, bool exact, CancellationToken token)
    {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://photon.komoot.io/api/?limit=50&q=" + Uri.EscapeDataString(query));
            request.Headers.UserAgent.ParseAdd("EasyHiking/2.0.0");
            request.Headers.AcceptLanguage.ParseAdd("zh");
            using var response = await Client.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            var found = new PlaceAccumulator();
            foreach (var feature in document.RootElement.GetProperty("features").EnumerateArray())
                if (ParsePlace(feature, exact) is { } place && (!exact || MatchesName(place.Name, query)))
                    found.Add(place);
            return found.Rows.ToArray();
    }

    private static async Task<SearchResult> SearchGolAsync(string query, bool exact, Func<Place[], Task> publish, CancellationToken token)
    {
        // These characters have special meanings in GOQL. Keep user input inside one literal.
        if (query.Any(character => char.IsControl(character) || character is '"' or '\\' or '*'))
            return new([], "请输入地名文字，去掉引号、反斜杠或星号。");

        var root = new ApplicationDataPaths().RootDirectory;
        var catalog = new PbfMapCatalog(Path.Combine(root, "pbf-map-catalog.json"), new GeoDeskTool(GeoDeskTool.DefaultPath));
        var sources = catalog.Read().Sources.Where(source => source.DatabasePath is not null).ToArray();
        if (sources.Length == 0) return new([], "请先在地图管理挂载或构建 GOL。");

        var keys = exact ? NameKeys : NameKeys.Concat(["ref", "addr:housename", "addr:place"]);
        var pattern = exact ? query : $"*{query}*";
        // Get the common name index back to the UI before searching variants and address fields.
        var selectors = new List<string>
        {
            $"*[\"name\"=\"{pattern}\"]",
            string.Join(",", keys.Where(key => key != "name").Select(key => $"*[\"{key}\"=\"{pattern}\"]"))
        };
        if (!exact) selectors.Add($"*[\"addr:street\"=\"{pattern}\"]");
        var places = new PlaceAccumulator();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var failed = new HashSet<Guid>();
        bool truncated = false;
        await using var worker = new GeoDeskQueryWorker(GeoDeskQueryWorker.DefaultExecutable);
        foreach (var selector in selectors)
        {
            if (selector.StartsWith("*[\"addr:street\"", StringComparison.Ordinal) && places.Rows.Any()) continue;
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var bounds = source.Coverage ?? new VectorCoverage(-180, -85, 180, 85);
                    var pending = new Stack<(VectorCoverage Area, int Depth)>();
                    pending.Push((bounds, 0));
                    int remainingQueries = 128;
                    while (pending.TryPop(out var part))
                    {
                        if (remainingQueries-- == 0) { truncated = true; break; }
                        var found = await worker.QueryAsync(source, part.Area, selector, 384, token).ConfigureAwait(false);
                        foreach (var feature in found.Features)
                        {
                            token.ThrowIfCancellationRequested();
                            var id = feature.TryGetProperty("id", out var elementId) ? elementId.ToString() : feature.GetRawText();
                            if (!seen.Add(id)) continue;
                            if (ParseGolPlace(feature, query, exact) is { } place)
                                places.Add(place with { Source = source });
                        }
                        if (found.Features.Count > 0) await publish(places.Rows.ToArray()).ConfigureAwait(false);

                        if (!found.Limited) continue;
                        if (part.Depth >= 16) { truncated = true; continue; }
                        var area = part.Area;
                        var midX = (area.West + area.East) / 2;
                        var midY = (area.South + area.North) / 2;
                        if (area.East - area.West >= area.North - area.South)
                        {
                            pending.Push((area with { West = midX }, part.Depth + 1));
                            pending.Push((area with { East = midX }, part.Depth + 1));
                        }
                        else
                        {
                            pending.Push((area with { South = midY }, part.Depth + 1));
                            pending.Push((area with { North = midY }, part.Depth + 1));
                        }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failed.Add(source.Id);
                }
            }
        }

        var items = places.Rows.ToArray();
        var cells = new System.Collections.Concurrent.ConcurrentQueue<int[]>(
            Enumerable.Range(0, items.Length).GroupBy(index => (items[index].Source!.Id,
                Math.Floor(items[index].Coordinate.Longitude), Math.Floor(items[index].Coordinate.Latitude)))
                .Select(group => group.ToArray()));
        using var publishGate = new SemaphoreSlim(1, 1);
        await Task.WhenAll(Enumerable.Range(0, Math.Min(3, cells.Count)).Select(EnrichAsync)).ConfigureAwait(false);
        var notes = new List<string>();
        if (failed.Count > 0) notes.Add($"{failed.Count} 个 GOL 未完成查询。");
        if (truncated) notes.Add("匹配过多，部分区域未能查完，请输入更具体的关键词。");
        return new(items, notes.Count == 0 ? null : string.Join(" ", notes));

        async Task EnrichAsync(int lane)
        {
            await using var extra = lane == 0 ? null : new GeoDeskQueryWorker(GeoDeskQueryWorker.DefaultExecutable);
            var resolver = new GolAdministrativeAreas(extra ?? worker);
            while (cells.TryDequeue(out var indices))
            {
                var enriched = new List<(int Index, Place Place)>(indices.Length);
                foreach (int index in indices)
                {
                    token.ThrowIfCancellationRequested();
                    var place = items[index];
                    var source = place.Source!;
                    var parents = place.Province is not null && place.City is not null
                        ? [] : await resolver.FindAsync(source, place.Coordinate, token).ConfigureAwait(false);
                    var line = string.Join(" › ", parents.Select(area => area.Name)
                        .Concat(place.Parent.Split(" › ", StringSplitOptions.RemoveEmptyEntries))
                        .Where(name => name != place.Name).Distinct(StringComparer.Ordinal));
                    var province = place.Province ?? parents.FirstOrDefault(area => area.Level == 4)?.Name;
                    var city = place.City ?? parents.FirstOrDefault(area => area.Level == 5)?.Name;
                    city ??= parents.FirstOrDefault(area => area.Level == 6 && IsPrefecture(area.Name))?.Name;
                    if (city is null && province is "北京市" or "天津市" or "上海市" or "重庆市") city = province;
                    enriched.Add((index, place with
                    {
                        Parent = (line.Length == 0 ? "省市资料缺失" : line) + $" · GOL：{source.DisplayName}",
                        Province = province, City = city
                    }));
                }
                await publishGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    foreach (var result in enriched) items[result.Index] = result.Place;
                    await publish((Place[])items.Clone()).ConfigureAwait(false);
                }
                finally { publishGate.Release(); }
            }
        }
    }

    private static bool IsPrefecture(string name) =>
        name.EndsWith('市') || name.EndsWith("自治州", StringComparison.Ordinal) ||
        name.EndsWith("地区", StringComparison.Ordinal) || name.EndsWith('盟');

    private static string? GolTag(JsonElement tags, string key) =>
        tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()!.Trim() : null;

    private static string? GolName(JsonElement tags) =>
        GolTag(tags, "name:zh-Hans") ?? GolTag(tags, "name:zh") ?? GolTag(tags, "name") ??
        GolTag(tags, "alt_name") ?? GolTag(tags, "loc_name") ?? GolTag(tags, "official_name") ??
        GolTag(tags, "name:zh-Hant") ?? GolTag(tags, "name:en") ?? GolTag(tags, "old_name") ??
        GolTag(tags, "short_name") ?? GolTag(tags, "int_name") ?? GolTag(tags, "ref") ??
        GolTag(tags, "addr:housename") ?? GolTag(tags, "addr:street") ?? GolTag(tags, "addr:place");

    private static Place? ParseGolPlace(JsonElement feature, string query, bool exact)
    {
        if (!feature.TryGetProperty("properties", out var tags) || !feature.TryGetProperty("geometry", out var geometry))
            return null;
        var matching = NameKeys.Select(key => GolTag(tags, key)).OfType<string>().FirstOrDefault(name => MatchesName(name, query));
        var address = string.Join(" ", new[] { GolTag(tags, "addr:street"), GolTag(tags, "addr:housenumber") }.OfType<string>());
        var name = matching ?? (exact ? null : GolName(tags) ?? (address.Length > 0 ? address : null));
        if (name is null) return null;
        try
        {
            if (GeoDeskMvtCodec.ReadWgs84Geometry(geometry) is not { IsEmpty: false } shape) return null;
            var coordinate = shape.InteriorPoint.Coordinate ?? shape.Coordinate;
            if (coordinate is null || !double.IsFinite(coordinate.X) || !double.IsFinite(coordinate.Y) ||
                coordinate.X is < -180 or > 180 || coordinate.Y is < -85.051129 or > 85.051129) return null;
            var parents = new[] { "addr:province", "addr:state", "addr:county", "addr:city", "addr:district", "addr:suburb", "is_in" }
                .Select(key => GolTag(tags, key)).OfType<string>().Where(value => value != name).Distinct();
            var zoom = GolTag(tags, "place") switch { "country" => 5, "state" or "province" => 8, "city" or "town" => 12, _ => 16 };
            var road = shape.Dimension == Dimension.Curve && GolTag(tags, "highway") is not null;
            return new(name, string.Join(" › ", parents), new(coordinate.Y, coordinate.X), zoom)
            {
                Province = GolTag(tags, "addr:province") ?? GolTag(tags, "addr:state"),
                City = GolTag(tags, "addr:city"),
                Road = road, RoadGeometry = road ? shape : null
            };
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or KeyNotFoundException or TopologyException)
        { return null; }
    }

    private sealed class GolAdministrativeAreas(GeoDeskQueryWorker worker)
    {
        public sealed record Area(int Level, string Name, IndexedPointInAreaLocator Locator);
        private readonly Dictionary<(Guid, int, int), Area[]> _cache = [];

        private static bool TryReadLevel(JsonElement tags, out int level)
        {
            level = 0;
            if (!tags.TryGetProperty("admin_level", out var value)) return false;
            return value.ValueKind switch
            {
                JsonValueKind.Number => value.TryGetInt32(out level),
                JsonValueKind.String => int.TryParse(value.GetString(), out level),
                _ => false
            };
        }

        public async Task<Area[]> FindAsync(PbfMapSource source, GeoCoordinate point, CancellationToken token)
        {
            var x = (int)Math.Floor(point.Longitude);
            var y = (int)Math.Floor(point.Latitude);
            if (!_cache.TryGetValue((source.Id, x, y), out var areas))
            {
                var list = new List<Area>();
                try
                {
                    var box = new VectorCoverage(x, y, Math.Min(x + 1, 180), y + 1);
                    var found = await worker.QueryAsync(source, box,
                        "a[boundary=administrative][admin_level=4,5,6]", 100, token).ConfigureAwait(false);
                    foreach (var feature in found.Features)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!feature.TryGetProperty("properties", out var tags) ||
                            !feature.TryGetProperty("geometry", out var geometry) || GolName(tags) is not { } name ||
                            !TryReadLevel(tags, out var level)) continue;
                        try
                        {
                            if (GeoDeskMvtCodec.ReadWgs84Geometry(geometry) is { IsEmpty: false } shape &&
                                shape is Polygon or MultiPolygon)
                                list.Add(new(level, name, new(shape)));
                        }
                        catch (Exception error) when (error is ArgumentException or InvalidOperationException or KeyNotFoundException)
                        { }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                if (_cache.Count >= 64) _cache.Clear();
                _cache[(source.Id, x, y)] = areas = list.ToArray();
            }
            var location = new Coordinate(point.Longitude, point.Latitude);
            return areas.Where(area => area.Locator.Locate(location) != Location.Exterior)
                .OrderBy(area => area.Level).DistinctBy(area => (area.Level, area.Name)).ToArray();
        }
    }
    private sealed record SearchResult(Place[] Places, string? Note);
    private static Place? ParsePlace(JsonElement feature, bool exact)
    {
        if (!feature.TryGetProperty("properties", out var properties) ||
            !feature.TryGetProperty("geometry", out var geometry) ||
            !geometry.TryGetProperty("coordinates", out var coordinates) ||
            coordinates.ValueKind != JsonValueKind.Array || coordinates.GetArrayLength() < 2 ||
            coordinates[0].ValueKind != JsonValueKind.Number || coordinates[1].ValueKind != JsonValueKind.Number ||
            !coordinates[0].TryGetDouble(out var longitude) || !coordinates[1].TryGetDouble(out var latitude) ||
            !double.IsFinite(longitude) || !double.IsFinite(latitude) ||
            longitude is < -180 or > 180 || latitude is < -85.051129 or > 85.051129) return null;
        string? Get(string key) => properties.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString()?.Trim() : null;
        var address = string.Join(" ", new[] { Get("street"), Get("housenumber") }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var name = Get("name");
        if (!exact && string.IsNullOrWhiteSpace(name)) name = address;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var parents = new[] { "country", "state", "county", "city", "district", "locality" }
            .Select(Get).Where(value => !string.IsNullOrWhiteSpace(value) && value != name).Distinct();
        var parent = string.Join(" › ", parents);
        var zoom = Get("type") switch { "country" => 5, "state" => 8, "county" or "city" => 12, "district" => 14, _ => 16 };
        var road = Get("type") == "street" || Get("osm_key") == "highway" && Get("osm_type") == "W";
        return new(name, parent.Length == 0 ? "暂无上级地点信息" : parent, new(latitude, longitude), zoom)
        {
            Province = Get("state") ?? (Get("type") == "state" ? name : null),
            City = Get("city") ?? (Get("type") == "city" ? name : null),
            Road = road, RoadGeometry = road ? new NetTopologySuite.Geometries.Point(longitude, latitude) : null
        };
    }

    private async void OnLocate(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Place place } || DataContext is not MainViewModel main) return;
        try
        {
            if (place.Spatial is { } hit) ShowSpatialDetails(hit);
            Status.Text = await main.Map.LocatePlaceAsync(place.Coordinate, place.Zoom, place.Name)
                ? $"已定位：{place.Name}" : "地图尚未就绪，请稍后再次点击。";
        }
        catch (InvalidOperationException) { Status.Text = "地图尚未就绪，请稍后再次点击。"; }
    }

    private async void OnCopyFavorite(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: Place place } || Window.GetWindow(this) is not MainWindow window) return;
        try { await window.FavoritesContent.AddAsync(place.Coordinate, place.Name); }
        catch (Exception error) when (error is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        { Status.Text = "无法复制收藏点：" + error.Message; }
    }

    private void LoadHistory()
    {
        if (_historyLoaded) return;
        _historyLoaded = true;
        try
        {
            if (File.Exists(_historyPath) && new FileInfo(_historyPath).Length <= 65536)
                _history.AddRange((JsonSerializer.Deserialize<string[]>(File.ReadAllText(_historyPath)) ?? [])
                    .Where(item => !string.IsNullOrWhiteSpace(item) && item.Length <= 120)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(HistoryLimit));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        RefreshHistory();
    }

    private void OnClearHistory(object sender, RoutedEventArgs e)
    {
        _history.Clear();
        SaveHistory();
    }

    private void RefreshHistory()
    {
        History.ItemsSource = _history.ToArray();
        ClearButton.IsEnabled = _history.Count > 0;
    }

    private void SaveHistory()
    {
        RefreshHistory();
        var staging = _historyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_historyPath)!);
            File.WriteAllText(staging, JsonSerializer.Serialize(_history));
            File.Move(staging, _historyPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text += " 当前会话可用，搜索历史未能写入磁盘。";
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record Place(string Name, string Parent, GeoCoordinate Coordinate, int Zoom)
    {
        public string? Province { get; init; }
        public string? City { get; init; }
        public bool Road { get; init; }
        public Geometry? RoadGeometry { get; init; }
        public PbfMapSource? Source { get; init; }
        public SpatialSearchHit? Spatial { get; init; }
        public Visibility MetricsVisibility => Spatial is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility AlongVisibility => Spatial?.Match.AlongMeters is null ? Visibility.Collapsed : Visibility.Visible;
        public string? AlongMetric => Spatial?.Match.AlongMeters is double along ? $"沿轨迹 {along / 1000:F2} km" : null;
        public string? DistanceMetric => Spatial?.Match is { } match
            ? $"{(match.AlongMeters is null ? "距搜索中心" : "距轨迹")} {match.DistanceMeters:F0} m"
            : null;
    }

    private sealed class PlaceAccumulator
    {
        private readonly Dictionary<string, List<Place>> _byName = new(StringComparer.OrdinalIgnoreCase);
        public IEnumerable<Place> Rows => _byName.Values.SelectMany(rows => rows);

        public void Add(Place place)
        {
            if (!_byName.TryGetValue(place.Name, out var rows)) _byName.Add(place.Name, rows = []);
            if (!place.Road)
            {
                if (!rows.Any(row => !row.Road && row.Coordinate == place.Coordinate)) rows.Add(place);
                return;
            }
            var matches = rows.Where(row => SameRoad(row, place)).ToArray();
            if (matches.Length == 0) { rows.Add(place); return; }

            // A segment can connect multiple previously independent portions of the same road.
            var first = matches[0];
            if (place.RoadGeometry is { } shape)
                first = first with { RoadGeometry = shape.Factory.BuildGeometry(
                    matches.Select(row => row.RoadGeometry).OfType<Geometry>().Append(shape).ToArray()) };
            rows[rows.IndexOf(matches[0])] = first;
            foreach (var duplicate in matches.Skip(1)) rows.Remove(duplicate);
        }

        private static bool SameRoad(Place left, Place right)
        {
            if (!left.Road || left.RoadGeometry is not { } a || right.RoadGeometry is not { } b) return false;
            if (a.Dimension == Dimension.Curve && b.Dimension == Dimension.Curve) return a.IsWithinDistance(b, .0004);
            // Photon returns points for streets, so use the administrative area and local distance.
            return left.Province == right.Province && left.City == right.City &&
                a.IsWithinDistance(b, .006);
        }
    }
}
