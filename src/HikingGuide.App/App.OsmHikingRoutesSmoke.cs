using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using HikingGuide.App.ViewModels;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Projects;
using HikingGuide.Infrastructure.TrackFiles;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunOsmHikingRoutesSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        var diagnostics = new Dictionary<string, object>();
        var folder = Path.GetDirectoryName(output)!;
        try
        {
            var root = new ApplicationDataPaths().RootDirectory;
            var catalog = new PbfMapCatalog(Path.Combine(root, "pbf-map-catalog.json"), new GeoDeskTool(GeoDeskTool.DefaultPath));
            var index = HikingRouteIndex.ForDataDirectory(root);
            var library = index.Read(catalog.Read().Sources);
            if (Environment.GetEnvironmentVariable("HIKINGGUIDE_OSM_HIKING_REBUILT_TEST") == "1")
            {
                var rebuiltPanel = window.OsmHikingRoutes;
                var rebuiltTree = (TreeView)rebuiltPanel.FindName("Routes");
                var rebuiltQuery = (TextBox)rebuiltPanel.FindName("Query");
                window.ProjectPanel.SelectedIndex = 1;
                await WaitFor(() => rebuiltTree.Items.Count > 0, "新建索引没有出现在路线目录。", 15);
                checks["新建索引显示在路线目录"] = library.Length > 0 && rebuiltTree.Items.Count > 0;
                diagnostics["路线总数"] = library.Length;
                var named = library.FirstOrDefault(route => route.Id == 1281208) ?? library.First(route => route.Named);
                rebuiltQuery.Text = named.Name;
                await WaitFor(() => rebuiltTree.Items.Cast<OsmHikingRoutesPanel.RouteNode>().Any(row => row.Route?.Id == named.Id),
                    "新建索引无法通过名称搜索。", 15);
                checks["能查到新提取的命名路线"] = true;
                diagnostics["路线样例"] = named.Name;
                await T10ManualLayoutAsync(window);
                await CaptureT10ElementAsync(rebuiltPanel, Brushes.White, Path.Combine(folder, "全国GOL路线索引.png"));
                await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { Passed = true, Checks = checks, Diagnostics = diagnostics },
                    new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                window.ApproveAutomationClose();
                return true;
            }
            bool extra = Environment.GetEnvironmentVariable("HIKINGGUIDE_OSM_HIKING_EXTRA") == "1";
            if (extra && DemCatalog.Databases.FirstOrDefault() is { } dem)
                GlobalSettingsService.Current.Terrain3D = (GlobalSettingsService.Current.Terrain3D ?? new()) with { TerrainDemDatabaseId = dem.Id };
            var candidates = library.Where(row => row.Type == "hiking" && row.Named && !row.Incomplete && row.Length is > 500 and < 30000)
                .OrderByDescending(row => row.Regions.Count(path => path.City is not null))
                .ThenByDescending(row => row.Regions.Any(path => path.Province?.Name.Contains("广东") == true));
            var route = (extra ? candidates.FirstOrDefault(row => row.Id == 19351388) : null) ?? candidates.First();
            checks["完整麦理浩径已入库"] = library.Any(row => row.Id == 1281208 && row.Type == "hiking");
            checks["全国GOL只显示已挂载国家"] = library.SelectMany(row => row.Regions).All(path => path.Country?.Name == "中国");
            var data = index.LoadGeometry(route);
            diagnostics["route"] = new { route.Id, route.Name, route.Label, route.Regions, route.State,
                Length = route.Length, Parts = data.Parts.Select(part => new { part.Role, Segments = part.Segments.Length }) };
            diagnostics["library"] = new { Total = library.Length, Hiking = library.Count(row => row.Type == "hiking"),
                Foot = library.Count(row => row.Type == "foot"), WithCity = library.Count(row => row.Regions.Any(path => path.City is not null)) };
            await WaitFor(() => main.Map.IsReady, "WebView2 尚未初始化。", 35);
            var web = FavoritesPanel.Descendants<WebView2>(window).First(view => view.Source?.Host == "hikingguide.local");
            async Task<JsonElement> Script(string code) =>
                JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(code));
            Task<JsonElement> MapState() => Script("window.hikingGuideRasterTest.inspect()");
            Task<JsonElement> Preview() => Script("window.hikingGuideOsmRoutesTest.features()");

            window.Width = 1500;
            window.Height = 950;
            window.ProjectPanelColumn.Width = new GridLength(290);
            var panel = window.OsmHikingRoutes;
            var routes = (TreeView)panel.FindName("Routes");
            var label = (TextBlock)panel.FindName("Status");
            var query = (TextBox)panel.FindName("Query");
            var hiking = (ToggleButton)panel.FindName("HikingType");
            var foot = (ToggleButton)panel.FindName("FootType");
            await main.WaitForMapRefreshForAutomationAsync();
            await WaitFor(async () => (await MapState()).GetProperty("slots")[0].GetProperty("sourceId").ValueKind == JsonValueKind.String,
                "底图槽尚未初始化。", 20);
            var initial = await MapState();
            checks["默认项目标签"] = window.ProjectPanel.SelectedIndex == 0 && window.ProjectContents.IsVisible &&
                window.ProjectPanel.Items.OfType<TabItem>().Select(tab => tab.Header?.ToString()).SequenceEqual(["项目", "OSM徒步路线"]);
            window.ProjectPanel.SelectedIndex = 1;
            await WaitFor(() => routes.Items.Count > 0, "路线目录未显示。", 15);
            checks["无项目也可浏览"] = main.MapContextProject is null && panel.IsVisible;
            await T10ManualLayoutAsync(window);
            checks["搜索和路线类型同一行"] = ReferenceEquals((query.Parent as FrameworkElement)?.Parent,
                (hiking.Parent as FrameworkElement)?.Parent) && ReferenceEquals(hiking.Parent, foot.Parent);
            var country = routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>()
                .FirstOrDefault(item => item.Label.StartsWith("中国", StringComparison.Ordinal)) ?? (OsmHikingRoutesPanel.RouteNode)routes.Items[0];
            var countryRow = (TreeViewItem)routes.ItemContainerGenerator.ContainerFromItem(country);
            countryRow.IsExpanded = true;
            await T10ManualLayoutAsync(window);
            checks["地区目录按需展开"] = country.Children.Count > 0 &&
                country.Children.All(child => !string.IsNullOrEmpty(child.Label));
            var guangdong = country.Children.FirstOrDefault(item => item.Label.StartsWith("广东省（含港澳）", StringComparison.Ordinal));
            guangdong?.Load();
            checks["港澳归入广东省"] = guangdong?.Children.Any(item => item.Label.StartsWith("香港", StringComparison.Ordinal)) == true &&
                guangdong.Children.Any(item => item.Label.StartsWith("澳门", StringComparison.Ordinal));
            var crossProvince = country.Children.FirstOrDefault(item => item.Label.StartsWith("跨省路线（", StringComparison.Ordinal));
            crossProvince?.Load();
            checks["跨省目录列出实际路线"] = crossProvince?.Children.Any(item => item.Route?.Id == 19341463) == true;
            checks["省内跨市目录"] = country.Children.Any(province =>
            {
                province.Load();
                return province.Children.Any(item => item.Label.StartsWith("跨市路线（", StringComparison.Ordinal));
            });
            var expectedLocations = new Dictionary<long, string[]>
            {
                [10521725] = ["中国 / 四川省 / 跨市路线", "中国 / 西藏自治区 / 跨市路线"],
                [19428593] = ["中国 / 湖南省 / 永州市", "中国 / 湖南省 / 邵阳市"],
                [19428491] = ["中国 / 广西壮族自治区 / 跨市路线", "中国 / 湖南省 / 跨市路线"],
                [19428258] = ["中国 / 广西壮族自治区 / 桂林市"],
                [9990411] = ["中国 / 台湾省 / 跨市路线", "中国 / 台湾省 / 桃园市", "中国 / 台湾省 / 新北市",
                    "中国 / 台湾省 / 台北市", "中国 / 台湾省 / 基隆市"],
                [19341463] = ["中国 / 跨省路线", "中国 / 江西省 / 跨市路线", "中国 / 广东省（含港澳） / 跨市路线",
                    "中国 / 湖南省 / 跨市路线"]
            };
            var paths = expectedLocations.Keys.ToDictionary(id => id, _ => new List<string>());
            void ReadLocations(OsmHikingRoutesPanel.RouteNode node, string[] parents)
            {
                if (node.Route is { } route)
                {
                    if (paths.TryGetValue(route.Id, out var locations)) locations.Add(string.Join(" / ", parents));
                    return;
                }
                node.Load();
                int count = node.Label.LastIndexOf('（');
                string[] next = [.. parents, count < 0 ? node.Label : node.Label[..count]];
                foreach (var child in node.Children) ReadLocations(child, next);
            }
            foreach (var node in routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>()) ReadLocations(node, []);
            diagnostics["截图路线实际目录"] = paths;
            checks["截图路线目录与省市规则一致"] = expectedLocations.All(pair => paths[pair.Key].ToHashSet().SetEquals(pair.Value));
            await CaptureT10ElementAsync(panel, Brushes.White, Path.Combine(folder, "01-行政区路线目录.png"));

            foot.IsChecked = true;
            hiking.IsChecked = false;
            await WaitFor(() => label.Text.Contains($"当前 {library.Count(row => row.Type == "foot"):N0} 条"), "步行类型筛选未生效。", 8);
            checks["步行和徒步筛选"] = true;
            paths[19799028] = [];
            paths[16829160] = [];
            foreach (var node in routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>()) ReadLocations(node, []);
            checks["缺少市级归属按直辖市和其他省分别显示"] =
                paths[19799028].SequenceEqual(["中国 / 北京市"]) &&
                paths[16829160].SequenceEqual(["中国 / 福建省 / 市级地区待识别"]);
            hiking.IsChecked = true;
            foot.IsChecked = false;
            query.Text = "大横断";
            await WaitFor(() => routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>().Any(row => row.Route?.Id == 10521725),
                "未搜到大横断 S 线。", 10);
            var crossingMatch = routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>().Single(row => row.Route?.Id == 10521725);
            checks["搜索结果提示与目录树一致"] = expectedLocations[10521725].All(crossingMatch.ToolTip.Contains);
            query.Text = "麦理浩径";
            await WaitFor(() => routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>().Any(row => row.Route?.Id == 1281208),
                "简体关键词未找到麦理浩径。", 10);
            checks["简体关键词可搜索麦理浩径"] = true;
            if (Environment.GetEnvironmentVariable("HIKINGGUIDE_OSM_STITCH_TEST") == "1")
            {
                foreach (var (name, relation, mainCount, branchCount) in new[]
                {
                    ("广州刘香线", 19324348L, 1, 0), ("广州龙渔线", 19033339L, 3, 1),
                    ("广州凤凰山花", 19629325L, 1, 0), ("广东白卡莲银", 19121145L, 1, 1)
                })
                {
                    query.Text = name;
                    await WaitFor(() => routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>().Any(row => row.Route?.Id == relation),
                        $"真实路线索引缺少{name}。", 10);
                    await T10ManualLayoutAsync(window);
                    var item = routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>().Single(row => row.Route?.Id == relation);
                    ((TreeViewItem)routes.ItemContainerGenerator.ContainerFromItem(item)).IsSelected = true;
                    await WaitFor(async () =>
                    {
                        var features = await Preview();
                        int Count(bool isMain) => features.EnumerateArray()
                            .Where(feature => feature.GetProperty("properties").GetProperty("main").GetBoolean() == isMain)
                            .Sum(feature => feature.GetProperty("geometry").GetProperty("coordinates").GetArrayLength());
                        return main.DisplayedProperties.Any(row => row.Name == "路线名称" && row.Value == name) &&
                            main.DisplayedProperties.Any(row => row.Name == "连续路段" && row.Value == (mainCount + branchCount).ToString()) &&
                            Count(true) == mainCount && Count(false) == branchCount;
                    }, $"{name}的属性或地图预览段数与预期不符。", 12);
                    checks[$"{name}地图预览包含 {mainCount} 段主线和 {branchCount} 段支线"] = true;
                    if (relation != 19121145) continue;
                    var fork = index.LoadGeometry(item.Route!);
                    var dialog = new OsmHikingRouteExportOptions(item.Route!, fork, false) { Owner = window };
                    dialog.Show();
                    await T10ManualLayoutAsync(dialog);
                    var choices = FavoritesPanel.Descendants<CheckBox>(dialog).Where(box => box.Tag is string).ToArray();
                    checks["广东白卡莲银导出弹窗可分别选择主线和支线"] =
                        choices.Select(box => (string)box.Tag).ToHashSet().SetEquals(["", "spur"]) &&
                        choices.All(box => box.IsChecked == true);
                    await CaptureT10ClientAsync(dialog, Path.Combine(folder, "白卡莲银主线和支线.png"));
                    dialog.Close();
                }
            }
            query.Text = route.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await WaitFor(() => routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>().Any(row => row.Route?.Id == route.Id), "关系 ID 搜索无结果。", 10);
            await T10ManualLayoutAsync(window);
            var match = routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>().Single(row => row.Route?.Id == route.Id);
            ((TreeViewItem)routes.ItemContainerGenerator.ContainerFromItem(match)).IsSelected = true;
            await WaitFor(async () => (await Preview()).GetArrayLength() == data.Parts.Length, "WebView2 未绘制路线预览。", 12);
            await Task.Delay(600);
            var preview = await MapState();
            checks["真实WebView2定位并绘制整条路线"] = (await Preview()).GetArrayLength() > 0 &&
                (await Script("window.hikingGuideOsmRoutesTest.rendered()")).GetInt32() > 0 &&
                preview.GetProperty("zoom").GetDouble() > 7 && preview.GetProperty("tracks").GetInt32() == 0;
            checks["三个地图槽位保留"] = initial.GetProperty("slots").EnumerateArray().Select(value => value.GetProperty("sourceId").GetRawText())
                .SequenceEqual(preview.GetProperty("slots").EnumerateArray().Select(value => value.GetProperty("sourceId").GetRawText()));
            checks["路线在属性面板显示基础数据"] = ReferenceEquals(window.PropertiesPanel.SelectedItem, window.ObjectPropertiesTab) &&
                main.DisplayedProperties.Any(row => row.Name == "路线名称" && row.Value == route.Name) &&
                main.DisplayedProperties.Any(row => row.Name == "主线里程") &&
                main.DisplayedProperties.All(row => !row.Name.Contains("编号") && !row.Name.Contains("GPS"));
            await T10ManualLayoutAsync(window);
            await CaptureT10ClientAsync(window, Path.Combine(folder, "02-路线地图预览.png"));
            var menu = routes.ContextMenu;
            menu.PlacementTarget = routes;
            menu.IsOpen = true;
            await Task.Delay(200);
            var add = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "加入当前项目"));
            checks["路线右键菜单"] = menu.IsOpen && menu.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).SequenceEqual(
                ["搜索沿途地物", "加入当前项目", "导出GPX…", "导出GPX及沿途标注…", "复制路线名称", "重新读取路线"]);
            await CaptureT10ElementAsync(menu, Brushes.White, Path.Combine(folder, "03-路线右键菜单.png"));
            if (extra)
            {
                await ExtraChecksAsync();
            }
            menu.IsOpen = false;
            window.ShowProjectTree();
            await WaitFor(async () => (await Preview()).GetArrayLength() == 0, "切换面板后未移除预览。", 8);
            checks["切回项目清理临时预览和路线属性"] = !main.IsShowingOsmRouteProperties;

            var projectPath = Path.Combine(folder, "验收.hikeproj");
            await new ProjectFileService().SaveAsync(new HikingProject { Name = "OSM 路线验收" }, projectPath, true);
            await main.OpenForAutomationAsync(projectPath);
            var project = main.MapContextProject!;
            window.ProjectPanel.SelectedIndex = 1;
            await WaitFor(() => routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>().Any(row => row.Route?.Id == route.Id), "切换后无法恢复路线列表。", 10);
            await T10ManualLayoutAsync(window);
            match = routes.Items.Cast<OsmHikingRoutesPanel.RouteNode>().Single(row => row.Route?.Id == route.Id);
            var routeRow = (TreeViewItem)routes.ItemContainerGenerator.ContainerFromItem(match);
            routeRow.IsSelected = false;
            routeRow.IsSelected = true;
            await WaitFor(async () => (await Preview()).GetArrayLength() > 0, "再次选择未显示预览。", 10);
            menu.IsOpen = true;
            await Task.Delay(100);
            add.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            try
            {
                await WaitFor(() => project.Tracks.Count == data.Parts.Length && window.ProjectPanel.SelectedIndex == 0, "路线未加入项目。", 10);
            }
            finally
            {
                diagnostics["add"] = new { project.Tracks.Count, Mode = window.ProjectPanel.SelectedIndex, main.IsBusy,
                    Status = ((TextBlock)panel.FindName("ActionStatus")).Text, Selected = routes.SelectedItem?.ToString() };
            }
            checks["加入项目与独立普通轨迹"] = ReferenceEquals(project, main.MapContextProject) &&
                project.Tracks.All(track => track.Metadata["osm:relation"] == route.Id.ToString() &&
                    track.Segments.SelectMany(segment => segment.Points).All(point => point.Timestamp is null));
            await new ProjectFileService().SaveAsync(project, projectPath, true);
            var reopened = await new ProjectFileService().LoadAsync(projectPath);
            checks["项目保存并重新读取"] = reopened.Tracks.Count == data.Parts.Length &&
                reopened.Tracks.Select(track => track.GetPointCount()).SequenceEqual(project.Tracks.Select(track => track.GetPointCount()));

            async Task ExtraChecksAsync()
            {
                var mapFile = new UnifiedMaps(root).Read().Files.Values
                    .FirstOrDefault(file => file.Format == UnifiedMapFormat.Map && file.Available);
                if (mapFile is not null)
                {
                    menu.IsOpen = false;
                    var settings = GlobalSettingsService.Current;
                    settings.MapLayerStack = (settings.MapLayerStack ?? new()) with { BaseSourceId = mapFile.Id };
                    await main.Map.ApplyGlobalMapLayersAsync(true);
                    try
                    {
                        await WaitFor(async () => (await Script("window.hikingGuideMountedTest.inspect().rendered + window.hikingGuideGeoDeskTest.inspect().rendered")).GetInt32() > 0,
                            "MAP 底图尚未显示。", 22);
                        checks["实际MAP底图叠加路线"] = (await Script("window.hikingGuideOsmRoutesTest.rendered()")).GetInt32() > 0;
                        await CaptureT10ClientAsync(window, Path.Combine(folder, "04-MAP底图与路线.png"));
                    }
                    catch (TimeoutException error) { diagnostics["MAP"] = error.Message; }
                }
                if (DemCatalog.Databases.Count > 0)
                {
                    await WaitFor(() => main.DisplayedProperties.Any(row => row.Name is "高程来源" or "DEM 高程"),
                        "DEM 路线分析未完成。", 35);
                    diagnostics["DEM"] = main.DisplayedProperties.Where(row => row.Name is "高程来源" or "DEM 高程" or "累计爬升").ToArray();
                    checks["属性面板自动显示DEM统计"] = main.DisplayedProperties.Any(row => row.Name == "高程来源" && row.Value.Contains("DEM")) &&
                        main.DisplayedProperties.Any(row => row.Name == "累计爬升" && row.Value.EndsWith(" m", StringComparison.Ordinal));
                    if (checks["属性面板自动显示DEM统计"])
                    {
                        var withDem = data.ToExportTracks(route.Name, "真实 GOL", route.Id, [""]);
                        await (Task)T10ManualInvoke(panel, "FillDemAsync", withDem, CancellationToken.None)!;
                        var demFile = Path.Combine(folder, "05-路线及DEM高程.gpx");
                        await new GpxTrackExporter().ExportAsync(new TrackExportRequest { DocumentName = route.Name, Tracks = withDem }, demFile, overwrite: true);
                        var imported = await new GpxTrackImporter().ImportAsync(demFile);
                        var elevations = imported.Tracks.SelectMany(track => track.Segments).SelectMany(segment => segment.Points)
                            .Select(point => point.SourceElevation).OfType<double>().ToArray();
                        checks["真实DEM写入GPX并回读"] = elevations.Length > 0;
                        diagnostics["DEM样例"] = new { Sampled = elevations.Length, Min = elevations.DefaultIfEmpty().Min(), Max = elevations.DefaultIfEmpty().Max() };
                    }
                }
                var along = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "搜索沿途地物"));
                along.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var searchPanel = window.PlaceSearch;
                var searchStatus = (TextBlock)searchPanel.FindName("Status");
                await WaitFor(() => searchStatus.Text.StartsWith("找到 ", StringComparison.Ordinal), "共用搜索面板未返回地物。", 25);
                checks["路线沿途搜索复用现有面板"] = main.MapContextProject is null;
                diagnostics["沿途搜索"] = searchStatus.Text;
            }
        }
        catch (Exception error) { diagnostics["error"] = error.ToString(); }
        window.ApproveAutomationClose();
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { checks, diagnostics },
            new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return !diagnostics.ContainsKey("error") && checks.Values.All(passed => passed);
    }
}
