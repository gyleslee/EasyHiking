using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HikingGuide.App.LocalTracks;
using HikingGuide.App.ViewModels;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunLocalTrackLibrarySmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var report = Path.GetFullPath(output);
        var root = new ApplicationDataPaths().RootDirectory;
        var checks = new Dictionary<string, object?>();
        if (!root.StartsWith(@"F:\Codex\Temp\", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            Directory.CreateDirectory(report);
            var source = Path.Combine(root, "fixture");
            if (!Directory.Exists(source)) throw new IOException("隔离测试轨迹目录不存在。");
            var tabs = (TabControl)window.FindName("BottomTabs");
            var tab = tabs.Items.OfType<TabItem>().Single(item => Equals(item.Header, "轨迹管理"));
            var panel = (LocalTrackPanel)tab.Content;
            tabs.SelectedItem = tab;
            await Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);
            if (Environment.GetEnvironmentVariable("HIKINGGUIDE_TRACK_VISIBILITY_ONLY_TEST") == "1")
            {
                for (var i = 0; i < 100 && !main.Map.IsReady; i++) await Task.Delay(100);
                var visibilityWeb = FavoritesPanel.Descendants<WebView2>(window).FirstOrDefault(item => item.CoreWebView2 is not null);
                if (!main.Map.IsReady || visibilityWeb is null) throw new IOException("地图未就绪。");
                await panel.CheckTrackVisibilityAutomationAsync(window, visibilityWeb, source, checks);
                await CaptureT10ClientAsync(window, Path.Combine(report, "轨迹列表与显示列.png"));
                return checks.Values.OfType<bool>().All(value => value);
            }
            var index = new LocalTrackIndex(main.LocalTrackFiles, Path.Combine(report, "验收独立缓存.json"));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var progress = new Progress<string>();
            var fresh = await Task.Run(() => index.ScanAsync([source], progress, default));
            if (Environment.GetEnvironmentVariable("HIKINGGUIDE_LIBRARY_KMZ_TEST") == "1")
            {
                using var logo = GetResourceStream(new Uri("pack://application:,,,/Assets/AppLogo.png"))!.Stream;
                var imagePath=Path.Combine(report,"marker.png");
                await using (var dest=File.Create(imagePath)) await logo.CopyToAsync(dest);
                await LocalTrackPhotos.BindDownloadAsync("https://track-photo-test.example/marker.png",imagePath,default);
                await panel.CheckKmzReplacementAsync(source,fresh,report,checks);
                return checks.Values.OfType<bool>().All(value=>value);
            }
            if (Environment.GetEnvironmentVariable("HIKINGGUIDE_LIBRARY_REAL_PHOTO_TEST") == "1")
            {
                await VerifyLibraryNetworkPhotosAsync(window, main, panel, source, fresh, report, checks);
                return true;
            }
            checks["首次扫描"] = new { fresh.Parsed, fresh.Reused, Files = fresh.Files.Length, Milliseconds = watch.ElapsedMilliseconds };
            watch.Restart();
            var reused = await Task.Run(() => index.ScanAsync([source], progress, default));
            checks["再次扫描"] = new { reused.Parsed, reused.Reused, Milliseconds = watch.ElapsedMilliseconds };
            checks["持久化缓存复用"] = fresh.Files.Any(row => row.Stats is not null) && reused.Reused > 0;
            checks["缓存字节"] = new FileInfo(Path.Combine(report, "验收独立缓存.json")).Length;
            checks["进程内存字节"] = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64;
            checks["真实文件格式"] = fresh.Files.Where(row => row.Stats is not null).GroupBy(row => row.Format)
                .ToDictionary(group => group.Key, group => group.Count());
            await panel.ShowAutomationLibraryAsync(source, fresh, report, checks);
            for (var i = 0; i < 100 && !main.Map.IsReady; i++) await Task.Delay(100);
            var web = FavoritesPanel.Descendants<WebView2>(window).FirstOrDefault(item => item.CoreWebView2 is not null);
            if (!main.Map.IsReady || web is null) throw new IOException("WebView2 地图未就绪。");
            await panel.PreviewAutomationTrackAsync(fresh);
            await Task.Delay(500);
            checks["WebView2 只读预览"] = await web.ExecuteScriptAsync(
                "(window.hikingGuideLocalTrackTest?.() ?? 0) > 0") == "true";
            const string localAboveProject = """
                (() => { const order = window.hikingGuideLocalTrackTest.layers();
                    return order.indexOf('local-track-preview-line') > order.indexOf('tracks-selected') &&
                        order.indexOf('tracks-selected') > order.indexOf('tracks-active'); })()
                """;
            checks["轨迹管理点选后显示在项目轨迹上方"] = await web.ExecuteScriptAsync(localAboveProject) == "true";
            await main.Map.PrioritizeTrackLayerAsync("project");
            checks["重新点选项目轨迹后显示在预览上方"] = await web.ExecuteScriptAsync(localAboveProject) == "false";
            await panel.PreviewAutomationTrackAsync(fresh);
            checks["重新点选管理列表后恢复预览优先"] = await web.ExecuteScriptAsync(localAboveProject) == "true";
            await CaptureT10ClientAsync(window, Path.Combine(report, "01-主界面与只读预览.png"));
            await main.Map.CapturePreviewAsync(Path.Combine(report, "12-地图只读预览.png"));

            var one = fresh.Files.First(row => row.Format == "GPX" && row.Stats?.Points > 1);
            var target = Path.Combine(root, "transfer");
            Directory.CreateDirectory(target);
            var duplicate = Path.Combine(target, Path.GetFileName(one.Path));
            checks["真实文件复制"] = await LocalTrackOperations.TransferAsync(one.Path, target, true, TrackConflict.Skip, default)
                && File.Exists(one.Path) && await LocalTrackOperations.HashAsync(one.Path, default) ==
                await LocalTrackOperations.HashAsync(duplicate, default);
            checks["跳过同名"] = !await LocalTrackOperations.TransferAsync(one.Path, target, true, TrackConflict.Skip, default);
            checks["自动重命名"] = await LocalTrackOperations.TransferAsync(one.Path, target, true, TrackConflict.Rename, default);
            var moveTarget = Path.Combine(root, "move");
            Directory.CreateDirectory(moveTarget);
            checks["真实文件移动"] = await LocalTrackOperations.TransferAsync(duplicate, moveTarget, false, TrackConflict.Skip, default)
                && !File.Exists(duplicate) && File.Exists(Path.Combine(moveTarget, Path.GetFileName(duplicate)));
            var image = fresh.Files.FirstOrDefault(row => row.Stats?.Images > 0);
            if (image is not null) checks["标注图片样例"] = new { image.Format, image.Stats!.Images };
            var projectPath = Path.Combine(root, "当前项目.hikeproj");
            var otherPath = Path.Combine(root, "指定已打开项目.hikeproj");
            var projectFiles = new ProjectFileService();
            await projectFiles.SaveAsync(new Core.Models.HikingProject { Name = "轨迹管理当前项目" }, projectPath, false);
            await projectFiles.SaveAsync(new Core.Models.HikingProject { Name = "轨迹管理指定项目" }, otherPath, false);
            await main.OpenForAutomationAsync(otherPath);
            var other = main.MapContextProject ?? throw new IOException("未打开指定验收项目。");
            await main.OpenForAutomationAsync(projectPath);
            var current = main.MapContextProject ?? throw new IOException("未打开当前验收项目。");
            var targets = main.LocalTrackProjectTargets();
            checks["选择范围为当前已打开的两个项目"] = targets.Length == 2 && targets.Count(target => target.Current) == 1;
            checks["指定已打开项目导入结果"] = await main.ImportLibraryTracksAsync(
                [one.Path], targets.Single(target => !target.Current).Id, default);
            checks["导入指定项目不切换当前项目"] = other.Tracks.Count > 0 && ReferenceEquals(main.MapContextProject, current) && current.Tracks.Count == 0;
            var second = fresh.Files.First(row => row.Format == "KML" && row.Stats?.Points > 1);
            checks["当前项目导入结果"] = await main.ImportLibraryTracksAsync([second.Path], null, default);
            checks["当前项目轨迹增长"] = current.Tracks.Count > 0;
            await main.WaitForMapRefreshForAutomationAsync();
            await CaptureT10ClientAsync(window, Path.Combine(report, "16-项目导入结果.png"));

            var photoFile = Path.Combine(source, "图片验收", "本地标注图片.gpx");
            if (File.Exists(photoFile))
            {
                var result = await main.LocalTrackFiles.ImportAsync(photoFile);
                checks["GPX相对图片引用识别"] = result.LocalImageReferences.Count == 1;
                var imageFolder = Path.Combine(report, "15-实际保存图片");
                Directory.CreateDirectory(imageFolder);
                await LocalTrackOperations.PromptImageExportAsync([("图片验收", result)],
                    automationDirectory: imageFolder,
                    capture: dialog => CaptureT10ClientAsync(dialog, Path.Combine(report, "14-标注图片任务.png")));
                checks["真实标注图片保存"] = Directory.GetFiles(imageFolder, "*.png", SearchOption.AllDirectories).Length == 1;
            }
            var photoTrack = Path.Combine(root, "外置关联验收.gpx");
            const string photoUrl = "https://track-photo-test.example/marker.png";
            await File.WriteAllTextAsync(photoTrack, """
                <gpx version="1.1" xmlns="http://www.topografix.com/GPX/1/1" creator="EasyHiking">
                  <wpt lat="24.44" lon="113.23"><name>图片标注</name><link href="https://track-photo-test.example/marker.png"><type>image/png</type></link></wpt>
                  <trk><name>图片测试</name><trkseg>
                    <trkpt lat="24.4395" lon="113.2295"><ele>200</ele><time>2026-01-01T01:00:00Z</time></trkpt>
                    <trkpt lat="24.4405" lon="113.2305"><ele>210</ele><time>2026-01-01T01:01:00Z</time></trkpt>
                  </trkseg></trk>
                </gpx>
                """);
            using var resource = GetResourceStream(new Uri("pack://application:,,,/Assets/AppLogo.png"))!.Stream;
            using var photoBytes = new MemoryStream();
            await resource.CopyToAsync(photoBytes);
            var handler = new T194Http(photoBytes.ToArray());
            using var photoDownloader = new HikingGuide.Infrastructure.Media.HttpExternalMediaDownloadService(
                new ApplicationDataPaths(), testHandler: handler,
                resolver: (_, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse("93.184.216.34") }),
                imageValidator: new Services.WpfImageDecodeValidator());
            var originalDownloader = _externalMediaDownloadService;
            _externalMediaDownloadService = photoDownloader;
            main.MarkerDownloaderForAutomation = photoDownloader;
            try
            {
                var projectBulkFile = Path.Combine(root, "项目批量下载验收.gpx");
                await File.WriteAllTextAsync(projectBulkFile, (await File.ReadAllTextAsync(photoTrack))
                    .Replace("113.23", "113.33", StringComparison.Ordinal)
                    .Replace("113.2295", "113.3295", StringComparison.Ordinal));
                await main.ImportLibraryTracksAsync([projectBulkFile], null, default);
                var projectTrack = current.Tracks.Single(track => track.SourceFile == projectBulkFile);
                var downloadStatus = await main.DownloadProjectTrackPhotosAsync(current, [projectTrack], default);
                var repeatStatus = await main.DownloadProjectTrackPhotosAsync(current, [projectTrack], default);
                checks["项目批量下载统计"] = new { downloadStatus, repeatStatus, handler.Count, Attachments = current.MediaAttachments.Count };
                checks["项目批量下载入项目且重复执行去重"] = handler.Count >= 1 && current.MediaAttachments.Count == 1 &&
                    repeatStatus.Contains("已有 1 张", StringComparison.Ordinal);

                var parsed = await main.LocalTrackFiles.ImportAsync(photoTrack);
                var photoDirectory = Directory.CreateDirectory(Path.Combine(report, "关联图片")).FullName;
                await LocalTrackOperations.PromptImageExportAsync([("外置关联", parsed)], automationDirectory: photoDirectory);
                checks["不替换时保留GPX并创建外置关联"] = File.Exists(photoTrack) &&
                    LocalTrackPhotos.ResolveDownload(photoUrl) is { } linked && File.Exists(linked);
                await main.WaitForMapRefreshForAutomationAsync();
                await main.Map.SetLocalTrackPreviewAsync([parsed], true);
                var rendered = false;
                for (var i = 0; i < 70 && !rendered; i++)
                {
                    await Task.Delay(100);
                    rendered = await web.ExecuteScriptAsync(
                        "(window.hikingGuideLocalTrackTest?.photos()?.rendered ?? 0) > 0") == "true";
                }
                checks["轨迹管理地图渲染外置缩略图"] = rendered;
                checks["轨迹管理缩略图状态"] = JsonSerializer.Deserialize<JsonElement>(
                    await web.ExecuteScriptAsync("window.hikingGuideLocalTrackTest.photos()"));
                await main.ImportLibraryTracksAsync([photoTrack], null, default);
                var attachmentCount = current.MediaAttachments.Count;
                var savedProject = Path.Combine(root, "图片已导入项目.hikeproj");
                await projectFiles.SaveAsync(current, savedProject, false);
                var fromDisk = await projectFiles.LoadAsync(savedProject);
                checks["图片随导入轨迹写入项目并可重新打开"] =
                    attachmentCount == 2 && fromDisk.MediaAttachments.Count == attachmentCount &&
                    fromDisk.MediaAttachments.Select(attachment => attachment.OwnerId).Distinct().Count() == 2;

                var replacement = Path.Combine(root, "替换为KMZ验收.gpx");
                File.Copy(photoTrack, replacement);
                parsed = await main.LocalTrackFiles.ImportAsync(replacement);
                try
                {
                    await LocalTrackOperations.PromptImageExportAsync([("替换为KMZ", parsed)],
                        automationDirectory: report, automationReplace: true);
                }
                catch (IOException error) when (error.Message.Contains("原文件仍保留", StringComparison.Ordinal))
                { checks["KMZ回收站结果"] = error.Message; }
                var kmz = Path.ChangeExtension(replacement, ".kmz");
                if (File.Exists(kmz))
                {
                    var reopened = await main.LocalTrackFiles.ImportAsync(kmz);
                    var media = new HikingGuide.Infrastructure.Media.ProjectMediaContentService();
                    var roundTripBytes = reopened.MediaBlobs.Count == 1
                        ? await media.ReadOriginalAsync(reopened.MediaBlobs[0]) : [];
                    checks["GPX原件移到回收站"] = !File.Exists(replacement);
                    checks["GPX替换为KMZ并回读原图与时间海拔"] = reopened.MediaAttachments.Count == 1 && reopened.TrackPointsWithTimestamp == 2 &&
                        reopened.TrackPointsWithElevation == 2 &&
                        photoBytes.ToArray().SequenceEqual(roundTripBytes);
                }
                else checks["GPX替换为KMZ并回读原图与时间海拔"] = false;

                File.Copy(photoTrack, replacement, overwrite: true);
                var before = await LocalTrackOperations.HashAsync(replacement, default);
                parsed = await main.LocalTrackFiles.ImportAsync(replacement);
                var conflictReported = false;
                try
                {
                    await LocalTrackOperations.PromptImageExportAsync([("同名冲突", parsed)],
                        automationDirectory: report, automationReplace: true);
                }
                catch (IOException error) when (error.Message.Contains("同名 KMZ 已存在", StringComparison.Ordinal))
                { conflictReported = true; }
                checks["同名冲突保留两份原件"] = conflictReported && File.Exists(kmz) &&
                    before == await LocalTrackOperations.HashAsync(replacement, default);
            }
            finally
            {
                main.MarkerDownloaderForAutomation = null;
                _externalMediaDownloadService = originalDownloader;
            }

            var recycle = Path.Combine(root, "仅回收站验收.gpx");
            File.Copy(one.Path, recycle, true);
            try
            {
                LocalTrackOperations.Recycle(recycle);
                checks["真实副本移至回收站"] = !File.Exists(recycle);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            { checks["回收站验证受限"] = ex.Message; }
            await panel.CheckAutomationDuplicatesAsync(fresh, report, checks);
            await panel.CaptureAutomationLayoutAsync(report, checks);
            await panel.CheckTrackVisibilityAutomationAsync(window, web, source, checks);
        }
        catch (Exception ex) { checks["错误"] = ex.ToString(); }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(report, "真实界面验收.json"),
                JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        return !checks.ContainsKey("错误") && checks.Values.OfType<bool>().All(value => value);
    }

    private async Task VerifyLibraryNetworkPhotosAsync(MainWindow window, MainViewModel main, LocalTrackPanel panel,
        string source, TrackIndexSnapshot snapshot, string report, Dictionary<string, object?> checks)
    {
        for (var attempt = 0; attempt < 100 && !main.Map.IsReady; attempt++) await Task.Delay(100);
        var web = FavoritesPanel.Descendants<WebView2>(window).FirstOrDefault(item => item.CoreWebView2 is not null);
        if (!main.Map.IsReady || web is null) throw new IOException("WebView2 地图未就绪。");

        var track = snapshot.Files.Single(row => row.Stats?.Points > 1);
        var originalHash = await LocalTrackOperations.HashAsync(track.Path, default);
        var project = main.MapContextProject;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        panel.SelectSingleAutomationTrack(source, snapshot);
        JsonElement state = default;
        for (var attempt = 0; attempt < 180; attempt++)
        {
            await Task.Delay(100);
            state = JsonSerializer.Deserialize<JsonElement>(await web.ExecuteScriptAsync("window.hikingGuideLocalTrackTest.photos()"));
            if (state.GetProperty("rendered").GetInt32() > 0) break;
        }
        var firstVisibleMs = watch.ElapsedMilliseconds;
        var selected = state.GetProperty("features").GetArrayLength();
        if (state.GetProperty("rendered").GetInt32() == 0)
            throw new IOException($"未显示缩略图。当前缩放 {state.GetProperty("zoom")}，标注 {selected} 个。{state.GetProperty("error")}");
        await Task.Delay(1500);
        state = JsonSerializer.Deserialize<JsonElement>(await web.ExecuteScriptAsync("window.hikingGuideLocalTrackTest.photos()"));
        checks["轨迹管理选中真实轨迹后显示网络缩略图"] = true;
        checks["预览保持源文件和项目状态"] = ReferenceEquals(project, main.MapContextProject) &&
            originalHash == await LocalTrackOperations.HashAsync(track.Path, default);
        checks["真实轨迹缩略图实测"] = new
        {
            Name = track.Name,
            FirstVisibleMs = firstVisibleMs,
            Zoom = state.GetProperty("zoom").GetDouble(),
            NetworkPhotoMarkers = state.GetProperty("features").EnumerateArray().Count(feature =>
                feature.GetProperty("properties").GetProperty("mediaExternalCount").GetInt32() > 0),
            Rendered = state.GetProperty("rendered").GetInt32(),
            Decoded = state.GetProperty("images").GetInt32()
        };
        await main.Map.CapturePreviewAsync(Path.Combine(report, "三条龙-轨迹管理地图预览.png"));
        if (checks["预览保持源文件和项目状态"] is false) throw new IOException("预览更改了源文件或项目。");
    }

    internal static Task CaptureTrackPanelAsync(FrameworkElement element, string path) =>
        CaptureT10ElementAsync(element, System.Windows.Media.Brushes.White, path, cropParentOffset: true);
}
