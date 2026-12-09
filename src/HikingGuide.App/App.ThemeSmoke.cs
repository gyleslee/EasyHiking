using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.App.ViewModels;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Elevation;
using HikingGuide.Infrastructure.Maps;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Maps.Themes;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunThemeG3SmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        var screenshots = new List<object>();
        JsonElement? profile = null;
        string? failure = null;
        var folder = Path.GetDirectoryName(output)!;
        var watch = new Stopwatch();
        async Task Checkpoint()
        {
            using var current = Process.GetCurrentProcess();
            await File.WriteAllTextAsync(Path.Combine(folder, "checkpoint.json"), JsonSerializer.Serialize(new
            {
                Checks = checks, Samples = screenshots, WpfPeakWorkingSetBytes = current.PeakWorkingSet64
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        async Task Wait(Func<Task<bool>> test, string message, int seconds = 45)
        {
            var limit = Stopwatch.StartNew();
            while (limit.Elapsed.TotalSeconds < seconds)
            {
                if (await test()) return;
                await Task.Delay(140);
            }
            throw new TimeoutException(message);
        }

        try
        {
            await Wait(() => Task.FromResult(main.Map.IsReady), "WebView2 地图初始化失败");
            var web = FavoritesPanel.Descendants<WebView2>(window).First(w => w.Source?.Host == "hikingguide.local");
            async Task<JsonElement> Js(string command) =>
                JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(command));
            Task<JsonElement> State() => Js("window.hikingGuideThemeTest.inspect()");
            bool profileEnabled = Environment.GetEnvironmentVariable("HIKINGGUIDE_G3P_PROFILE") == "1";
            bool editorEnabled = Environment.GetEnvironmentVariable("HIKINGGUIDE_G4_UI_TEST") == "1";
            if (profileEnabled) await Js("window.hikingGuideThemeTest.beginProfile()");
            async Task Capture(string name)
            {
                using var stream = File.Create(Path.Combine(folder, name + ".png"));
                await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            }
            async Task Move(string name, string position, int zoom, bool terrain = false)
            {
                watch.Restart();
                await Js($"window.hikingGuideGeoDeskTest.camera([{position}],{zoom},{(terrain ? 52 : 0)},{(terrain ? 123 : 0)});true");
                await Wait(async () => (await State()).GetProperty("drawn").GetInt32() > 0, name + " 没有真实已着色要素");
                var ms = watch.ElapsedMilliseconds;
                if (terrain) await Wait(async () =>
                {
                    var info = await State();
                    var gpu = await Js("window.hikingGuideGpuTest.inspect()");
                    return info.GetProperty("terrain").GetBoolean() && info.GetProperty("ordered").GetBoolean() &&
                        gpu.TryGetProperty("tiles", out var count) && count.GetInt32() > 0;
                }, name + " 的真实 DEM、等高线或图层顺序未就绪");
                await Task.Delay(1150);
                var state = await State();
                screenshots.Add(new { Name = name, FirstVisibleMilliseconds = ms, State = state, Metrics = GeoDeskTiles?.Metrics });
                await Capture(name);
                checks[name] = state.GetProperty("drawn").GetInt32() > 0;
                await Checkpoint();
            }

            var themePath = Environment.GetEnvironmentVariable("HIKINGGUIDE_G3_THEME_DIR")!;
            var names = new[] { "Elevate", "阿录主题", "花间主题" };
            foreach (var theme in names) VectorThemes.Import(Path.Combine(themePath, theme + ".zip"), theme);
            checks["三个原包和独立 Elements"] = VectorThemes.Themes.Count() == 4;
            var root = new ApplicationDataPaths().RootDirectory;
            var catalog = new PbfMapCatalog(Path.Combine(root, "pbf-map-catalog.json"), new GeoDeskTool(GeoDeskTool.DefaultPath));
            var configurations = catalog.Read().Configurations;
            var byName = new[] { "广东广西海南", "台北四区（全部）", "海南" }.ToDictionary(
                name => name, name => configurations.Single(config => config.Name == name).Id);
            var south = byName["广东广西海南"];
            var taipei = byName["台北四区（全部）"];
            var hainan = byName["海南"];

            var settings = GlobalSettingsService.Current;
            var manager = new MapSourceManagerWindow(GlobalSettingsService, MapSourceTestService, MapSourceTemplateService) { Owner = window };
            manager.Show();
            var tabs = T10ManualField<TabControl>(manager, "LibraryTabs");
            tabs.SelectedIndex = 4;
            await T10ManualLayoutAsync(manager);
            var pbf = T10ManualField<PbfMapPanel>(manager, "PbfPanel");
            var configs = T10ManualField<ComboBox>(pbf, "Configurations");
            var register = FavoritesPanel.Descendants<Button>(pbf).Single(b => b.Content?.ToString() == "注册为矢量图源");
            foreach (var (name, id) in byName)
            {
                configs.SelectedItem = configs.Items.OfType<VectorMapConfiguration>().Single(c => c.Id == id);
                register.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Wait(() => Task.FromResult(!pbf.IsBusy && settings.MapSources.Any(s => s.GeoDeskConfigurationId == id)),
                    name + " 未注册");
            }
            configs.SelectedItem = configs.Items.OfType<VectorMapConfiguration>().Single(c => c.Id == south);
            var chooseTheme = FavoritesPanel.Descendants<Button>(pbf).Single(b => b.Content?.ToString() == "选择显示主题…");
            chooseTheme.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await T10ManualLayoutAsync(manager);
            var panel = T10ManualField<VectorThemePanel>(manager, "ThemePanel");
            var library = T10ManualField<ListBox>(panel, "Library");
            var combination = T10ManualField<ListBox>(panel, "Configurations");
            var modes = T10ManualField<ComboBox>(panel, "Modes");
            checks["从PBF地图组合进入主题选择并保持所选组合"] =
                tabs.SelectedItem == T10ManualField<TabItem>(manager, "VectorThemesTab") &&
                combination.SelectedItem is VectorThemePanel.MapChoice selected && selected.Id == south;
            library.SelectedItem = library.Items.OfType<MapsforgeTheme>().Single(t => t.Name == "Elevate");
            modes.SelectedValue = "elv-city";
            checks["真实主题面板写入模式"] = VectorThemes.GetBinding(south)?.Mode == "elv-city";
            modes.SelectedValue = "elv-hiking";
            await CaptureT10ClientAsync(manager, Path.Combine(folder, "00-矢量主题库和模式.png"));
            manager.Close();

            Guid Source(Guid config) => settings.MapSources.Single(s => s.GeoDeskConfigurationId == config).Id;
            var raster = settings.MapSources.First(s => s.GeoDeskConfigurationId is null).Id;
            settings.OsmRoads.Enabled = false;
            settings.OfflineTerrain = new() { ContoursVisible = false, HillshadeVisible = false };
            settings.Terrain3D = new() { Enabled = false };
            settings.MapLayerStack = settings.MapLayerStack! with { BaseSourceId = Source(south), Overlay1Visible = false, Overlay2Visible = false };
            await Js("window.hikingGuideGeoDeskTest.camera([113.275,23.102],15);true");
            await main.Map.ApplyGlobalMapLayersAsync();
            await Js("window.g3SavedSource=window.hikingGuideThemeTest.sourceInstance();true");
            await Wait(() => Task.FromResult(!manager.IsVisible), "首次地图管理窗口未关闭");
            var reopenedManager = new MapSourceManagerWindow(GlobalSettingsService, MapSourceTestService, MapSourceTemplateService) { Owner = window };
            reopenedManager.Show();
            var reopenedTabs = T10ManualField<TabControl>(reopenedManager, "LibraryTabs");
            reopenedTabs.SelectedIndex = 3;
            await T10ManualLayoutAsync(reopenedManager);
            var offline = T10ManualField<OfflineMapDownloadPanel>(reopenedManager, "OfflinePanel");
            var sources = T10ManualField<ComboBox>(offline, "SourceBox").Items.OfType<HikingGuide.Core.Models.MapSourceDefinition>().ToArray();
            reopenedTabs.SelectedIndex = 5;
            await T10ManualLayoutAsync(reopenedManager);
            checks["使用矢量底图时可重开地图管理与主题页"] = reopenedManager.IsVisible &&
                reopenedManager.CurrentSourceId == Source(south) &&
                sources.Length > 0 &&
                sources.All(s => s.GeoDeskConfigurationId is null);
            reopenedManager.Close();
            var dem = DemCatalog.Databases.First(d => d.Status == DemDatabaseStatus.Ready && d.Name.Contains("Fathom", StringComparison.OrdinalIgnoreCase));
            var testOnly = Environment.GetEnvironmentVariable("HIKINGGUIDE_G3_ONLY_THEME");
            foreach (var name in testOnly is null ? names : names.Where(n => n == testOnly))
            {
                var theme = VectorThemes.Themes.Single(t => t.Name == name);
                VectorThemes.SetBinding(south, new(theme.Id, theme.DefaultMode, []));
                VectorThemes.SetBinding(taipei, new(theme.Id, theme.DefaultMode, []));
                VectorThemes.SetBinding(hainan, new(theme.Id, theme.DefaultMode, []));
                watch.Restart();
                await main.Map.ApplyGlobalMapLayersAsync();
                var applyMs = watch.ElapsedMilliseconds;
                var initialState = await Js("window.hikingGuideThemeTest.inspect(false)");
                screenshots.Add(new { Name = name + " 样式切换", ApplyMilliseconds = applyMs, State = initialState });
                await Move("广州-" + name, "113.275,23.102", 15);
                if (editorEnabled)
                {
                    var normalClick = await Js("window.hikingGuideGeoDeskTest.click()");
                    checks[name + " 普通地图点选不弹出OSM属性"] = normalClick.ValueKind == JsonValueKind.Object &&
                        normalClick.GetProperty("hit").GetBoolean() && !normalClick.GetProperty("popupOpened").GetBoolean();
                    var faithful = VectorThemes.Inspect(theme, theme.DefaultMode);
                    var sourceStyles = theme.AllRules.SelectMany(rule => rule.Instructions).ToArray();
                    checks[name + " 保留原主题字形与文字排版"] =
                        faithful.Layers.Any(layer => layer.Layout.GetValueOrDefault("text-font") is string[] fonts &&
                            fonts.Any(font => font.Contains("Bold", StringComparison.Ordinal))) &&
                        (name != "阿录主题" || faithful.Layers.Any(layer => layer.Layout.ContainsKey("text-max-width")));
                    checks[name + " 保留原主题图案与符号资源"] = faithful.Images.Length > 0 &&
                        faithful.Layers.Any(layer => layer.Paint.ContainsKey("fill-pattern"));
                    screenshots.Add(new
                    {
                        Name = name + " 原主题兼容情况",
                        Rules = theme.AllRules.Count(),
                        Instructions = sourceStyles.Length,
                        FontLayers = faithful.Layers.Count(layer => layer.Layout.ContainsKey("text-font")),
                        WrapLayers = faithful.Layers.Count(layer => layer.Layout.ContainsKey("text-max-width")),
                        PatternLayers = faithful.Layers.Count(layer => layer.Paint.ContainsKey("fill-pattern")),
                        TintedVariants = faithful.Images.Count(image => image.Tint is not null),
                        ActiveTintedSymbols = await Js("window.hikingGuideThemeTest.visibleTintedSymbols()"),
                        Diagnostics = faithful.Diagnostics.GroupBy(item => item.Feature)
                            .Select(group => new { Feature = group.Key, Count = group.Count() }).OrderByDescending(group => group.Count).Take(15)
                    });
                    if (name == "阿录主题")
                        checks["阿录主题图标着色资源进入编译输出"] = faithful.Images.Any(image => image.Tint is not null);
                }
                if (editorEnabled)
                {
                    const string camera = "window.hikingGuideRasterTest.inspect()";
                    var beforeCamera = await Js(camera);
                    window.OpenThemeWorkspace(VectorThemes,GlobalSettingsService,theme,theme.DefaultMode,[], returnToThemeManager: false);
                    var workspace=window.ThemeWorkspaceForTest ?? throw new InvalidOperationException("真实主题编辑工作区没有打开。");
                    checks[name+" 地物样式界面打开"] = true;
                    await Checkpoint();
                    workspace.CopyTheme(name+" · UI 验收");
                    await workspace.PreviewForTestAsync();
                    await Wait(async () =>
                    {
                        var current=await State();
                        return current.GetProperty("drawn").GetInt32()>0 &&
                            current.GetProperty("revisions")[0].GetString()==workspace.PreviewRevisionForTest;
                    },name+" 工作区没有绘制个人主题");
                    var afterCamera = await Js(camera);
                    checks[name+" 进入编辑器保留地图经纬度和缩放层级"] =
                        Math.Abs(beforeCamera.GetProperty("zoom").GetDouble() - afterCamera.GetProperty("zoom").GetDouble()) < .00001 &&
                        new[] { "lat", "lng" }.All(key => Math.Abs(beforeCamera.GetProperty("center").GetProperty(key).GetDouble() -
                            afterCamera.GetProperty("center").GetProperty(key).GetDouble()) < .00001);
                    checks[name+" 工作区地图点选"]= (await Js("window.hikingGuideThemeTest.selectVisibleFeature('roads',true)")).GetBoolean();
                    await Wait(()=>Task.FromResult(workspace.MatchedInstructionsForTest>0),name+" 工作区没有收到真实规则命中");
                    checks[name+" 中文地物"] = workspace.SelectedFeatureForTest.Any(c => c is >= '\u4e00' and <= '\u9fff');
                    await Checkpoint();
                    checks[name+" SVG 资源缩略图"]=await workspace.RenderSymbolThumbnailForTestAsync();
                    var count=workspace.MatchedInstructionsForTest;
                    await CaptureT10ClientAsync(window,Path.Combine(folder,name+"-编辑前与规则定位.png"));
                    var changed=workspace.EditMatchedForTest("#f2308f");
                    await workspace.PreviewForTestAsync();
                    await Wait(async () => (await Js("window.hikingGuideThemeTest.visibleEditedStyles().some(l=>l.paint?.['line-color']?.toLowerCase()==='#f2308f')")).GetBoolean(),
                        name+" 修改后的道路颜色未实际绘制");
                    checks[name+" 名称标注可视化调整"] = workspace.EditLabelForTest();
                    await workspace.PreviewForTestAsync();
                    await Wait(async () => (await Js("window.hikingGuideThemeTest.visibleEditedStyles().some(l=>l.paint?.['text-color']?.toLowerCase()==='#872584' && l.layout?.['text-size']===17 && l.layout?.['text-font']?.[0]==='Times New Roman Bold Italic')")).GetBoolean(),
                        name+" 修改后的名称标注未实际绘制");
                    await CaptureT10ClientAsync(window,Path.Combine(folder,name+"-编辑后.png"));
                    if (name == "Elevate" &&
                        (await Js("window.hikingGuideThemeTest.selectVisibleFeature('pois')")).GetBoolean())
                    {
                        var asset = await workspace.EditIconForTestAsync();
                        if (asset is not null)
                        {
                            await workspace.PreviewForTestAsync();
                            await Wait(async () => (await Js($"window.hikingGuideThemeTest.visibleEditedStyles().some(l=>typeof l.layout?.['icon-image']==='string' && l.layout['icon-image'].includes('{asset}'))")).GetBoolean(),
                                "选定的图标未在真实地图上显示");
                            checks["更换图标后真实绘制"] = true;
                        }
                    }
                    workspace.SaveForTest();
                    checks[name+" 修改与保存个人主题"]=changed && workspace.DocumentForTest is {Dirty:false} saved &&
                        VectorThemes.IsPersonal(saved.Source.Id) && VectorThemes.GetBinding(south)?.ThemeId==theme.Id;
                    screenshots.Add(new {Name=name+" 规则定位",MatchedInstructions=count,State=await State()});
                    workspace.CloseForTest();
                    await Wait(()=>Task.FromResult(window.ThemeWorkspaceForTest is null),"关闭真实编辑器失败");
                    checks[name+" 退出后地图编辑点选失效"] =
                        !(await Js("window.hikingGuideThemeTest.selectVisibleFeature('roads')")).GetBoolean();
                    await Checkpoint();
                }
                if (profileEnabled && name == "Elevate")
                {
                    foreach (string type in new[] { "color", "width", "icon" })
                    {
                        for (int index = 0; index < 7; index++)
                        {
                            string key = $"{type}-{index}";
                            if (!(await Js($"window.hikingGuideThemeTest.edit('{type}','{key}')")).GetBoolean()) break;
                            await Wait(async () =>
                                (await Js("window.hikingGuideThemeTest.profile()")).GetProperty("results")
                                    .TryGetProperty(key, out _), "等待主题编辑首帧超时");
                        }
                    }
                    profile = await Js("window.hikingGuideThemeTest.profile()");
                    checks["预览更新保留原 MVT 且旧事务失效"] =
                        profile.Value.GetProperty("results").EnumerateObject().Count() >= 14 &&
                        profile.Value.GetProperty("results").EnumerateObject().All(item =>
                            item.Value.GetProperty("retainedSource").GetBoolean() &&
                            item.Value.GetProperty("retainedValue").GetBoolean() &&
                            item.Value.GetProperty("obsoleteIgnored").GetBoolean() &&
                            item.Value.GetProperty("affected").GetInt32() == 1);
                }
                await Move("粤桂-" + name, "111.434326171875,23.47332387777117", 14);
                settings.OfflineTerrain = new() { DemDatabaseId = dem.Id, ContoursVisible = true, HillshadeVisible = true };
                settings.Terrain3D = new() { TerrainDemDatabaseId = dem.Id };
                await main.Map.ApplyGlobalMapLayersAsync();
                await Move("船底顶-" + name, "113.327,24.42", 16);
                settings.Terrain3D = settings.Terrain3D with { Enabled = true };
                await main.Map.ApplyGlobalMapLayersAsync();
                await Move("船底顶3D-" + name, "113.327,24.42", 16, true);
                settings.Terrain3D = settings.Terrain3D with { Enabled = false };
                if (name == "Elevate")
                {
                    async Task<bool> ContourReady()
                    {
                        var gpu = await Js("window.hikingGuideGpuTest.inspect()");
                        return gpu.TryGetProperty("tiles", out var tiles) && tiles.GetInt32() > 0;
                    }
                    var mapView = FavoritesPanel.Descendants<MapView>(window).First();
                    var sourceBox = T10ManualField<ComboBox>(mapView, "BaseMapSourceBox");
                    sourceBox.SelectedValue = raster;
                    await Wait(() => Task.FromResult(settings.MapLayerStack?.BaseSourceId == raster), "工具栏未切换到在线底图");
                    await main.Map.ApplyGlobalMapLayersAsync();
                    await Js("window.hikingGuideGeoDeskTest.camera([113.327,24.42],16,0,0);true");
                    await Wait(async () => await ContourReady() &&
                        (await Js("window.hikingGuideRasterTest.inspect()")).GetProperty("slots").EnumerateArray()
                            .Any(s => s.GetProperty("slot").GetString() == "base" &&
                                s.GetProperty("sourceId").GetGuid() == raster &&
                                s.GetProperty("visible").GetString() == "visible"),
                        "切换在线底图后没有恢复 GPU 等高线");
                    await CaptureT10ClientAsync(window, Path.Combine(folder, "船底顶-在线底图动态等高线.png"));
                    sourceBox.SelectedValue = Source(south);
                    await Wait(() => Task.FromResult(settings.MapLayerStack?.BaseSourceId == Source(south)), "工具栏未切回 GOL 底图");
                    await main.Map.ApplyGlobalMapLayersAsync();
                    await Wait(async () => await ContourReady() &&
                        (await State()).GetProperty("drawn").GetInt32() > 0,
                        "切回 GOL 后没有同时显示矢量地图和 GPU 等高线");
                    checks["在线栅格与GOL切换保留动态等高线"] = true;
                }
                settings.OfflineTerrain = settings.OfflineTerrain with { ContoursVisible = false, HillshadeVisible = false };
                settings.MapLayerStack = settings.MapLayerStack! with { BaseSourceId = Source(taipei) };
                await main.Map.ApplyGlobalMapLayersAsync();
                await Move("台北-" + name, "121.52931,25.08427", 15);
                settings.MapLayerStack = settings.MapLayerStack! with { BaseSourceId = raster,
                    Overlay1SourceId = Source(hainan), Overlay1Visible = true, Overlay1Opacity = .85 };
                await main.Map.ApplyGlobalMapLayersAsync();
                await Move("海南叠加-" + name, "110.33,20.025", 14);
                settings.MapLayerStack = settings.MapLayerStack! with { BaseSourceId = Source(south), Overlay1SourceId = null, Overlay1Visible = false };
                await main.Map.ApplyGlobalMapLayersAsync();
            }
            var alook = VectorThemes.Themes.Single(t => t.Name == "阿录主题");
            var flower = VectorThemes.Themes.Single(t => t.Name == "花间主题");
            var elevate = VectorThemes.Themes.Single(t => t.Name == "Elevate");
            VectorThemes.SetBinding(south, new(elevate.Id, elevate.DefaultMode, []));
            VectorThemes.SetBinding(taipei, new(alook.Id, "overlay_mode", []));
            VectorThemes.SetBinding(hainan, new(flower.Id, flower.DefaultMode, []));
            await Js("window.g3SavedSource=window.hikingGuideThemeTest.sourceInstance();true");
            await Js("window.hikingGuideGeoDeskTest.camera([113.275,23.102],11);true");
            settings.MapLayerStack = settings.MapLayerStack! with { Overlay1SourceId = Source(taipei), Overlay1Visible = true,
                Overlay2SourceId = Source(hainan), Overlay2Visible = true };
            await main.Map.ApplyGlobalMapLayersAsync();
            await Wait(async () => (await Js("window.hikingGuideThemeTest.inspect(false)")).GetProperty("revisions")
                .EnumerateArray().Count(r => r.ValueKind == JsonValueKind.String) == 3, "三主题未接入");
            var slots = await Js("window.hikingGuideThemeTest.inspect(false)");
            checks["三槽可同时应用不同主题"] = slots.GetProperty("revisions").EnumerateArray()
                .Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()).Distinct().Count() == 3;
            await main.Map.ApplyGlobalMapLayersAsync();
            checks["主题和叠加更新复用底图 MVT Source"] = (await Js("window.g3SavedSource===window.hikingGuideThemeTest.sourceInstance()")).GetBoolean();
            var reopened = new ThemeRegistry(root);
            checks["磁盘重读恢复地图组合、主题和模式"] = reopened.GetBinding(taipei) is { Mode: "overlay_mode" } binding
                && binding.ThemeId == alook.Id;
            await GlobalSettingsService.SaveAsync();
            if (profileEnabled) profile = await Js("window.hikingGuideThemeTest.profile()");
        }
        catch (Exception error) { failure = error.ToString(); }
        using var process = Process.GetCurrentProcess();
        var passed = failure is null && checks.Values.All(ok => ok);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
        {
            Passed = passed, Checks = checks, Error = failure, Samples = screenshots, Profile = profile,
            WpfPeakWorkingSetBytes = process.PeakWorkingSet64, WpfHandleCount = process.HandleCount
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return passed;
    }

    private async Task<bool> RunThemeG3ReopenAsync(MainWindow window, MainViewModel main, string output)
    {
        var watch = Stopwatch.StartNew();
        var checks = new Dictionary<string, bool>();
        string? error = null;
        try
        {
            while (!main.Map.IsReady && watch.ElapsedMilliseconds < 45000) await Task.Delay(120);
            if (!main.Map.IsReady) throw new TimeoutException("第二次启动无法初始化地图。");
            var settings = GlobalSettingsService.Current;
            var source = settings.MapSources.Single(s => s.Id == settings.MapLayerStack!.BaseSourceId);
            var configuration = source.GeoDeskConfigurationId!.Value;
            var previous = VectorThemes.GetBinding(configuration);
            checks["启动恢复 GOL 底图和本地主题关联"] = previous is not null && previous.Mode == "elv-hiking";
            var web = FavoritesPanel.Descendants<WebView2>(window).First(w => w.Source?.Host == "hikingguide.local");
            async Task<JsonElement> Js(string command) =>
                JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(command));
            await Js("window.hikingGuideGeoDeskTest.camera([113.275,23.102],15);true");
            await main.Map.ApplyGlobalMapLayersAsync(force: true);
            async Task<bool> WatchRendered(string revision)
            {
                var elapsed = Stopwatch.StartNew();
                while (elapsed.ElapsedMilliseconds < 60000)
                {
                    var state = await Js("window.hikingGuideThemeTest.inspect()");
                    if (state.GetProperty("revisions")[0].GetString() == revision &&
                        state.GetProperty("drawn").GetInt32() > 0) return true;
                    await Task.Delay(180);
                }
                return false;
            }
            checks["重启后恢复主题的真实地图显示"] = await WatchRendered(VectorThemes.Compile(configuration)!.Revision);
            await Js("window.g3ReopenSource=window.hikingGuideThemeTest.sourceInstance();true");
            VectorThemes.SetBinding(configuration, previous! with { Mode = "elv-city" });
            var revision = VectorThemes.Compile(configuration)!.Revision;
            await main.Map.ApplyGlobalMapLayersAsync();
            checks["同一底图从徒步切到城市模式有实绘"] = await WatchRendered(revision);
            checks["模式切换复用同一 MVT Source"] = (await Js("window.g3ReopenSource===window.hikingGuideThemeTest.sourceInstance()")).GetBoolean();
            using var stream = File.Create(Path.Combine(Path.GetDirectoryName(output)!, "重启后切换城市模式.png"));
            await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        }
        catch (Exception failure) { error = failure.ToString(); }
        var passed = error is null && checks.Values.All(check => check);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { Passed = passed, Checks = checks, Error = error },
            new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return passed;
    }
}
