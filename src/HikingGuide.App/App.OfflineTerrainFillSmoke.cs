using System.Diagnostics;
using System.IO;
using System.Text.Json;
using HikingGuide.App.ViewModels;
using HikingGuide.Infrastructure.Elevation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunOfflineTerrainFillSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var samples = new Dictionary<string, JsonElement>();
        string? error = null;
        async Task Wait(Func<Task<bool>> ready, string message)
        {
            var time = Stopwatch.StartNew();
            while (time.Elapsed < TimeSpan.FromSeconds(65))
            {
                if (await ready()) return;
                await Task.Delay(150);
            }
            throw new TimeoutException(message);
        }

        try
        {
            await Wait(() => Task.FromResult(main.Map.IsReady), "地图未就绪");
            var web = FavoritesPanel.Descendants<WebView2>(window).First(item => item.Source?.Host == "hikingguide.local");
            async Task<JsonElement> Js(string script) =>
                JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(script));
            Task<JsonElement> Areas() => Js("window.hikingGuideMountedTest.areas()");
            var dem = DemCatalog.Databases.First(item => item.Status == DemDatabaseStatus.Ready && item.Name == "FathomDEM");
            var settings = GlobalSettingsService.Current;
            settings.OsmRoads.Enabled = false;
            settings.GeoDeskCacheCapacityMb = 0;
            settings.MapsforgeCacheCapacityMb = 0;
            settings.OfflineTerrain = new() { DemDatabaseId=dem.Id, ContoursVisible=true, HillshadeVisible=true };
            var library = MapRegistry.Read().Files.Values.Where(file => file.Available).ToArray();
            var gol = library.First(file => file.Format == UnifiedMapFormat.Gol && file.Name.Contains("china", StringComparison.OrdinalIgnoreCase));
            var mapsforge = library.First(file => file.Format == UnifiedMapFormat.Map && file.Name.Contains("china", StringComparison.OrdinalIgnoreCase));
            foreach (var map in new[] { gol, mapsforge })
            {
                var source = settings.MapSources.Single(item => item.Id == map.Id);
                settings.MapLayerStack = new() { BaseSourceId = source.Id };
                var rendered3D = new HashSet<string>();
                foreach (var (site, longitude, latitude) in new[] { ("Dayuan",113.370,23.246), ("Pearl",113.324,23.107) })
                {
                    settings.Terrain3D = new() { TerrainDemDatabaseId=dem.Id, Enabled=false, DefaultPitch=55 };
                    await main.Map.ApplyGlobalMapLayersAsync(true);
                    await Js(FormattableString.Invariant($"window.hikingGuideGeoDeskTest.camera([{longitude},{latitude}],16,0,263);true"));
                    foreach (bool terrain in new[] { false, true })
                    {
                        if (terrain)
                        {
                            settings.Terrain3D = settings.Terrain3D with { Enabled=true };
                            await main.Map.ApplyGlobalMapLayersAsync(true);
                            await Js(FormattableString.Invariant($"window.hikingGuideGeoDeskTest.camera([{longitude},{latitude}],16,55,263);true"));
                        }
                        var key = $"{map.Format}-{site}-{(terrain ? "3D" : "2D")}";
                        await Wait(async () =>
                        {
                            var report = await Areas();
                            if (report.ValueKind == JsonValueKind.Object) samples[key] = report;
                            return report.ValueKind == JsonValueKind.Object && !report.GetProperty("moving").GetBoolean() &&
                                report.GetProperty("terrain").GetBoolean() == terrain &&
                                report.GetProperty("pitch").GetDouble() >= (terrain ? 50 : 0) &&
                                report.GetProperty("counts").EnumerateObject().Any();
                        }, $"{key} 没有渲染出面图层");
                        await Task.Delay(1800);
                        var state = await Areas();
                        samples[key] = state;
                        if (state.GetProperty("ground").GetString() != "#eef1f4" ||
                            (terrain && state.GetProperty("sky").GetString() != "#87CEEB"))
                            throw new InvalidOperationException($"{key} 陆地底色或天空颜色异常");
                        if (terrain)
                            foreach (var layer in state.GetProperty("counts").EnumerateObject()) rendered3D.Add(layer.Name);
                        await using var screenshot = File.Create(Path.Combine(Path.GetDirectoryName(output)!, key + ".png"));
                        await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, screenshot);
                    }
                }
                foreach (var layer in new[] { "landcover", "landuse", "water", "buildings" })
                    if (!rendered3D.Contains(layer)) throw new InvalidOperationException($"{map.Format} 3D 未检查到 {layer} 图层");
            }
        }
        catch (Exception issue) { error = main.Map.MapStatusText + "\n" + issue; }
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { Passed = error is null, Samples = samples, Error=error },
            new JsonSerializerOptions { WriteIndented=true }));
        return error is null;
    }
}
