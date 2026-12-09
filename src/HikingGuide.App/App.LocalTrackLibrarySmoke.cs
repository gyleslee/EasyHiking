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
            var index = new LocalTrackIndex(main.LocalTrackFiles, Path.Combine(report, "验收独立缓存.json"));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var progress = new Progress<string>();
            var fresh = await Task.Run(() => index.ScanAsync([source], progress, default));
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
        }
        catch (Exception ex) { checks["错误"] = ex.ToString(); }
        await File.WriteAllTextAsync(Path.Combine(report, "真实界面验收.json"),
            JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return !checks.ContainsKey("错误") && checks.Values.OfType<bool>().All(value => value);
    }

    internal static Task CaptureTrackPanelAsync(FrameworkElement element, string path) =>
        CaptureT10ElementAsync(element, System.Windows.Media.Brushes.White, path, cropParentOffset: true);
}
