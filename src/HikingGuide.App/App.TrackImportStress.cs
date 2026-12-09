using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using HikingGuide.App.ViewModels;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunTrackImportStressAsync(MainWindow window, MainViewModel main,
        string input, string output)
    {
        output = Path.GetFullPath(output);
        if (!output.StartsWith(@"F:\Codex\Temp\", StringComparison.OrdinalIgnoreCase)) return false;
        Directory.CreateDirectory(output);
        var files = Directory.GetFiles(input).Where(path =>
            Path.GetExtension(path).ToLowerInvariant() is ".gpx" or ".kml" or ".kmz")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        using var process = Process.GetCurrentProcess();
        using var records = new StreamWriter(Path.Combine(output, "imports.jsonl")) { AutoFlush = true };
        var clock = Stopwatch.StartNew();
        double lastTick = clock.Elapsed.TotalMilliseconds;
        double maxGap = 0;
        var heartbeat = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(33) };
        heartbeat.Tick += (_, _) =>
        {
            var next = clock.Elapsed.TotalMilliseconds;
            maxGap = Math.Max(maxGap, next - lastTick);
            lastTick = next;
        };
        var projectPath = Path.Combine(output, "多轨迹导入压力测试.hikeproj");
        var store = new ProjectFileService();
        var completed = 0;
        var imported = 0;
        var tracks = 0;
        var points = 0;
        var marks = 0;
        double saveMs = 0, reopenMs = 0;
        var mapTracks = 0;
        var mapWaypoints = 0;
        string? failure = null;
        try
        {
            if (files.Length == 0) throw new IOException("没有可测试的轨迹文件。");
            await store.SaveAsync(new HikingProject { Name = "多轨迹导入压力测试" }, projectPath, false);
            await main.OpenForAutomationAsync(projectPath);
            for (var attempt = 0; attempt < 200 && !main.Map.IsReady; attempt++)
                await Task.Delay(100);
            if (!main.Map.IsReady) throw new IOException("地图未就绪。");
            var web = FavoritesPanel.Descendants<WebView2>(window).First(view => view.CoreWebView2 is not null);
            await main.WaitForMapRefreshForAutomationAsync();
            var project = main.MapContextProject ?? throw new IOException("测试项目未打开。");
            if (project.Tracks.Count != 0) throw new IOException("测试项目初始状态非空。");
            heartbeat.Start();
            foreach (var source in files)
            {
                lastTick = clock.Elapsed.TotalMilliseconds;
                maxGap = 0;
                var lap = Stopwatch.StartNew();
                var result = await main.ImportLibraryTracksAsync([source], null, default);
                var importMs = lap.Elapsed.TotalMilliseconds;
                await main.WaitForMapRefreshForAutomationAsync().WaitAsync(TimeSpan.FromSeconds(90));
                var syncMs = lap.Elapsed.TotalMilliseconds - importMs;
                var ping = Stopwatch.StartNew();
                var map = await web.CoreWebView2.ExecuteScriptAsync(
                    "({chunks:window.hikingGuideTrackSceneTest.inspect().totalChunks})").WaitAsync(TimeSpan.FromSeconds(20));
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                process.Refresh();
                tracks = project.Tracks.Count;
                points = project.Tracks.Sum(track => track.GetPointCount());
                marks = project.Waypoints.Count;
                var mapStatus = main.Map.MapStatusText;
                var mapResponded = JsonSerializer.Deserialize<JsonElement>(map).ValueKind == JsonValueKind.Object;
                completed++;
                if (result.StartsWith("已导入 1 个文件", StringComparison.Ordinal)) imported++;
                await records.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    Index = completed, File = Path.GetFileName(source), Result = result,
                    Tracks = tracks, Points = points, Waypoints = marks, ImportMs = importMs, MapSyncMs = syncMs,
                    WebViewPingMs = ping.Elapsed.TotalMilliseconds, UiGapMs = maxGap, process.WorkingSet64,
                    ManagedBytes = GC.GetTotalMemory(false), Map = map, MapStatus = mapStatus
                }));
                if (!mapResponded || mapStatus.Contains("准备失败"))
                    throw new IOException($"第 {completed} 个文件导入后地图状态异常。");
            }
            heartbeat.Stop();
            await main.Map.FitAllForAutomationAsync();
            await Task.Delay(1000);
            var mapContents = await web.CoreWebView2.ExecuteScriptAsync("""
                (() => { const contents = window.hikingGuideT10Test.inspect();
                    return [new Set(contents.trackIds).size, contents.waypointIds.length]; })()
                """).WaitAsync(TimeSpan.FromSeconds(20));
            var counts = JsonSerializer.Deserialize<int[]>(mapContents) ?? [];
            if (counts.Length != 2) throw new IOException("无法核对 WebView2 中的轨迹和标注。");
            (mapTracks, mapWaypoints) = (counts[0], counts[1]);
            var drawableTracks = project.Tracks.Count(track => track.Segments.Any(segment => segment.Points.Count >= 2));
            if (mapTracks != drawableTracks || mapWaypoints != marks)
                throw new IOException($"地图数据与项目不一致：轨迹 {mapTracks}/{drawableTracks}，标注 {mapWaypoints}/{marks}。");
            var timer = Stopwatch.StartNew();
            await main.FlushGuideAutoSaveAsync();
            await Task.Run(() => store.SaveAsync(project, projectPath, false));
            saveMs = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            var reopened = await store.LoadAsync(projectPath);
            reopenMs = timer.Elapsed.TotalMilliseconds;
            if (reopened.Tracks.Count != tracks || reopened.Tracks.Sum(track => track.GetPointCount()) != points ||
                reopened.Waypoints.Count != marks) throw new IOException("重新读取时，轨迹或标注数量与导入结果不一致。");
            await CaptureT10ClientAsync(window, Path.Combine(output, "压力测试完成.png"));
        }
        catch (Exception error) { failure = error.ToString(); }
        finally { heartbeat.Stop(); }
        await File.WriteAllTextAsync(Path.Combine(output, "summary.json"), JsonSerializer.Serialize(new
        {
            Requested = files.Length, Completed = completed, Imported = imported, Tracks = tracks, Points = points,
            Waypoints = marks, MapTracks = mapTracks, MapWaypoints = mapWaypoints,
            SaveMs = saveMs, ReopenMs = reopenMs, DurationMs = clock.ElapsedMilliseconds, Error = failure
        }, new JsonSerializerOptions { WriteIndented = true }));
        return failure is null;
    }
}
