using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.App.ViewModels;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Elevation;
using HikingGuide.Infrastructure.Maps;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunGeoDeskG2SmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        var samples = new List<object>();
        string? error = null;
        var folder = Path.GetDirectoryName(output)!;
        var clock = Stopwatch.StartNew();
        async Task Wait(Func<Task<bool>> check, string reason, int timeout = 90000)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeout)
            {
                if (await check()) return;
                await Task.Delay(120);
            }
            throw new TimeoutException(reason);
        }

        try
        {
            await Wait(() => Task.FromResult(main.Map.IsReady), "WebView2 地图初始化超时");
            var web = FavoritesPanel.Descendants<WebView2>(window).First(w => w.Source?.Host == "hikingguide.local");
            async Task<JsonElement> JS(string expression) =>
                JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(expression));
            Task<JsonElement> State() => JS("window.hikingGuideGeoDeskTest.inspect()");
            async Task Capture(string name)
            {
                using var stream = File.Create(Path.Combine(folder, name + ".png"));
                await web.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, stream);
            }
            async Task Go(string name, string position, int z, string layer, int minCount)
            {
                clock.Restart();
                await JS($"window.hikingGuideGeoDeskTest.camera([{position}],{z});true");
                await Wait(async () => (await State()).GetProperty("counts").TryGetProperty(layer, out var value) &&
                    value.GetInt32() >= minCount, name + " 的真实矢量内容未显示");
                var firstVisibleMilliseconds = clock.ElapsedMilliseconds;
                await Task.Delay(1800);
                samples.Add(new { Name = name, FirstVisibleMilliseconds = firstVisibleMilliseconds,
                    State = await State(), Metrics = GeoDeskTiles?.Metrics });
                await Capture(name);
                checks[name + "可绘制"] = true;
            }

            var settings = GlobalSettingsService.Current;
            var catalog = new PbfMapCatalog(Path.Combine(new ApplicationDataPaths().RootDirectory, "pbf-map-catalog.json"),
                new GeoDeskTool(GeoDeskTool.DefaultPath));
            var configs = catalog.Read().Configurations;
            var manager = new MapSourceManagerWindow(GlobalSettingsService, MapSourceTestService, MapSourceTemplateService) { Owner = window };
            manager.Show();
            var tabs = T10ManualField<TabControl>(manager, "LibraryTabs");
            tabs.SelectedIndex = 4;
            await T10ManualLayoutAsync(manager);
            var panel = T10ManualField<PbfMapPanel>(manager, "PbfPanel");
            var selector = T10ManualField<ComboBox>(panel, "Configurations");
            var register = FavoritesPanel.Descendants<Button>(panel).Single(b => b.Content?.ToString() == "注册为矢量图源");
            foreach (var label in new[] { "广东广西海南", "台北四区（全部）", "海南" })
            {
                var id = configs.Single(c => c.Name == label).Id;
                selector.SelectedItem = selector.Items.OfType<HikingGuide.Application.Maps.VectorMapConfiguration>().Single(c => c.Id == id);
                register.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Wait(() => Task.FromResult(!panel.IsBusy && settings.MapSources.Any(s => s.GeoDeskConfigurationId == id)), "未完成 GOL 地图注册", 10000);
            }
            checks["通过实际 PBF 面板完成注册"] = true;
            await CaptureT10ClientAsync(manager, Path.Combine(folder, "01-PBF地图管理.png"));
            manager.Close();

            MapSourceDefinition Source(string name) => settings.MapSources.Single(s => s.Name == name + "（GOL）");
            var south = Source("广东广西海南");
            var taipei = Source("台北四区（全部）");
            var hainan = Source("海南");
            var vectorSources = new[] { south, taipei, hainan };
            var raster = settings.MapSources.First(s => s.GeoDeskConfigurationId is null);
            settings.OfflineTerrain = new() { ContoursVisible = false, HillshadeVisible = false };
            settings.OsmRoads.Enabled = false;
            settings.Terrain3D = new() { Enabled = false };
            var mapView = FavoritesPanel.Descendants<MapView>(window).First();
            var layerBox = T10ManualField<ComboBox>(mapView, "MapLayerBox");
            var sourceBox = T10ManualField<ComboBox>(mapView, "BaseMapSourceBox");
            checks["顶部底图具备已登记 GOL"] = vectorSources.All(s =>
                sourceBox.Items.OfType<MapSourceDefinition>().Any(item => item.Id == s.Id));
            await JS("window.hikingGuideGeoDeskTest.camera([113.275,23.102],15.6);true");
            sourceBox.SelectedValue = south.Id;
            await Wait(() => Task.FromResult(settings.MapLayerStack?.BaseSourceId == south.Id), "工具栏底图未更新", 10000);
            await main.Map.ApplyGlobalMapLayersAsync();
            await Go("02-广州建筑道路", "113.275,23.102", 15, "geodesk-base-buildings", 10);
            checks["普通地图点选矢量地物不弹出属性窗口"] = (await JS("window.hikingGuideGeoDeskTest.click()"))
                is { ValueKind:JsonValueKind.Object } clicked && clicked.GetProperty("hit").GetBoolean() &&
                !clicked.GetProperty("popupOpened").GetBoolean();
            await Go("03-粤桂交界", "111.434326171875,23.47332387777117", 14, "geodesk-base-roads", 1);
            for (var i = 0; i < 8; i++)
            {
                await JS(i % 2 == 0
                    ? "window.hikingGuideGeoDeskTest.camera([113.275,23.102],17);true"
                    : "window.hikingGuideGeoDeskTest.camera([111.434326171875,23.47332387777117],13);true");
                await Task.Delay(145);
            }
            await JS("window.hikingGuideGeoDeskTest.camera([113.275,23.102],15);true");
            await Wait(async () => (await State()).GetProperty("counts").GetProperty("geodesk-base-buildings").GetInt32() >= 10,
                "快速平移和缩放后未恢复当前视口的建筑");
            checks["快速平移缩放并回访广州后恢复绘制"] = true;

            settings.MapLayerStack = settings.MapLayerStack! with { BaseSourceId = taipei.Id,
                Overlay1SourceId = hainan.Id, Overlay1Visible = true, Overlay1Opacity = .62,
                Overlay2SourceId = south.Id, Overlay2Visible = true, Overlay2Opacity = .55 };
            GlobalSettingsService.NotifyMapSettingsChanged();
            await main.Map.ApplyGlobalMapLayersAsync();
            await Go("04-台北山峰与水系", "121.52931,25.08427", 15, "geodesk-base-pois", 1);
            var slots = (await State()).GetProperty("sources");
            checks["底图和两个叠加层皆为实际 vector source"] =
                new[] { "base", "overlay1", "overlay2" }.All(name => slots.GetProperty(name).GetString() == "vector");
            await Go("05-海南叠加层", "110.33,20.025", 14, "geodesk-overlay1-roads", 1);
            layerBox.SelectedIndex = 1;
            sourceBox.SelectedValue = Guid.Empty;
            await Wait(async () => (await State()).GetProperty("sources").GetProperty("overlay1").ValueKind == JsonValueKind.Null,
                "关闭 GOL 叠加层失败", 15000);
            checks["留空可关闭矢量叠加层"] = true;

            var dem = DemCatalog.Databases.First(d => d.Status == DemDatabaseStatus.Ready &&
                d.Name.Contains("Fathom", StringComparison.OrdinalIgnoreCase));
            settings.MapLayerStack = settings.MapLayerStack! with { BaseSourceId = south.Id, Overlay2SourceId = null, Overlay2Visible = false };
            settings.Terrain3D = new() { TerrainDemDatabaseId = dem.Id, Enabled = false };
            settings.OfflineTerrain = new() { DemDatabaseId = dem.Id, ContoursVisible = true,
                HillshadeVisible = true, ContourOpacity = .85, HighContourIntervalMeters = 10 };
            GlobalSettingsService.NotifyMapSettingsChanged();
            await main.Map.ApplyGlobalMapLayersAsync();
            await Go("06-船底顶2D等高线", "113.327,24.42", 16, "geodesk-base-roads", 1);
            async Task<bool> GpuReady()
            {
                var gpu = await JS("window.hikingGuideGpuTest.inspect()");
                return gpu.TryGetProperty("tiles", out var tiles) && tiles.GetInt32() > 0;
            }
            await Wait(GpuReady, "真实 GPU DEM 采样未就绪");
            await Task.Delay(600);
            await Capture("06-船底顶2D等高线");
            async Task<bool> LayerOrder()
            {
                var order = (await State()).GetProperty("order").EnumerateArray().Select(item => item.GetString()).ToList();
                int gpu = order.IndexOf("dem-gpu-contours"), roads = order.IndexOf("geodesk-base-roads");
                return gpu >= 0 && roads > gpu && order.IndexOf("geodesk-base-waterways") > gpu &&
                    order.IndexOf("geodesk-base-water") < gpu && order.IndexOf("geodesk-base-landcover") < gpu &&
                    order.IndexOf("geodesk-base-pois") > gpu && order.IndexOf("tracks-normal") > roads;
            }
            checks["2D实际GPU瓦片和语义层顺序"] = await LayerOrder();
            settings.Terrain3D = settings.Terrain3D with { Enabled = true };
            GlobalSettingsService.NotifyMapSettingsChanged();
            await main.Map.ApplyGlobalMapLayersAsync();
            await JS("window.hikingGuideGeoDeskTest.camera([113.327,24.42],16,52,123);true");
            await Wait(async () => (await JS("window.hikingGuide3DTest.inspect().effective")).ValueKind == JsonValueKind.True &&
                await GpuReady() && (await State()).GetProperty("rendered").GetInt32() > 0, "真实 3D、GPU 等高线与 GOL 同时显示超时");
            await Task.Delay(800);
            checks["3D真实地形GPU瓦片及矢量绘制"] = (await State()).GetProperty("terrain").GetBoolean() && await LayerOrder();
            await Capture("07-船底顶3D地形等高线");
            samples.Add(new { Name = "船底顶3D", State = await State(), Gpu = await JS("window.hikingGuideGpuTest.inspect()"), Metrics = GeoDeskTiles?.Metrics });

            settings.Terrain3D = settings.Terrain3D with { Enabled = false };
            settings.MapLayerStack = settings.MapLayerStack! with { BaseSourceId = raster.Id };
            GlobalSettingsService.NotifyMapSettingsChanged();
            await main.Map.ApplyGlobalMapLayersAsync();
            await Wait(async () => (await State()).GetProperty("sources").GetProperty("base").ValueKind == JsonValueKind.Null, "栅格切回失败");
            var rasterState = await JS("window.hikingGuideRasterTest.inspect()");
            checks["切回原栅格底图保留原地图引擎"] = rasterState.GetProperty("layers").EnumerateArray()
                .Any(l => l.GetProperty("id").GetString() == "raster-base-layer");
        }
        catch (Exception failure) { error = failure.ToString(); }
        using var app = Process.GetCurrentProcess();
        var passed = error is null && checks.Values.All(check => check);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
        {
            Passed = passed, Checks = checks, Error = error, Samples = samples,
            WpfPeakWorkingSetBytes = app.PeakWorkingSet64, WpfHandleCount = app.HandleCount
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return passed;
    }
}
