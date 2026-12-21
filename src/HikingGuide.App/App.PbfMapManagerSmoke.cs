using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.App.ViewModels;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunPbfMapManagerSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        if (Environment.GetEnvironmentVariable("HIKINGGUIDE_PBF_BUILD_UNMOUNT_TEST") is { Length: > 0 } fixture)
            return await RunPbfBuildUnmountSmokeAsync(window, output, fixture);

        var checks = new Dictionary<string, bool>();
        for (var i = 0; i < 300 && !main.Map.IsReady; i++) await Task.Delay(100);
        var map = FavoritesPanel.Descendants<WebView2>(window).First();
        checks["现有 WebView2 地图已就绪"] = main.Map.IsReady && map.CoreWebView2 is not null;
        var before = GlobalSettingsService.Current.MapLayerStack;
        var resultDirectory = Path.GetDirectoryName(output)!;
        var manager = new MapSourceManagerWindow(GlobalSettingsService, MapSourceTestService, MapSourceTemplateService)
            { Owner = window };
        try
        {
            manager.Show();
            var tabs = T10ManualField<TabControl>(manager, "LibraryTabs");
            var tabNames = tabs.Items.OfType<TabItem>().Select(item => item.Header?.ToString()).ToArray();
            checks["保留四个现有面板并增加 PBF"] = tabNames.SequenceEqual(
                ["在线图源库", "等高线生成器", "OSM路网", "下载离线地图", "PBF矢量地图", "MAP矢量地图", "离线地图", "主题管理", "气象图层"]);
            tabs.SelectedIndex = 4;
            await T10ManualLayoutAsync(manager);
            var panel = T10ManualField<PbfMapPanel>(manager, "PbfPanel");
            var grid = T10ManualField<DataGrid>(panel, "Sources");
            var combinations = T10ManualField<ComboBox>(panel, "Configurations");
            checks["读取四份真实 GOL 的登记"] = grid.Items.Count == 4;
            checks["地图组合加载和成员优先级可查看"] = combinations.Items.Count == 1 &&
                T10ManualField<TextBlock>(panel, "CombinationMembers").Text.Contains("4 · taipei-4");
            checks["三槽全局设置未因 PBF 面板变化"] = Equals(before, GlobalSettingsService.Current.MapLayerStack);
            checks["随程序部署已验证的 GeoDesk 工具"] = File.Exists(HikingGuide.Infrastructure.Maps.GeoDesk.GeoDeskTool.DefaultPath);
            await CaptureT10ClientAsync(manager, Path.Combine(resultDirectory, "PBF矢量地图.png"));

            grid.SelectedIndex = 0;
            var query = FavoritesPanel.Descendants<Button>(panel).Single(button => Equals(button.Content, "查询 OSM"));
            _ = Dispatcher.BeginInvoke(new Action(() => query.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            Window? queryWindow = null;
            for (var i = 0; i < 200 && queryWindow is null; i++)
            {
                queryWindow = Windows.OfType<Window>().FirstOrDefault(item => item.Title == "OSM 查询结果");
                if (queryWindow is null) await Task.Delay(25);
            }
            if (queryWindow?.Content is TextBox details)
            {
                checks["面板触发真实 GeoDesk 查询"] = details.Text.Contains("w[highway]") && details.Text.Contains("footway") && details.Text.Contains("121.");
                queryWindow.Close();
            }
            else checks["面板触发真实 GeoDesk 查询"] = false;
        }
        finally { manager.Close(); }
        var passed = checks.Values.All(check => check);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { Passed = passed, Checks = checks },
            new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return passed;
    }
    private async Task<bool> RunPbfBuildUnmountSmokeAsync(MainWindow window, string output, string fixture)
    {
        var root = new ApplicationDataPaths().RootDirectory;
        var checks = new Dictionary<string, object>();
        try
        {
            var catalog = new PbfMapCatalog(Path.Combine(root, "pbf-map-catalog.json"), new GeoDeskTool(GeoDeskTool.DefaultPath));
            var index = HikingRouteIndex.ForDataDirectory(root);
            var maps = Directory.CreateDirectory(Path.Combine(root, "GOL")).FullName;
            var pbf = Path.Combine(root, "sample.osm.pbf");
            File.Copy(fixture, pbf);
            var source = await catalog.BuildAsync(catalog.RegisterNewPbf(pbf), maps, null, default);
            HikingRouteBuildStatus status;
            for (var attempt = 0; ; attempt++)
            {
                status = await Task.Run(() => index.Status(source));
                if (!status.Running || attempt == 900) break;
                await Task.Delay(100);
            }
            var extracted = index.Read([source]);
            checks["构建后自动提取路线"] = extracted.Length > 0 && !status.Running;
            checks["提取状态及数量"] = new { status.Status, Routes = extracted.Length };

            var localCache = Directory.CreateDirectory(GeoDeskVectorTiles.CacheDirectory(source, null)).FullName;
            var customRoot = Directory.CreateDirectory(Path.Combine(root, "CustomCache")).FullName;
            var customCache = Directory.CreateDirectory(GeoDeskVectorTiles.CacheDirectory(source, customRoot)).FullName;
            var tile = new string('a', 64) + "-12-1-2.mvt";
            var defaultTile = Path.Combine(localCache, tile);
            await File.WriteAllTextAsync(defaultTile, "tile");
            await File.WriteAllTextAsync(Path.Combine(customCache, tile), "tile");
            var unrelated = Path.Combine(customCache, "keep.txt");
            await File.WriteAllTextAsync(unrelated, "unrelated");
            var otherLog = Path.Combine(maps, "unrelated.build.log");
            await File.WriteAllTextAsync(otherLog, "unrelated");
            checks["仅删除 PBF 时无配套 GOL 文件"] = MountedMapRemoval.GolArtifacts(source, pbf, customRoot).Count == 0;
            var duplicate = Path.Combine(maps, "second.gol");
            File.Copy(source.DatabasePath!, duplicate);
            await catalog.MountAsync([duplicate], null, default);
            var manager = new MapSourceManagerWindow(GlobalSettingsService, MapSourceTestService, MapSourceTemplateService)
                { Owner = window };
            try
            {
                manager.Show();
                T10ManualField<TabControl>(manager, "LibraryTabs").SelectedIndex = 4;
                await T10ManualLayoutAsync(manager);
                var panel = T10ManualField<PbfMapPanel>(manager, "PbfPanel");
                var grid = T10ManualField<DataGrid>(panel, "Sources");
                var remove = FavoritesPanel.Descendants<Button>(panel).Single(button => Equals(button.Content, "移除挂载"));
                async Task<bool> RemoveFirstAsync()
                {
                    var count = grid.Items.Count;
                    if (count == 0) return false;
                    grid.SelectedIndex = 0;
                    _ = Dispatcher.BeginInvoke(new Action(() => remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
                    for (var attempt = 0; attempt < 80; attempt++)
                    {
                        if (Windows.OfType<Window>().FirstOrDefault(item => item.IsVisible &&
                            item.Owner == manager && item.Title == "移除挂载") is { } confirmation)
                        {
                            var confirm = FavoritesPanel.Descendants<Button>(confirmation).Single(button => button.IsDefault);
                            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            break;
                        }
                        await Task.Delay(25);
                    }
                    for (var attempt = 0; attempt < 100 && (panel.IsBusy || grid.Items.Count == count); attempt++)
                        await Task.Delay(25);
                    return !panel.IsBusy && grid.Items.Count == count - 1;
                }
                checks["PBF 面板连续移除两次均使用当前选中行"] = await RemoveFirstAsync() && await RemoveFirstAsync();
            }
            finally { manager.Close(); }
            checks["移除挂载清除该来源路线索引"] = index.Read([source]).Length == 0 && catalog.Read().Sources.Count == 0;
            checks["未勾选删除时文件与缓存保留"] = File.Exists(source.DatabasePath) && File.Exists(source.BuildLog) && File.Exists(defaultTile);
            var candidates = MountedMapRemoval.GolArtifacts(source, source.DatabasePath!, customRoot);
            checks["回收范围只包含该 GOL 的缓存和日志"] = candidates.ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(new[] { source.BuildLog!, localCache, Path.Combine(customCache, tile) });
            checks["回收结果"] = MountedMapRemoval.Recycle(window, [source.DatabasePath!],
                path => MountedMapRemoval.GolArtifacts(source, path, customRoot));
            checks["勾选 GOL 后回收文件及缓存和日志"] = !File.Exists(source.DatabasePath) &&
                !File.Exists(source.BuildLog) && !Directory.Exists(localCache) && !File.Exists(Path.Combine(customCache, tile));
            checks["保留 PBF 和无关文件"] = File.Exists(pbf) && File.Exists(unrelated) && File.Exists(otherLog);
        }
        catch (Exception error) { checks["错误"] = error.ToString(); }
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(checks, new JsonSerializerOptions
        { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        window.ApproveAutomationClose();
        return !checks.ContainsKey("错误") && checks.Values.OfType<bool>().All(value => value);
    }
}
