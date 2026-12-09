using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.App.ViewModels;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunPbfMapManagerSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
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
                ["在线图源库", "等高线生成器", "OSM路网", "下载离线地图", "PBF矢量地图", "MAP矢量地图", "离线地图", "主题管理"]);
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
}
