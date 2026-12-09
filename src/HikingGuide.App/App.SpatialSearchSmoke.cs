using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HikingGuide.App.ViewModels;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Projects;
using HikingGuide.Infrastructure.TrackFiles;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunSpatialSearchSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        var diagnostics = new Dictionary<string, object>();
        var folder = Path.GetDirectoryName(output)!;
        try
        {
            var gpx = Environment.GetEnvironmentVariable("HIKINGGUIDE_SPATIAL_TEST_GPX")
                ?? throw new ArgumentException("Provide the actual GPX fixture path.");
            var imported = await new GpxTrackImporter().ImportAsync(gpx);
            var track = imported.Tracks.First();
            var start = track.Segments.First(segment => segment.Points.Count > 1).Points[0].Coordinate;
            var segments = track.Segments.Select(segment => (IReadOnlyList<Core.Geometry.GeoCoordinate>)segment.Points
                .Select(point => point.Coordinate).ToArray()).ToArray();
            diagnostics["gpx"] = new { gpx, track.Name, Segments = segments.Select(segment => segment.Count), Start = start };
            var project = new HikingProject { Name = "GOL 空间搜索验收" };
            track.RecalculateDistances();
            project.AddTrack(track);
            project.Settings.Map.Center = start;
            project.Settings.Map.Zoom = 13;
            string projectPath = Path.Combine(folder, "空间搜索验收.hikeproj");
            await new ProjectFileService().SaveAsync(project, projectPath, true);
            await main.OpenForAutomationAsync(projectPath);
            track = main.MapContextProject!.Tracks.Single();
            checks["GPX导入和项目恢复"] = track.Segments.Select(segment => segment.Points.Count).SequenceEqual(segments.Select(segment => segment.Count));
            var catalog = new PbfMapCatalog(Path.Combine(new ApplicationDataPaths().RootDirectory, "pbf-map-catalog.json"),
                new GeoDeskTool(GeoDeskTool.DefaultPath));
            var source = catalog.Read().Sources.First(item => File.Exists(item.DatabasePath));
            diagnostics["source"] = source.DatabasePath ?? "";
            var categories = GolSpatialSearch.Categories.Where(category => category.SelectedByDefault).ToArray();
            async Task<SpatialSearchResult> Run(string key, SpatialSearchExtent extent, SpatialSearchCategory[] selected)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var clock = Stopwatch.StartNew();
                double? first = null;
                var result = await GolSpatialSearch.SearchAsync(GeoDeskQueryWorker.DefaultExecutable, [source], extent, selected,
                    hits => { if (hits.Length > 0) first ??= clock.Elapsed.TotalMilliseconds; return Task.CompletedTask; }, timeout.Token);
                diagnostics[key] = new { Ms = clock.Elapsed.TotalMilliseconds, FirstMs = first, result.Queries,
                    result.Candidates, Count = result.Hits.Length, result.Partial, result.Note,
                    Examples = result.Hits.OrderBy(hit => hit.Match.AlongMeters ?? hit.Match.DistanceMeters).Take(6)
                        .Select(hit => new { hit.FeatureId, hit.Name, hit.Category, hit.Match.AlongMeters, hit.Match.DistanceMeters }) };
                return result;
            }

            var along = await Run("沿途200m", SpatialSearchExtent.Along(segments, 200), categories);
            checks["真实沿途结果"] = along.Hits.Length > 0 && !along.Partial && along.Hits.All(hit =>
                hit.Match.AlongMeters is >= 0 && hit.Match.DistanceMeters <= 200)
                && along.Hits.Select(hit => hit.FeatureId).Where(id => id.Length > 0).Distinct().Count()
                    == along.Hits.Count(hit => hit.FeatureId.Length > 0);
            foreach (int meters in new[] { 100, 500, 1000, 5000 })
            {
                var nearby = await Run($"周边{meters}m", SpatialSearchExtent.Around(start, meters), categories);
                checks[$"真实周边{meters}m"] = !nearby.Partial && nearby.Hits.All(hit =>
                    hit.Match.AlongMeters is null && hit.Match.DistanceMeters <= meters);
            }
            var filtered = await Run("周边只选水源", SpatialSearchExtent.Around(start, 5000), [categories[0]]);
            checks["类别过滤"] = filtered.Hits.Length > 0 && filtered.Hits.All(hit => hit.Category == categories[0].Name);
            var empty = await Run("周边无结果", SpatialSearchExtent.Around(new(22, 118), 100), categories);
            checks["真实无结果"] = empty.Hits.Length == 0 && !empty.Partial && empty.Queries > 0;

            var panel = window.PlaceSearch;
            var results = (ListBox)panel.FindName("Results");
            var modes = (ComboBox)panel.FindName("SearchKind");
            var search = (Button)panel.FindName("SearchButton");
            var status = (TextBlock)panel.FindName("Status");
            Task WaitSearch() => WaitFor(() => Equals(search.Content, "搜索"), "搜索未结束", 45);
            void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            async Task Capture(string name) => await CaptureT10ElementAsync(panel, Brushes.White, Path.Combine(folder, name));

            await window.ShowTrackSearchAsync(track);
            window.PropertiesPanelColumn.Width = new GridLength(340);
            await T10ManualLayoutAsync(window);
            var renderedMetrics = FavoritesPanel.Descendants<TextBlock>(results).Select(block => block.Text).ToArray();
            checks["现有WPF搜索面板显示两个距离"] = modes.SelectedIndex == 1 && results.Items.Count == along.Hits.Length
                && renderedMetrics.Any(value => value.StartsWith("沿轨迹 ") && value.EndsWith(" km"))
                && renderedMetrics.Any(value => value.StartsWith("距轨迹 ") && value.EndsWith(" m"));
            await Capture("GPX沿途及两个距离.png");
            diagnostics["WPF沿途状态"] = status.Text;

            var trackLabel = FavoritesPanel.Descendants<TextBlock>(window.ProjectTree)
                .FirstOrDefault(item => item.ContextMenu is not null && item.DataContext is NavigationNode node
                    && ReferenceEquals(node.Model, track));
            if (trackLabel?.ContextMenu is { } trackMenu)
            {
                trackMenu.PlacementTarget = trackLabel;
                trackMenu.IsOpen = true;
                await Task.Delay(150);
                var trackEntry = trackMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "搜索沿途地物"));
                Click(trackEntry);
                trackMenu.IsOpen = false;
                await WaitSearch();
                checks["项目轨迹右键入口"] = ReferenceEquals(trackEntry.Tag, track) && results.Items.Count > 0;
            }
            else checks["项目轨迹右键入口"] = false;

            modes.SelectedIndex = 0;
            await T10ManualLayoutAsync(window);
            await Capture("现有搜索面板.png");

            bool ready = main.Map.IsReady;
            diagnostics["WebView2Ready"] = ready;
            if (ready)
            {
                var web = FavoritesPanel.Descendants<WebView2>(window).First(view => view.Source?.Host == "hikingguide.local");
                async Task<JsonElement> Script(string code) =>
                    JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(code));
                Task Input(string type, double x, double y, string button, int buttons) =>
                    web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        JsonSerializer.Serialize(new { type, x, y, button, buttons, clickCount = 1 }));
                await Script(FormattableString.Invariant(
                    $"window.hikingGuideGeoDeskTest.camera([{start.Longitude},{start.Latitude}], 15); true"));
                await Task.Delay(300);
                var position = await Script("[document.querySelector('#map').clientWidth/2+40,document.querySelector('#map').clientHeight/2-25]");
                double x = position[0].GetDouble(), y = position[1].GetDouble();
                await Input("mousePressed", x, y, "right", 2);
                await Input("mouseReleased", x, y, "right", 0);
                await Task.Delay(350);
                var menu = T10ManualOpenContextMenu();
                var entry = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "探索周边地物"));
                await CaptureT10ElementAsync(menu, Brushes.White, Path.Combine(folder, "地图右键探索周边.png"));
                Click(entry);
                menu.IsOpen = false;
                await WaitSearch();
                checks["WebView2地图右键和周边中心"] = modes.SelectedIndex == 2 &&
                    menu.Items.OfType<MenuItem>().Any(item => item.Header?.ToString() is { } header &&
                        header.Contains(((TextBlock)panel.FindName("CenterText")).Text.Replace("中心 ", "")));
                diagnostics["WPF周边状态"] = status.Text;
                await T10ManualLayoutAsync(window);
                await Capture("周边探索结果.png");
                var choices = FavoritesPanel.Descendants<Button>(results).ToArray();
                if (choices.Length > 0)
                {
                    choices[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitFor(async () => (await Script("!!document.querySelector('.place-search-highlight')")).ValueKind == JsonValueKind.True, "未显示结果高亮", 8);
                    checks["WebView2点击结果定位并高亮"] = ((Expander)panel.FindName("SpatialDetails")).IsExpanded;
                    search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitSearch();
                    checks["搜索取消"] = status.Text.Contains("已取消");
                    checks["WebView2新搜索清理高亮"] = (await Script("!!document.querySelector('.place-search-highlight')")).ValueKind == JsonValueKind.False;
                }
            }
            else
            {
                await window.ShowNearbySearchAsync(start);
                var center = ((TextBlock)panel.FindName("CenterText")).Text;
                checks["WPF周边中心及结果"] = modes.SelectedIndex == 2 && results.Items.Count > 0 && center.StartsWith("中心 ");
                diagnostics["WPF周边状态"] = status.Text;
                await T10ManualLayoutAsync(window);
                await Capture("周边探索结果.png");
                search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitSearch();
                checks["搜索取消"] = status.Text.Contains("已取消");
            }

            modes.SelectedIndex = 0;
            ((ComboBox)panel.FindName("SearchMode")).SelectedIndex = 1;
            ((TextBox)panel.FindName("Query")).Text = "大石头营地";
            search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitSearch();
            checks["原GOL关键词搜索"] = results.Items.Count > 0;
            diagnostics["关键词状态"] = status.Text;
        }
        catch (Exception error) { diagnostics["error"] = error.ToString(); }
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { checks, diagnostics }, new JsonSerializerOptions
        { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return !diagnostics.ContainsKey("error") && checks.Values.All(value => value);
    }

    private static async Task WaitFor(Func<bool> ready, string message, int seconds) =>
        await WaitFor(() => Task.FromResult(ready()), message, seconds);

    private static async Task WaitFor(Func<Task<bool>> ready, string message, int seconds)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            if (await ready()) return;
            await Task.Delay(100);
        }
        throw new TimeoutException(message);
    }
}
