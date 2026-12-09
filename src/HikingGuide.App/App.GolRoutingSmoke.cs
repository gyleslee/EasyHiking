using System.IO;
using System.Text.Json;
using System.Windows.Controls;
using System.Xml.Linq;
using HikingGuide.App.ViewModels;
using HikingGuide.Application.Routing;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Projects;
using HikingGuide.Infrastructure.Routing;
using HikingGuide.Infrastructure.TrackFiles;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunGolRoutingSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        string? error = null;
        double distanceMetres = 0;
        int pointCount = 0;
        string folder = Path.GetDirectoryName(output)!;
        async Task WaitAsync(Func<bool> condition, string reason)
        {
            for (int i = 0; i < 350; i++)
            {
                if (condition()) return;
                await Task.Delay(100);
            }
            throw new TimeoutException($"{reason} {main.RoutePlanningStatus}");
        }
        try
        {
            var files = new ProjectFileService();
            string projectPath = Path.Combine(folder, "GOL规划验收.hikeproj");
            await files.SaveAsync(new HikingProject { Name = "GOL 规划验收" }, projectPath, false);
            await main.OpenForAutomationAsync(projectPath);
            await WaitAsync(() => main.Map.IsReady, "地图未就绪。");
            await main.WaitForMapRefreshForAutomationAsync();
            var web = FavoritesPanel.Descendants<WebView2>(window).First(view => view.Source?.Host == "hikingguide.local");
            await web.CoreWebView2.ExecuteScriptAsync("window.hikingGuide3DTest.at([114.3293527,22.3955238],14.5); true;");
            async Task<bool> HasPreviewAsync(int expectedLegs, string? expectedColor = null)
            {
                for (int attempt = 0; attempt < 80; attempt++)
                {
                    var json = await web.CoreWebView2.ExecuteScriptAsync("window.hikingGuideT10Test.routePreview()");
                    using var state = JsonDocument.Parse(json);
                    var data = state.RootElement.GetProperty("legs");
                    var rendered = state.RootElement.GetProperty("rendered");
                    if (data.GetArrayLength() == expectedLegs && (expectedLegs == 0
                        ? rendered.GetArrayLength() == 0
                        : rendered.GetArrayLength() > 0 && rendered.EnumerateArray().All(feature =>
                            feature.GetProperty("layer").GetString() == "route-preview-gol" &&
                            feature.GetProperty("mode").GetString() == "Gol" &&
                            (expectedColor is null || feature.GetProperty("color").GetString() == expectedColor))))
                        return true;
                    await Task.Delay(100);
                }
                return false;
            }

            main.StartGolPlanCommand.Execute(null);
            await WaitAsync(() => main.IsRoutePlanningActive, "GOL 规划命令未启动。");
            var routeService = T10ManualField<RoutePlanService>(main, "_routePlan");
            checks["GOL 规划模式"] = routeService.Plan.PlanningMode == RoutePlanningMode.Gol &&
                main.RoutePlanningModeLabel == "GOL规划模式";
            GeoCoordinate[] route = [new(22.4000087, 114.3238147), new(22.3955238, 114.3293527), new(22.3895015, 114.333691)];
            for (int i = 0; i < route.Length; i++)
            {
                await main.Map.RunP7PlanningClickSmokeAsync(route[i].Latitude, route[i].Longitude);
                await WaitAsync(() => main.RoutePlanningPoints.Count == i + 1 &&
                    main.UndoPlanningPointCommand.CanExecute(null), "地图选点未完成。");
                if (i > 0)
                    checks[$"规划第 {i} 段后立即渲染 GOL 预览"] = await HasPreviewAsync(i);
            }
            checks["两个分段均来自正式地图的 GOL"] = routeService.Plan.Legs.Count == 2 &&
                routeService.Plan.Legs.All(leg => leg.Mode == RouteLegMode.Gol &&
                    leg.BRouterRequestMetadata is { Provider: "GOL", DatasetId: { } source } && source.Contains("china-261123"));
            var lastLeg = routeService.Plan.Legs[^1];
            main.UndoPlanningPointCommand.Execute(null);
            bool afterUndo = await HasPreviewAsync(1);
            main.RedoPlanningPointCommand.Execute(null);
            string? plannedColor = T10ManualField<string>(main, "_plannedTrackColor");
            checks["撤销和重做更新 GOL 预览并使用规划轨迹颜色"] =
                afterUndo && plannedColor is not null && await HasPreviewAsync(2, plannedColor);
            checks["撤销重做复用实际道路"] = routeService.Plan.Legs.Count == 2 &&
                ReferenceEquals(lastLeg, routeService.Plan.Legs[^1]);

            var project = main.MapContextProject!;
            main.AutoConfirmTrackEditForAutomation = true;
            main.CompletePlanningCommand.Execute(null);
            await WaitAsync(() => !main.IsRoutePlanningActive && project.Tracks.Count == 1, "轨迹未生成。");
            var track = project.Tracks.Single();
            checks["完成后清除临时预览并采用规划轨迹颜色"] =
                track.DisplayColor == plannedColor && await HasPreviewAsync(0);
            distanceMetres = track.GetTotalLength();
            pointCount = track.GetPointCount();
            checks["连续轨迹及距离"] = track.Segments.Count == 1 && pointCount > 100 &&
                distanceMetres is > 1600 and < 1800;
            await files.SaveAsync(project, projectPath, true);
            var reopened = (await files.LoadAsync(projectPath)).Tracks.Single();
            checks["项目保存保留 GOL 来源"] = reopened.Metadata["RoutingSource"] == "GOL" &&
                reopened.Segments[0].RouteProvenance?.PlanningMode == RoutePlanningMode.Gol &&
                reopened.GetPointCount() == pointCount;

            string gpx = Path.Combine(folder, "麦理浩径-GOL规划.gpx");
            await new GpxTrackExporter().ExportAsync(new TrackExportRequest { Tracks = [reopened], DocumentName = reopened.Name }, gpx);
            var elements = XDocument.Load(gpx).Descendants().ToArray();
            checks["导出 GPX 保留单段和原坐标点"] = elements.Count(node => node.Name.LocalName == "trkseg") == 1 &&
                elements.Count(node => node.Name.LocalName == "trkpt") == pointCount;

            main.StartBRouterPlanCommand.Execute(null);
            await WaitAsync(() => main.IsRoutePlanningActive, "BRouter 规划命令未启动。");
            checks["独立 BRouter 规划模式的新名称"] = main.RoutePlanningModeLabel == "BRouter规划模式" &&
                main.RoutePlanForAutomation?.PlanningMode == RoutePlanningMode.BRouter;
            main.CancelPlanningCommand.Execute(null);
            await WaitAsync(() => !main.IsRoutePlanningActive, "BRouter 规划未退出。");

            string runtime = Environment.GetEnvironmentVariable("HIKINGGUIDE_BROUTER_RUNTIME_DIR")!;
            string segments = Environment.GetEnvironmentVariable("HIKINGGUIDE_OSM_ROAD_DATA_DIR")!;
            await using var brouter = new BRouterProcessService(Path.Combine(runtime, "java", "bin", "java.exe"),
                Path.Combine(runtime, "brouter-1.7.10-all.jar"), segments, Path.Combine(runtime, "profiles2"));
            main.ConfigureRouting(new BRouterProvider(brouter, () => "本地 BRouter 验收数据"));
            string mixedProjectPath = Path.Combine(folder, "混合规划验收.hikeproj");
            await files.SaveAsync(new HikingProject { Name = "混合规划验收" }, mixedProjectPath, false);
            await main.OpenForAutomationAsync(mixedProjectPath);
            await main.WaitForMapRefreshForAutomationAsync();
            await web.CoreWebView2.ExecuteScriptAsync("window.hikingGuide3DTest.at([114.3293527,22.3955238],14); true;");
            main.StartMixedPlanCommand.Execute(null);
            await WaitAsync(() => main.IsMixedRoutePlanning, "混合规划未启动。");
            var modes = new[] { main.NextGolLegCommand, main.NextManualLegCommand, main.NextBRouterLegCommand };
            GeoCoordinate[] mixed = [..route, new(22.3918283, 114.3319964)];
            for (int i = 0; i < mixed.Length; i++)
            {
                if (i > 0) modes[i - 1].Execute(null);
                await main.Map.RunP7PlanningClickSmokeAsync(mixed[i].Latitude, mixed[i].Longitude);
                await WaitAsync(() => main.RoutePlanningPoints.Count == i + 1 &&
                    main.UndoPlanningPointCommand.CanExecute(null), "混合规划选点未完成。");
            }
            var mixedPlan = main.RoutePlanForAutomation!;
            checks["混合规划独立调用 GOL、手绘和 BRouter"] =
                mixedPlan.Legs.Select(leg => leg.Mode).SequenceEqual([RouteLegMode.Gol, RouteLegMode.Manual, RouteLegMode.BRouter]) &&
                mixedPlan.Legs[0].BRouterRequestMetadata?.Provider == "GOL" &&
                mixedPlan.Legs[2].BRouterRequestMetadata?.Provider == "BRouter";
            checks["混合规划使用两条独立路由图层和手绘图层"] = false;
            for (int attempt = 0; attempt < 80; attempt++)
            {
                var json = await web.CoreWebView2.ExecuteScriptAsync("window.hikingGuideT10Test.routePreview()");
                using var state = JsonDocument.Parse(json);
                var layers = state.RootElement.GetProperty("rendered").EnumerateArray()
                    .Select(feature => feature.GetProperty("layer").GetString()).ToHashSet();
                if (layers.SetEquals(new[] { "route-preview-gol", "route-preview-brouter", "route-preview-manual" }))
                {
                    checks["混合规划使用两条独立路由图层和手绘图层"] = true;
                    break;
                }
                await Task.Delay(100);
            }
            if (window.FindName("BottomTabs") is TabControl tabs && tabs.Parent is Grid layout)
            {
                layout.RowDefinitions[Grid.GetRow(tabs)].Height = new System.Windows.GridLength(255);
                await CaptureT10ElementAsync(tabs, System.Windows.Media.Brushes.White,
                    Path.Combine(folder, "mixed-planning.png"), cropParentOffset: true);
            }
        }
        catch (Exception exception) { error = exception.ToString(); }
        bool passed = error is null && checks.Count == 13 && checks.Values.All(value => value);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { passed, checks, distanceMetres, pointCount, error },
            new JsonSerializerOptions { WriteIndented = true }));
        return passed;
    }
}
