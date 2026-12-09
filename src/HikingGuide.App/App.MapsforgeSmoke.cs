using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.App.ViewModels;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.Mapsforge;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunNativeContourSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        var counts = new Dictionary<string, int>();
        string? error = null;
        MapSourceManagerWindow? manager = null;
        try
        {
            for (int i = 0; i < 200 && !main.Map.IsReady; i++) await Task.Delay(100);
            if (!main.Map.IsReady) throw new TimeoutException("地图尚未就绪。");
            const string option = "elmt-contour-c";
            var file = new MapsforgeCatalog(new ApplicationDataPaths().RootDirectory).Read().Files
                .Single(item => item.Name == "广东省(含香港和澳门)-20260522.osm");
            var binding = VectorThemes.GetExplicitBinding(file.Id)!;
            var theme = VectorThemes.Themes.Single(item => item.Id == binding.ThemeId);
            checks["广东 MAP 自带等高线且绑定花间主题"] = file.Header.DictionaryKeys.Contains("contour_ext") &&
                theme.Name == "花间主题" && theme.Select(binding.Mode, binding.Options).Options.Any(item => item.Id == option);

            var settings = GlobalSettingsService.Current;
            settings.MapLayerStack = new() { BaseSourceId = file.Id };
            settings.OfflineTerrain = new();
            settings.Terrain3D = new();
            settings.OsmRoads.Enabled = false;
            await main.Map.ApplyGlobalMapLayersAsync(true);
            var web = FavoritesPanel.Descendants<WebView2>(window).First(view => view.Source?.Host == "hikingguide.local");

            manager = new MapSourceManagerWindow(GlobalSettingsService, MapSourceTestService, MapSourceTemplateService) { Owner = window };
            manager.ShowCombinationThemes(file.Id);
            manager.Show();
            await T10ManualLayoutAsync(manager);
            void Toggle(bool enabled)
            {
                var checkbox = FavoritesPanel.Descendants<CheckBox>(manager.ThemePanel)
                    .Single(box => Equals(box.ToolTip, option));
                checkbox.IsChecked = enabled;
                checkbox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            }

            async Task<int> CountAsync()
            {
                var state = JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(
                    "window.hikingGuideThemeTest.inspect().bySource"));
                return state.TryGetProperty("contours", out var count) ? count.GetInt32() : 0;
            }
            async Task<int> WaitForContours(bool shown)
            {
                for (int i = 0; i < 120; i++)
                {
                    int count = await CountAsync();
                    if ((count > 0) == shown) return count;
                    await Task.Delay(150);
                }
                return await CountAsync();
            }

            Toggle(true);
            await main.Map.ApplyGlobalMapLayersAsync();
            foreach (int zoom in new[] { 14, 16 })
            {
                await web.CoreWebView2.ExecuteScriptAsync(
                    $"window.hikingGuideGeoDeskTest.camera([113.393,23.23],{zoom});true");
                int count = await WaitForContours(true);
                counts["广州 Z" + zoom] = count;
                checks[$"Z{zoom} 显示实际 MAP 自带等高线"] = count > 0;
            }
            var drawing = ResolveVectorTheme(file.Id)!.Layers.Where(layer => layer.SourceLayer == "contours").ToArray();
            checks["保留各级线型和 ele 高程标注"] = drawing.Count(layer => layer.Type == "line") > 3 &&
                drawing.Any(layer => layer.Type == "symbol" &&
                    JsonSerializer.Serialize(layer.Layout["text-field"]).Contains("\"ele\""));
            Toggle(false);
            await main.Map.ApplyGlobalMapLayersAsync();
            checks["关闭花间等高线后无回退线条"] = await WaitForContours(false) == 0 &&
                !ResolveVectorTheme(file.Id)!.Layers.Any(layer => layer.SourceLayer == "contours") &&
                !(await web.CoreWebView2.ExecuteScriptAsync("window.hikingGuideGeoDeskTest.inspect().order"))
                    .Contains("geodesk-base-map-contours", StringComparison.Ordinal);

            var folder = Path.GetDirectoryName(output)!;
            var copy = VectorThemes.CreateIndependentCopy(theme, null, "等高线导出验收");
            var package = VectorThemes.PersonalResources(copy.Source);
            var zip = Path.Combine(folder, "native-contour.zip");
            var xml = Path.Combine(folder, "native-contour.xml");
            copy.ExportZip(zip, package);
            copy.ExportStandaloneXml(xml, package);
            foreach (string path in new[] { zip, xml })
            {
                var imported = VectorThemes.Import(path, "等高线往返验收").Single();
                var on = VectorThemes.Inspect(imported, binding.Mode, new Dictionary<string, bool> { [option] = true });
                var off = VectorThemes.Inspect(imported, binding.Mode, new Dictionary<string, bool> { [option] = false });
                string Styles(IEnumerable<HikingGuide.Infrastructure.Maps.Themes.ThemePaintLayer> layers) =>
                    JsonSerializer.Serialize(layers.Where(layer => layer.SourceLayer == "contours")
                        .Select(layer => new { layer.Type, layer.MinZoom, layer.MaxZoom, layer.Filter, layer.Paint, layer.Layout }));
                checks[$"{Path.GetExtension(path)} 导出重导入保持线型和开关"] =
                    Styles(on.Layers) == Styles(drawing) && off.Layers.All(layer => layer.SourceLayer != "contours");
            }

            Toggle(true);
            await main.Map.ApplyGlobalMapLayersAsync();
            checks["再次勾选恢复等高线"] = await WaitForContours(true) > 0;
            var simpleXml = Path.Combine(folder, "contour-elevation.xml");
            File.WriteAllText(simpleXml, """
                <rendertheme version="5">
                  <rule e="way" k="contour" v="elevation"><line stroke="#8e8072" stroke-width="1"/></rule>
                </rendertheme>
                """);
            var simpleTheme = VectorThemes.Import(simpleXml).Single();
            var compiled = VectorThemes.Inspect(simpleTheme, simpleTheme.DefaultMode);
            using var contour = JsonDocument.Parse("""
                {"id":"w1","geometry":{"type":"LineString","coordinates":[[113.393,23.23],[113.394,23.23]]},
                 "properties":{"contour":"elevation","ele":"150"}}
                """);
            var encoded = GeoDeskMvtCodec.Encode(new GeoDeskTile(14, 13352, 7104),
                [new GeoDeskMvtInput(file.Id, contour.RootElement)], CancellationToken.None);
            checks["其他主题的 contour=elevation 匹配同一等高线层"] =
                compiled.Layers is [{ SourceLayer: "contours", Type: "line" }] &&
                System.Text.Encoding.UTF8.GetString(encoded.Bytes).Contains("contours", StringComparison.Ordinal);
        }
        catch (Exception issue) { error = issue.ToString(); }
        finally { manager?.Close(); }

        bool passed = error is null && checks.Count == 9 && checks.Values.All(value => value);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { passed, checks, counts, error },
            new JsonSerializerOptions { WriteIndented = true }));
        return passed;
    }

    private async Task<bool> RunMapsforgeTrackCloudSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        var counts = new Dictionary<string, int>();
        string? error = null;
        try
        {
            for (int i = 0; i < 200 && !main.Map.IsReady; i++) await Task.Delay(100);
            if (!main.Map.IsReady) throw new TimeoutException("地图尚未就绪。");
            var settings = GlobalSettingsService.Current;
            var file = new MapsforgeCatalog(new ApplicationDataPaths().RootDirectory).Read().Files
                .Single(item => Path.GetFileName(item.Path) == "zhushou-net-cn221029.map");
            var source = settings.MapSources.Single(item => item.Id == file.Id);
            const string category = "elmt-trackclouds";
            var binding = VectorThemes.GetExplicitBinding(file.Id)!;
            checks["当前挂载 V3 MAP 和中国轨迹云主题绑定"] = file.Header.Version == 3 && source.LocalAvailable &&
                binding.Options.GetValueOrDefault(category) &&
                VectorThemes.Themes.Single(theme => theme.Id == binding.ThemeId).Name == "Mapsforge-ll9-230109";
            var cloudLayers = ResolveVectorTheme(file.Id)!.Layers.Where(layer => layer.Type == "line" &&
                JsonSerializer.Serialize(layer.Filter).Contains("\"tracknet\"", StringComparison.Ordinal)).ToArray();
            int[] zooms = [12, 14, 16, 19];
            double[] widths = [1.2, .7, .45, .35];
            checks["四档主题线宽可读并保留高层级虚线"] = zooms.Select((zoom, index) => (zoom, index)).All(level =>
                cloudLayers.Any(layer => layer.SourceLayer == "roads" && layer.MinZoom <= level.zoom && layer.MaxZoom > level.zoom &&
                    JsonSerializer.Serialize(layer.Paint["line-width"]).StartsWith(
                        "[\"step\",[\"zoom\"]," + widths[level.index].ToString(System.Globalization.CultureInfo.InvariantCulture) + ",",
                        StringComparison.Ordinal) && (level.zoom < 16 || layer.Paint.ContainsKey("line-dasharray"))));

            if (settings.MapLayerStack?.Overlay1SourceId != file.Id || !settings.MapLayerStack.Overlay1Visible)
                throw new InvalidOperationException("验收图层栈缺少已启用的轨迹云叠加层。");
            settings.OfflineTerrain = new();
            settings.Terrain3D = new();
            settings.OsmRoads.Enabled = false;
            await main.Map.ApplyGlobalMapLayersAsync(true);
            var web = FavoritesPanel.Descendants<WebView2>(window).First(view => view.Source?.Host == "hikingguide.local");

            async Task<int> CountAsync()
            {
                var result = JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(
                    "window.hikingGuideGeoDeskTest.inspect().counts"));
                return cloudLayers.Sum(layer => result.TryGetProperty("geodesk-overlay1-xml-" + layer.Id, out var count)
                    ? count.GetInt32() : 0);
            }

            foreach (int zoom in new[] { 14, 16, 19 })
            {
                await web.CoreWebView2.ExecuteScriptAsync($"window.hikingGuideGeoDeskTest.camera([113.2644,23.1291],{zoom});true");
                int count = 0;
                for (int i = 0; i < 100 && (count = await CountAsync()) == 0; i++) await Task.Delay(200);
                counts[$"广州 Z{zoom}"] = count;
                checks[$"广州 Z{zoom} 实际叠加渲染轨迹"] = count > 0;
                if (zoom == 14 && count > 0)
                    await CaptureT10ClientAsync(window, Path.Combine(Path.GetDirectoryName(output)!, "track-cloud-z14.png"));
            }

            VectorThemes.SetBinding(file.Id, binding with { Options = new(binding.Options) { [category] = false } });
            await main.Map.ApplyGlobalMapLayersAsync();
            for (int i = 0; i < 40 && await CountAsync() != 0; i++) await Task.Delay(100);
            checks["取消主题类别后轨迹云消失"] = await CountAsync() == 0;
            VectorThemes.SetBinding(file.Id, binding);
        }
        catch (Exception issue) { error = issue.ToString(); }

        bool passed = error is null && checks.Count == 6 && checks.Values.All(value => value);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { passed, checks, counts, error },
            new JsonSerializerOptions { WriteIndented = true }));
        return passed;
    }

    private async Task<bool> RunMapsforgeSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        var samples = new Dictionary<string, JsonElement>();
        string? error = null;
        var directory = Path.GetDirectoryName(output)!;
        async Task Wait(Func<Task<bool>> test, string reason)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            try { while (!await test()) await Task.Delay(200, timeout.Token); }
            catch (OperationCanceledException) { throw new TimeoutException(reason); }
        }
        try
        {
            await Wait(() => Task.FromResult(main.Map.IsReady), "地图初始化超时");
            string root = Environment.GetEnvironmentVariable("HIKINGGUIDE_G5_MAPS")
                ?? throw new InvalidOperationException("缺少 MAP 样本目录。");
            string data = new ApplicationDataPaths().RootDirectory;
            var catalog = new MapsforgeCatalog(data);
            var paths = Directory.GetFiles(root, "*.map");
            var names = new[] { "广东省(含港澳)260912", "广东省(含香港和澳门)", "全国路网_v5", "全国地名-山峰" };
            var files = new List<MapsforgeFile>();
            foreach (var name in names)
                files.Add(await MapsforgeCatalog.VerifyAsync(paths.Single(path => Path.GetFileName(path).StartsWith(name))));
            MapsforgeCombination Combo(string name, int index, params string[] categories) => new(Guid.NewGuid(), name,
                MapsforgeOverlap.PrioritySupplement, [new(files[index].Id, files[index].Name, true, 5,
                    index < 2 ? MapsforgePurpose.BaseMap : MapsforgePurpose.ThematicOverlay, categories)]);
            var baseMap = Combo("广东底图", 0);
            var supplemental = Combo("广东重叠", 1);
            var overlap = baseMap with { Id = Guid.NewGuid(), Name = "广东重叠补充",
                Members = [baseMap.Members[0], supplemental.Members[0] with { Priority = 0 }] };
            var roads = Combo("全国路网", 2, "道路");
            var places = Combo("全国地名", 3);
            catalog.Save(new(files.ToArray(), [baseMap, overlap, roads, places]));
            await RefreshMapRegistryAsync(GlobalSettingsService);
            checks["真实文件登记与组合读回"] = catalog.Read().Files.SequenceEqual(files)
                && catalog.Read().Combinations.Single(item => item.Id == overlap.Id).Members.Length == 2;

            var settings = GlobalSettingsService.Current;
            var manager = new MapSourceManagerWindow(GlobalSettingsService, MapSourceTestService, MapSourceTemplateService) { Owner = window };
            manager.Show();
            var tabs = T10ManualField<TabControl>(manager, "LibraryTabs");
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(item => item.Header?.ToString() == "MAP矢量地图");
            await T10ManualLayoutAsync(manager);
            foreach (var combo in new[] { baseMap, overlap, roads, places })
            {
                await Wait(() => Task.FromResult(settings.MapSources.Any(source => source.MapsforgeConfigurationId == combo.Id)),
                    "MAP 图源注册超时");
            }
            checks["旧 MAP 组合后台自动登记图源"] = true;
            await CaptureT10ClientAsync(manager, Path.Combine(directory, "01-MAP矢量地图管理.png"));
            var coverageCapture = Dispatcher.InvokeAsync(async () =>
            {
                var dialog = manager.OwnedWindows.Cast<Window>().FirstOrDefault(candidate => candidate.Title.StartsWith("覆盖范围"));
                if (dialog is null) return false;
                try
                {
                    await T10ManualLayoutAsync(dialog);
                    await CaptureT10ClientAsync(dialog, Path.Combine(directory, "01B-组合覆盖范围.png"));
                    return true;
                }
                finally { dialog.Close(); }
            }, System.Windows.Threading.DispatcherPriority.Background);
            MapsforgePanel.ShowCoverage(manager,overlap,files);
            checks["MAP 覆盖范围预览"] = await (await coverageCapture.Task);
            manager.Close();
            var web = FavoritesPanel.Descendants<WebView2>(window).First(view => view.Source?.Host == "hikingguide.local");
            async Task<JsonElement> JS(string expression) =>
                JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(expression));
            Task<JsonElement> State() => JS("window.hikingGuideGeoDeskTest.inspect()");
            async Task Capture(string name)
            {
                GlobalSettingsService.NotifyMapSettingsChanged();
                await Task.Delay(300);
                samples[name] = await State();
                await CaptureT10ClientAsync(window, Path.Combine(directory, name + ".png"));
            }

            Guid Source(MapsforgeCombination item) => settings.MapSources.Single(source => source.MapsforgeConfigurationId == item.Id).Id;
            var raster = settings.MapSources.First(source => source.VectorConfigurationId is null);
            settings.OsmRoads.Enabled = false;
            settings.OfflineTerrain = new() { ContoursVisible = false, HillshadeVisible = false };
            await JS("window.hikingGuideGeoDeskTest.camera([113.2644,23.1291],14);true");
            settings.MapLayerStack = new() { BaseSourceId = Source(overlap) };
            var watch = Stopwatch.StartNew();
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await Wait(async () => (await State()).GetProperty("rendered").GetInt32() > 20, "广州 MAP 地物未绘制");
            samples["广州首帧"] = JsonSerializer.SerializeToElement(watch.ElapsedMilliseconds);
            checks["广州 MAP 底图真实绘制"] = true;
            await Capture("02-广州MAP重叠组合");
            var alternatives = VectorThemes.Themes.Where(theme => theme.Name.Contains("阿录") || theme.Name.Contains("花间")).ToArray();
            foreach (var theme in alternatives.GroupBy(entry => entry.Name).Select(group => group.First()))
            {
                string? before = (await JS("window.hikingGuideThemeTest.inspect(false)")).GetProperty("revisions")[0].GetString();
                VectorThemes.SetBinding(overlap.Id, new(theme.Id, theme.DefaultMode, []));
                await main.Map.ApplyGlobalMapLayersAsync();
                await Wait(async () =>
                {
                    var state = await JS("window.hikingGuideThemeTest.inspect()");
                    var value = state.GetProperty("revisions")[0].GetString();
                    return value is not null && value != before && state.GetProperty("drawn").GetInt32() > 0;
                }, $"MAP 上的 {theme.Name} 主题未绘制");
                checks[$"真实 MAP 切换主题 {theme.Name}"] = true;
            }
            settings.MapLayerStack = new()
            {
                BaseSourceId = Source(baseMap), Overlay1SourceId = Source(roads), Overlay1Visible = true, Overlay1Opacity = .55,
                Overlay2SourceId = Source(places), Overlay2Visible = true, Overlay2Opacity = .85
            };
            await JS("window.hikingGuideGeoDeskTest.camera([114.1157,22.5425],14);true");
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await Wait(async () =>
            {
                var v = await State();
                return v.GetProperty("counts").EnumerateObject().Any(p => p.Name.StartsWith("geodesk-overlay1") && p.Value.GetInt32() > 0)
                    && v.GetProperty("counts").EnumerateObject().Any(p => p.Name.StartsWith("geodesk-base") && p.Value.GetInt32() > 0);
            }, "路网专题未与底图共同绘制");
            var layers = (await State()).GetProperty("order").EnumerateArray().Select(value => value.GetString()).ToArray();
            checks["专题保留底图且不创建背景"] =
                !layers.Contains("geodesk-overlay1-background") && !layers.Contains("geodesk-overlay2-background");
            await Capture("03-深圳三槽透明叠加");

            var golCatalog = new PbfMapCatalog(Path.Combine(data, "pbf-map-catalog.json"), new GeoDeskTool(GeoDeskTool.DefaultPath));
            if (golCatalog.Read().Configurations.FirstOrDefault(item => item.Name == "广东广西海南") is { } gol)
            {
                var source = settings.MapSources.FirstOrDefault(item => item.GeoDeskConfigurationId == gol.Id);
                if (source is null)
                {
                    source = new() { Name = "广东广西海南（GOL）", GeoDeskConfigurationId = gol.Id,
                        Usage = MapSourceUsage.Both, MaxZoom = 14, Attribution = "© OpenStreetMap contributors" };
                    settings.MapSources.Add(source);
                }
                settings.MapLayerStack = new() { BaseSourceId = source.Id, Overlay1SourceId = Source(roads),
                    Overlay1Visible = true, Overlay2SourceId = Source(places), Overlay2Visible = true };
                await main.Map.ApplyGlobalMapLayersAsync(true);
                await Wait(async () =>
                {
                    var counts = (await State()).GetProperty("counts").EnumerateObject().ToArray();
                    return counts.Any(pair => pair.Name.StartsWith("geodesk-base") && pair.Value.GetInt32() > 0) &&
                        counts.Any(pair => pair.Name.StartsWith("geodesk-overlay1") && pair.Value.GetInt32() > 0);
                }, "GOL 和 MAP 混合图层未同时绘制");
                checks["GOL 底图与 MAP 专题同时绘制"] = true;
                await Capture("03B-GOL与MAP混合");
                settings.MapLayerStack = new() { BaseSourceId = Source(baseMap), Overlay1SourceId = source.Id,
                    Overlay1Visible = true, Overlay1Opacity = .4 };
                await main.Map.ApplyGlobalMapLayersAsync(true);
                await Wait(async () =>
                {
                    var counts = (await State()).GetProperty("counts").EnumerateObject().ToArray();
                    return counts.Any(pair => pair.Name.StartsWith("geodesk-base") && pair.Value.GetInt32() > 0) &&
                        counts.Any(pair => pair.Name.StartsWith("geodesk-overlay1") && pair.Value.GetInt32() > 0);
                }, "MAP 底图和 GOL 叠加未同时绘制");
                checks["MAP 底图与 GOL 叠加同时绘制"] = true;
                await Capture("03C-MAP与GOL混合");
            }

            if (DemCatalog.Databases.FirstOrDefault(item => item.Name.Contains("Fathom", StringComparison.OrdinalIgnoreCase)) is { } dem)
            {
                settings.MapLayerStack = new() { BaseSourceId = Source(baseMap) };
                settings.OfflineTerrain = new() { DemDatabaseId = dem.Id, ContoursVisible = true, HillshadeVisible = true };
                settings.Terrain3D = new() { TerrainDemDatabaseId = dem.Id };
                await JS("window.hikingGuideGeoDeskTest.camera([113.327,24.42],16);true");
                await main.Map.ApplyGlobalMapLayersAsync(true);
                async Task<bool> Ready(bool terrain)
                {
                    var state = await State();
                    var gpu = await JS("window.hikingGuideGpuTest.inspect()");
                    return state.GetProperty("terrain").GetBoolean() == terrain && state.GetProperty("rendered").GetInt32() > 0
                        && gpu.TryGetProperty("tiles", out var count) && count.GetInt32() > 0;
                }
                try { await Wait(() => Ready(false), "船底顶 2D 等高线或地物未绘制"); }
                finally
                {
                    samples["船底顶 2D GPU 诊断"] = await JS("window.hikingGuideGpuTest.inspect()");
                    samples["船底顶 2D 图层诊断"] = await State();
                }
                checks["MAP 和 GPU 动态等高线 2D"] = true;
                checks["2D 面与道路相对于动态等高线顺序"] = (await JS("window.hikingGuideThemeTest.inspect()"))
                    .GetProperty("ordered").GetBoolean();
                await Capture("04-船底顶MAP-2D");
                settings.Terrain3D = settings.Terrain3D with { Enabled = true };
                await main.Map.ApplyGlobalMapLayersAsync(true);
                await JS("window.hikingGuideGeoDeskTest.camera([113.327,24.42],16,55,20);true");
                await Wait(() => Ready(true), "船底顶 3D 地形、等高线或地物未绘制");
                checks["MAP 和 GPU 动态等高线 3D"] = true;
                checks["3D 面与道路相对于动态等高线顺序"] = (await JS("window.hikingGuideThemeTest.inspect()"))
                    .GetProperty("ordered").GetBoolean();
                await Capture("05-船底顶MAP-3D");
            }
            await GlobalSettingsService.SaveAsync();
            samples["MAP 瓦片服务指标"] = JsonSerializer.SerializeToElement(MapsforgeTiles?.Metrics);
        }
        catch (Exception problem) { error = problem.ToString(); }
        bool passed = checks.Count >= 6 && checks.Values.All(value => value) && error is null;
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { Passed = passed, Checks = checks, Samples = samples, Error = error },
            new JsonSerializerOptions { WriteIndented = true }));
        return passed;
    }
}
