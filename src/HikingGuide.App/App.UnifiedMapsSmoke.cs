using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.App.ViewModels;
using HikingGuide.Core.Software;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Maps.OfflineTiles;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunCombinationSelectionSmokeAsync(MainWindow window, string output)
    {
        var checks = new Dictionary<string, bool>();
        string? error = null;
        var dialog = new UnifiedMapWindow(GlobalSettingsService, UnifiedMapFormat.Online) { Owner = window };
        try
        {
            dialog.Show();
            await T10ManualLayoutAsync(dialog);
            var combinations = T10ManualField<ListBox>(dialog, "combinations");
            var members = T10ManualField<ListBox>(dialog, "members");
            var files = T10ManualField<ListBox>(dialog, "files");
            checks["三个区域均可多选"] = new[] { combinations, members, files }
                .All(list => list.SelectionMode == SelectionMode.Extended);
            for (var i = 0; i < 2; i++)
            {
                T10ManualInvoke(dialog, "New");
                T10ManualField<TextBox>(dialog, "renameEditor").Text = $"多选验收 {i + 1}";
                T10ManualInvoke(dialog, "FinishRename", true);
            }
            UnifiedMapWindow.SelectRange(combinations, 0, 1, []);
            checks["按范围选中两个地图组合"] = combinations.SelectedItems.Count == 2;
            T10ManualInvoke(dialog, "Copy");
            var state = MapRegistry.Read().State.Combinations;
            checks["批量复制生成两个独立组合"] = state.Count(item => item.Name.EndsWith("副本")) == 2;
            var active = state[0].Id;
            combinations.SelectedIndex = 0;
            UnifiedMapWindow.SelectRange(files, 0, 2, []);
            T10ManualInvoke(dialog, "AddSelected");
            var original = MapRegistry.Read().State.Combinations.Single(item => item.Id == active).Members;
            checks["右侧拖选范围可一次添加三张地图"] = original.Length == 3;
            UnifiedMapWindow.SelectRange(members, 1, 2, []);
            T10ManualInvoke(dialog, "StepMembers", true);
            var moved = MapRegistry.Read().State.Combinations.Single(item => item.Id == active).Members;
            checks["批量上移保留所选相对顺序"] = moved.Select(item => item.Id)
                .SequenceEqual(new[] { original[1].Id, original[2].Id, original[0].Id });
            T10ManualField<TextBox>(dialog, "opacity").Text = "64";
            T10ManualInvoke(dialog, "ApplyMember");
            var adjusted = MapRegistry.Read().State.Combinations.Single(item => item.Id == active).Members;
            checks["只给选中的成员批量应用修改项"] = adjusted[0].Opacity == .64 &&
                adjusted[1].Opacity == .64 && adjusted[2].Opacity == 1;
            await CaptureT10ClientAsync(dialog, Path.Combine(Path.GetDirectoryName(output)!, "批量操作.png"));
            T10ManualInvoke(dialog, "Remove");
            checks["只移除选中的成员"] = MapRegistry.Read().State.Combinations.Single(item => item.Id == active)
                .Members.Select(item => item.Id).SequenceEqual([original[0].Id]);
        }
        catch (Exception exception) { error = exception.ToString(); }
        finally { dialog.Close(); window.ApproveAutomationClose(); }
        var passed = error is null && checks.Values.All(value => value);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { passed, checks, error },
            new JsonSerializerOptions { WriteIndented = true }));
        return passed;
    }

    private async Task<bool> RunCombinationManagerSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        string? failure = null;
        var dialog = new UnifiedMapWindow(GlobalSettingsService, UnifiedMapFormat.Map) { Owner = window };
        try
        {
            dialog.Show();
            await T10ManualLayoutAsync(dialog);
            var combinations = T10ManualField<ListBox>(dialog, "combinations");
            var members = T10ManualField<ListBox>(dialog, "members");
            var files = T10ManualField<ListBox>(dialog, "files");
            var formats = T10ManualField<ComboBox>(dialog, "formats");
            formats.SelectedIndex = 0;
            async Task InvokeMenu(ListBox list, string label)
            {
                var menu = list.ContextMenu;
                menu.PlacementTarget = list;
                menu.IsOpen = true;
                try
                {
                    await Task.Delay(70);
                    var item = menu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, label));
                    ((System.Windows.Automation.Provider.IInvokeProvider)
                        new System.Windows.Automation.Peers.MenuItemAutomationPeer(item)).Invoke();
                    await Task.Delay(100);
                }
                finally { menu.IsOpen = false; }
            }
            void Press(TextBox editor, System.Windows.Input.Key key) =>
                editor.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(editor), 0, key) { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });

            checks["左侧和中间列表为首行"] = new[] { combinations, members }.All(list =>
                ((DockPanel)list.Parent).Children.Cast<UIElement>().All(child => child == list || DockPanel.GetDock(child) == Dock.Bottom));
            checks["三个列表的右键操作齐全"] =
                MenuLabels(combinations).SequenceEqual(new[] { "新建", "复制", "重命名", "删除", "详情", "覆盖范围" }) &&
                MenuLabels(members).SequenceEqual(new[] { "置顶", "上移", "下移", "置底", "设置透明度…", "移除", "应用成员设置" }) &&
                MenuLabels(files).SequenceEqual(new[] { "添加所选" });

            await InvokeMenu(combinations, "新建");
            var row = (ListBoxItem)combinations.SelectedItem;
            var editor = (TextBox)row.Content;
            checks["新建后在左侧原行输入"] = editor.IsKeyboardFocused && members.Items.Count == 0;
            const string firstName = "地图组合界面验收";
            editor.Text = firstName;
            Press(editor, System.Windows.Input.Key.Enter);
            var created = MapRegistry.Read().State.Combinations.Single(item => item.Name == firstName);
            checks["回车将左侧名称写入清单"] = Equals(row.Content, firstName);

            await InvokeMenu(combinations, "复制");
            var copy = (ListBoxItem)combinations.SelectedItem;
            checks["右键复制保留原组合"] = Equals(copy.Content, firstName + " 副本") &&
                MapRegistry.Read().State.Combinations.Any(item => item.Id == created.Id);
            await InvokeMenu(combinations, "重命名");
            editor = (TextBox)copy.Content;
            editor.Text = "取消后的名称";
            Press(editor, System.Windows.Input.Key.Escape);
            checks["取消重命名恢复原名称"] = Equals(copy.Content, firstName + " 副本");

            row = combinations.Items.OfType<ListBoxItem>().Single(item => Equals(item.Content, firstName));
            combinations.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Right)
            {
                RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent, Source = row
            });
            checks["右击未选中的组合行即选中该行"] = combinations.SelectedItem == row;
            if (combinations.SelectedItem != row) throw new InvalidOperationException("右键没有选中目标组合。");
            foreach (var file in files.Items.OfType<UnifiedMapFile>()
                .Where(file => file.Format is UnifiedMapFormat.Gol or UnifiedMapFormat.Map).Take(2)) files.SelectedItems.Add(file);
            await InvokeMenu(files, "添加所选");
            var withMembers = MapRegistry.Read().State.Combinations.Single(item => item.Id == created.Id);
            checks["右键添加选中的两张地图"] = members.Items.Count == 2 && withMembers.Members.Length == 2;
            members.SelectedIndex = 1;
            await InvokeMenu(members, "置顶");
            checks["右键置顶更新实际成员顺序"] = MapRegistry.Read().State.Combinations.Single(item => item.Id == created.Id)
                .Members.Select(item => item.Id).SequenceEqual(withMembers.Members.Reverse().Select(item => item.Id));
            var modesBox = T10ManualField<ComboBox>(dialog, "modes");
            var categoryBox = T10ManualField<TextBox>(dialog, "categories");
            checks["继承主题时隐藏空模式并保留矢量类别筛选"] = !modesBox.IsVisible && categoryBox.IsVisible && categoryBox.IsEnabled;
            var themeBox = T10ManualField<ComboBox>(dialog, "themes");
            var multiModeTheme = VectorThemes.Themes.First(theme => theme.Modes.Skip(1).Any());
            themeBox.SelectedIndex = VectorThemes.Themes.ToList().FindIndex(theme => theme.Id == multiModeTheme.Id) + 1;
            checks["多模式主题显示可选模式"] = modesBox.IsVisible && modesBox.Items.Count > 1;
            modesBox.SelectedIndex = 1;
            var selectedMode = multiModeTheme.Modes.ElementAt(1).Id;
            categoryBox.Text = "道路，水源";
            T10ManualField<TextBox>(dialog, "opacity").Text = "68";
            await InvokeMenu(members, "应用成员设置");
            var configured = MapRegistry.Read().State.Combinations.Single(item => item.Id == created.Id).Members[0];
            checks["右键应用当前成员设置"] = configured.Opacity == .68;
            checks["主题模式和类别筛选实际保存"] = configured.ThemeId == multiModeTheme.Id &&
                configured.Mode == selectedMode && configured.Categories?.SequenceEqual(new[] { "道路", "水源" }) == true;
            categoryBox.Text = "未应用的编辑";
            var fillOpacity = Dispatcher.InvokeAsync(async () =>
            {
                for (int i = 0; i < 80; i++)
                {
                    if (dialog.OwnedWindows.OfType<Window>().FirstOrDefault(item => item.Title == "设置透明度" && item.IsVisible) is { } prompt)
                    {
                        FavoritesPanel.Descendants<TextBox>(prompt).Single().Text = "40";
                        FavoritesPanel.Descendants<Button>(prompt).Single(button => Equals(button.Content, "确定"))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        return;
                    }
                    await Task.Delay(50);
                }
                throw new TimeoutException("未打开成员透明度窗口。");
            });
            await InvokeMenu(members, "设置透明度…");
            await await fillOpacity.Task;
            var adjusted = MapRegistry.Read().State.Combinations.Single(item => item.Id == created.Id);
            dialog.UpdateLayout();
            checks["右键单独保存透明度"] =
                adjusted.Members[0] == (configured with { Opacity = .4, Categories = adjusted.Members[0].Categories }) &&
                configured.Categories!.SequenceEqual(adjusted.Members[0].Categories!) &&
                adjusted.Members[1].Opacity == 1;
            checks["同步不透明度输入框且保留其他编辑"] =
                T10ManualField<TextBox>(dialog, "opacity").Text == "40" && categoryBox.Text == "未应用的编辑";
            checks["成员行显示更新后的不透明度"] =
                FavoritesPanel.Descendants<TextBlock>(members).Any(text => text.Text.StartsWith("不透明度 40%"));

            await RefreshMapRegistryAsync(GlobalSettingsService);
            for (int i = 0; i < 200 && !main.Map.IsReady; i++) await Task.Delay(100);
            var settings = GlobalSettingsService.Current;
            settings.MapLayerStack = new() { BaseSourceId = created.Id, BaseOpacity = .8 };
            settings.OfflineTerrain = new();
            settings.Terrain3D = new();
            settings.OsmRoads.Enabled = false;
            var web = FavoritesPanel.Descendants<WebView2>(window).First(view => view.Source?.Host == "hikingguide.local");
            await web.CoreWebView2.ExecuteScriptAsync("window.hikingGuideGeoDeskTest.camera([113.2644,23.1291],14);true");
            await main.Map.ApplyGlobalMapLayersAsync(true);
            for (int i = 0; i < 100; i++)
            {
                var state = JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(
                    "window.hikingGuideMountedTest.inspect()"));
                var sources = state.GetProperty("sources").EnumerateArray().ToDictionary(item => item.GetProperty("id").GetString()!);
                bool HasOpacity(Guid id, double expected) => sources.TryGetValue("mounted-base-" + id, out var entry) &&
                    entry.GetProperty("readyTiles").GetInt32() > 0 &&
                    Math.Abs(entry.GetProperty("opacity").GetDouble() - expected) < .00001;
                checks["GOL 和 MAP 成员分别用自己的透明度渲染"] = state.GetProperty("rendered").GetInt32() > 0 &&
                    HasOpacity(adjusted.Members[0].Id, .32) && HasOpacity(adjusted.Members[1].Id, .8);
                if (checks["GOL 和 MAP 成员分别用自己的透明度渲染"]) break;
                await Task.Delay(150);
            }
            await InvokeMenu(members, "移除");
            checks["右键移除更新成员列表"] = members.Items.Count == 1 &&
                MapRegistry.Read().State.Combinations.Single(item => item.Id == created.Id).Members.Length == 1;

            dialog.UpdateLayout();
            var settingsRow = ((Grid)dialog.Content).Children.OfType<WrapPanel>().Single();
            var controls = settingsRow.Children.OfType<Control>()
                .Concat(settingsRow.Children.OfType<StackPanel>().SelectMany(field => field.Children.OfType<Control>()))
                .Where(control => control.IsVisible).ToArray();
            double Center(FrameworkElement element, FrameworkElement relativeTo) =>
                element.TranslatePoint(new Point(0, element.ActualHeight / 2), relativeTo).Y;
            checks["成员设置整行按垂直中心对齐"] = controls.Length == 6 &&
                controls.All(control => Math.Abs(Center(control, settingsRow) - settingsRow.ActualHeight / 2) <= 1);
            checks["成员下拉框选中文字垂直居中"] = controls.OfType<ComboBox>().All(box =>
                FavoritesPanel.Descendants<ContentPresenter>(box)
                    .FirstOrDefault(presenter => Equals(presenter.Content, box.SelectionBoxItem)) is { } content &&
                Math.Abs(Center(content, box) - box.ActualHeight / 2) <= 2);

            await InvokeMenu(combinations, "重命名");
            editor = (TextBox)row.Content;
            editor.Text = firstName + "（已重命名）";
            await CaptureT10ClientAsync(dialog, Path.Combine(Path.GetDirectoryName(output)!, "inline-rename.png"));
            dialog.Close();
            checks["关闭时提交当前行的名称"] = MapRegistry.Read().State.Combinations.Single(item => item.Id == created.Id)
                .Name == firstName + "（已重命名）";
        }
        catch (Exception error) { failure = error.ToString(); }
        finally { if (dialog.IsVisible) dialog.Close(); }

        bool passed = failure is null && checks.Count == 21 && checks.Values.All(value => value);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { passed, checks, failure },
            new JsonSerializerOptions { WriteIndented = true }));
        return passed;

        static IEnumerable<string> MenuLabels(ListBox list) =>
            list.ContextMenu.Items.OfType<MenuItem>().Select(item => (string)item.Header);
    }

    private async Task<bool> RunMixedOnlineCombinationSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        string? failure = null;
        MapSourceManagerWindow? manager = null;
        try
        {
            for (int i = 0; i < 200 && !main.Map.IsReady; i++) await Task.Delay(100);
            if (!main.Map.IsReady) throw new TimeoutException("地图未初始化。");
            var settings = GlobalSettingsService.Current;
            var online = new HikingGuide.Core.Models.MapSourceDefinition
            {
                Name = "隔离测试在线图源", UrlTemplate = "https://combination-test.invalid/{z}/{x}/{y}.png",
                Headers = new() { ["X-Fixture"] = "expected" },
                Attribution = "隔离瓦片来源"
            };
            settings.MapSources.Add(online);
            var mapView = FavoritesPanel.Descendants<MapView>(window).Single();
            var bridge = mapView.BridgeForAutomation!;
            using var bitmap = new SkiaSharp.SKBitmap(256, 256);
            bitmap.Erase(new SkiaSharp.SKColor(96, 153, 190));
            using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            byte[] tile = png.ToArray();
            int requestsWithHeaders = 0;
            bridge.TileFetchForTest = (request, _) =>
            {
                if (request.RequestUri?.Host != "combination-test.invalid")
                    return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
                if (request.Headers.TryGetValues("X-Fixture", out var headers) && headers.Contains("expected"))
                    Interlocked.Increment(ref requestsWithHeaders);
                var content = new System.Net.Http.ByteArrayContent(tile);
                content.Headers.ContentType = new("image/png");
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
            };

            manager = new MapSourceManagerWindow(GlobalSettingsService, MapSourceTestService, MapSourceTemplateService) { Owner = window };
            manager.Show();
            await T10ManualLayoutAsync(manager);
            var entry = FavoritesPanel.Descendants<Button>(manager).Single(button =>
                button.IsVisible && Equals(button.Content, "地图组合管理…"));
            var open = Dispatcher.InvokeAsync(() => entry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            UnifiedMapWindow? opened = null;
            for (int i = 0; i < 100 && opened is null; i++)
            {
                await Task.Delay(50);
                opened = manager.OwnedWindows.OfType<UnifiedMapWindow>().FirstOrDefault(dialog => dialog.IsVisible);
            }
            var dialog = opened ?? throw new TimeoutException("未打开组合管理。");
            try
            {
                var formats = T10ManualField<ComboBox>(dialog, "formats");
                var files = T10ManualField<ListBox>(dialog, "files");
                checks["在线图源库入口直达在线来源"] = Equals(formats.SelectedItem, "在线图源") &&
                    files.Items.OfType<UnifiedMapFile>().Any(file => file.Id == online.Id && file.Format == UnifiedMapFormat.Online);
                Button ButtonNamed(string name) => FavoritesPanel.Descendants<Button>(dialog)
                    .Single(button => Equals(button.Content, name));
                void Click(string name)
                {
                    var button = ButtonNamed(name);
                    button.Focus();
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                var existing = MapRegistry.Read().State.Combinations.Select(item => item.Id).ToHashSet();
                Click("新建");
                files.SelectedItem = files.Items.OfType<UnifiedMapFile>().Single(file => file.Id == online.Id);
                Click("添加所选");
                formats.SelectedIndex = (int)UnifiedMapFormat.Map + 1;
                files.SelectedItem = files.Items.OfType<UnifiedMapFile>().Single(file => file.Name == "zhushou-net-cn221029");
                Click("添加所选");
                var combo = MapRegistry.Read().State.Combinations.Single(item => !existing.Contains(item.Id));
                var onlineMember = combo.Members.Single(member => member.Online);
                var offlineMember = combo.Members.Single(member => !member.Online);
                checks["新建组合同时保存在线引用和离线成员"] = onlineMember.FileId == online.Id &&
                    offlineMember.FileId != Guid.Empty;

                await RefreshMapRegistryAsync(GlobalSettingsService);
                var selectors = new[] { manager.BaseBox, manager.Overlay1Box, manager.Overlay2Box, mapView.BaseMapSourceBox };
                checks["地图管理及地图工具栏显示组合前缀"] = selectors.All(box =>
                    box.DisplayMemberPath == nameof(HikingGuide.Core.Models.MapSourceDefinition.SelectorName) &&
                    box.Items.OfType<HikingGuide.Core.Models.MapSourceDefinition>().Any(source =>
                        source.Id == combo.Id && source.SelectorName == "（组合）" + combo.Name));

                settings.MapLayerStack = new() { BaseSourceId = combo.Id };
                settings.OfflineTerrain = new();
                settings.Terrain3D = new();
                settings.OsmRoads.Enabled = false;
                var web = FavoritesPanel.Descendants<WebView2>(window).First(view => view.Source?.Host == "hikingguide.local");
                await web.CoreWebView2.ExecuteScriptAsync("window.hikingGuideGeoDeskTest.camera([113.2644,23.1291],14);true");
                await main.Map.ApplyGlobalMapLayersAsync(true);
                string raster = $"mounted-base-{onlineMember.Id}-raster";
                string vector = $"mounted-base-{offlineMember.Id}-xml-";
                async Task<bool> WaitOrder(bool rasterAbove)
                {
                    for (int i = 0; i < 120; i++)
                    {
                        var state = JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(
                            "window.hikingGuideMountedTest.inspect()"));
                        var order = state.GetProperty("order").EnumerateArray().Select(id => id.GetString()!).ToList();
                        var rasterIndex = order.IndexOf(raster);
                        var vectorIndices = order.Select((id, i) => (id, i)).Where(pair => pair.id.StartsWith(vector)).Select(pair => pair.i).ToArray();
                        if (rasterIndex >= 0 && vectorIndices.Length > 0 &&
                            vectorIndices.All(index => (rasterIndex > index) == rasterAbove) &&
                            state.GetProperty("sources").EnumerateArray().Count(source => source.GetProperty("readyTiles").GetInt32() > 0) == 2)
                            return true;
                        await Task.Delay(150);
                    }
                    return false;
                }

                checks["在线瓦片作底且离线轨迹显示在上"] = await WaitOrder(false);
                checks["组合在线瓦片经过原图源请求头"] = requestsWithHeaders > 0;
                var members = T10ManualField<ListBox>(dialog, "members");
                members.SelectedIndex = 1;
                Click("置顶");
                await RefreshMapRegistryAsync(GlobalSettingsService);
                await main.Map.ApplyGlobalMapLayersAsync();
                checks["置顶后的在线层盖在离线向量层上"] = await WaitOrder(true);

                online.Enabled = false;
                await RefreshMapRegistryAsync(GlobalSettingsService);
                await main.Map.ApplyGlobalMapLayersAsync(true);
                var remaining = await web.CoreWebView2.ExecuteScriptAsync("window.hikingGuideMountedTest.inspect().sources.map(s=>s.id)");
                checks["禁用在线图源后组合继续显示离线成员"] =
                    remaining.Contains(offlineMember.Id.ToString(), StringComparison.Ordinal) &&
                    !remaining.Contains(onlineMember.Id.ToString(), StringComparison.Ordinal);
            }
            finally
            {
                dialog.Close();
                await open.Task;
            }
        }
        catch (Exception error) { failure = error.ToString(); }
        finally { manager?.Close(); }
        bool passed = failure is null && checks.Count == 7 && checks.Values.All(result => result);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { passed, checks, failure },
            new JsonSerializerOptions { WriteIndented = true }));
        return passed;
    }

    private async Task<bool> RunUnifiedMapsMigrationAsync(MainWindow window,MainViewModel main,string output)
    {
        var checks=new Dictionary<string,bool>();
        var root=new ApplicationDataPaths().RootDirectory;
        var backup=Path.Combine(root,"g7-pre-migration");
        string? error=null;
        try
        {
            for(int i=0;i<240&&!main.Map.IsReady;i++)await Task.Delay(150);
            checks["重启后真实地图页面及当前版本"] = main.Map.IsReady && window.Title.Contains(SoftwareIdentity.DisplayVersion);
            checks["旧提供者清单原样保留"] = Directory.Exists(backup)&&new[]{"pbf-map-catalog.json","mapsforge-catalog.json","offline-mounts.json"}
                .Where(name=>File.Exists(Path.Combine(backup,name))).All(name=>File.Exists(Path.Combine(root,name))&&
                    (Path.GetFileName(output)=="Restart.json"||File.ReadAllBytes(Path.Combine(root,name)).SequenceEqual(File.ReadAllBytes(Path.Combine(backup,name)))));
            var current=GlobalSettingsService.Current;
            checks["地图图源 ID 无重复"] = current.MapSources.Select(source=>source.Id).Distinct().Count()==current.MapSources.Count;
            if(Path.GetFileName(output)=="Restart.json")
            {
                var saved=MapRegistry.Read();
                checks["重启恢复五个组合及中文名称"] = saved.State.Combinations.Length==5&&
                    saved.Files.Values.Count(file=>file.Name=="广州透明专题")==2;
                checks["重启恢复实际三槽源选择"] = saved.State.Combinations.Any(item=>item.Id==current.MapLayerStack?.BaseSourceId)&&
                    saved.State.Combinations.Any(item=>item.Id==current.MapLayerStack?.Overlay1SourceId);
            }
            else if(File.Exists(Path.Combine(backup,"settings.json")))
            {
                using var json=JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(backup,"settings.json")));
                var previous=json.RootElement.GetProperty("mapSources").EnumerateArray().Where(source =>
                    new[]{"geoDeskConfigurationId","mapsforgeConfigurationId","offlineCollectionId"}.Any(name=>
                        source.TryGetProperty(name,out var id)&&id.ValueKind==JsonValueKind.String));
                checks["已登记图源的旧 ID 和名称保留"] = previous.All(source=>current.MapSources.Any(item=>
                    item.Id==source.GetProperty("id").GetGuid()&&item.Name==source.GetProperty("name").GetString()));
                if(json.RootElement.TryGetProperty("mapLayerStack",out var layers)&&layers.ValueKind==JsonValueKind.Object)
                {
                    Guid? OldSlot(string name)=>layers.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetGuid():null;
                    checks["旧三个全局槽位选择保留"] = OldSlot("baseSourceId")==current.MapLayerStack?.BaseSourceId&&
                        OldSlot("overlay1SourceId")==current.MapLayerStack?.Overlay1SourceId&&OldSlot("overlay2SourceId")==current.MapLayerStack?.Overlay2SourceId;
                }
            }
        }
        catch(Exception issue){error=issue.ToString();}
        bool passed=checks.Count>=3&&checks.Values.All(value=>value)&&error is null;
        await File.WriteAllTextAsync(output,JsonSerializer.Serialize(new{Passed=passed,Checks=checks,Error=error},
            new JsonSerializerOptions{WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));
        return passed;
    }

    private async Task<bool> RunUnifiedMapsSmokeAsync(MainWindow window,MainViewModel main,string output)
    {
        var results=new Dictionary<string,bool>();
        var samples=new Dictionary<string,object>();
        string? failure=null;
        var directory=Path.GetDirectoryName(output)!;
        async Task Wait(Func<Task<bool>> check,string error)
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(50));
            try { while(!await check())await Task.Delay(200,timeout.Token); }
            catch(OperationCanceledException){throw new TimeoutException(error);}
        }
        try
        {
            await Wait(()=>Task.FromResult(main.Map.IsReady),"地图页面未准备就绪");
            results["真实窗口运行当前版本"] = window.Title.Contains(SoftwareIdentity.DisplayVersion);
            var original=GlobalSettingsService.Current.MapLayerStack;
            var initial=MapInventory!;
            var oldIds=GlobalSettingsService.Current.MapSources.Where(source=>source.IsLocalCollection&&!source.ManagedMountedFile)
                .ToDictionary(source=>source.Id,source=>source.Name);
            await RefreshMapRegistryAsync(GlobalSettingsService);
            results["旧源 ID、名称与三槽配置保持"]=Equals(original,GlobalSettingsService.Current.MapLayerStack)&&
                oldIds.All(pair=>GlobalSettingsService.Current.MapSources.Any(source=>source.Id==pair.Key&&source.Name==pair.Value))&&
                Directory.Exists(Path.Combine(new ApplicationDataPaths().RootDirectory,"g7-pre-migration"));

            var manager=new MapSourceManagerWindow(GlobalSettingsService,MapSourceTestService,MapSourceTemplateService){Owner=window};
            manager.Show();
            var tabs=T10ManualField<TabControl>(manager,"LibraryTabs");
            var input=Environment.GetEnvironmentVariable("HIKINGGUIDE_G6_MAPS")!;
            var raster=Directory.GetFiles(input,"22222*.pmtiles").Single();
            var webp=Path.Combine(input,"广东X.mbtiles");
            var xyz=Path.Combine(Environment.GetEnvironmentVariable("HIKINGGUIDE_G6_HOME")!,"实景 XYZ WebP");
            var vector=Path.Combine(Environment.GetEnvironmentVariable("HIKINGGUIDE_G6_VECTOR")!,"protomaps(vector)ODbL_firenze.pmtiles");
            var route=Directory.GetFiles(input,"环船*.pmtiles").Single();
            var removable=Path.Combine(directory,"移除后可恢复.pmtiles");
            File.Copy(raster,removable);
            var golCatalog=new PbfMapCatalog(Path.Combine(new ApplicationDataPaths().RootDirectory,"pbf-map-catalog.json"),new GeoDeskTool(GeoDeskTool.DefaultPath));
            var guangdong=golCatalog.Read().Sources.Single(file=>file.DisplayName=="guangdong");
            var guangxi=golCatalog.Read().Sources.Single(file=>file.DisplayName=="guangxi");
            var mapDirectory=Environment.GetEnvironmentVariable("HIKINGGUIDE_G5_MAPS")!;
            string mapPath=Directory.GetFiles(mapDirectory,"广东省(含港澳)*.map").Single();
            string gxPath=Directory.GetFiles(mapDirectory,"广西*.map").Single();
            var settings=GlobalSettingsService.Current;
            var tabsToVerify=new[]{("PBF矢量地图","01-PBF入口"),("MAP矢量地图","02-MAP入口"),("离线地图","03-离线地图入口")};
            Button? unified=null;
            foreach(var (header,capture) in tabsToVerify)
            {
                tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(tab=>Equals(tab.Header,header));
                await T10ManualLayoutAsync(manager);
                var tab=(TabItem)tabs.SelectedItem;
                var buttons=FavoritesPanel.Descendants<Button>((FrameworkElement)tab.Content).Where(button=>button.IsVisible).ToArray();
                unified=buttons.Single(button=>Equals(button.Content,"地图组合管理…"));
                results[header+"共用入口及修改名称"]=buttons.Any(button=>Equals(button.Content,"修改名称"))&&
                    !buttons.Any(button=>button.Content?.ToString()?.StartsWith("注册为")==true);
                if(header=="MAP矢量地图")
                {
                    var panel=T10ManualField<MapsforgePanel>(manager,"MapsforgePanel");
                    await panel.UpdateFilesAsync([mapPath,gxPath]);
                }
                if(header=="离线地图")
                {
                    var panel=T10ManualField<MountedMapsPanel>(manager,"MountedPanel");
                    await panel.ImportAsync([raster,webp,xyz,vector,route,removable]);
                }
                await CaptureT10ClientAsync(manager,Path.Combine(directory,capture+".png"));
            }
            var inventory=MapRegistry.Read();
            Guid Id(string path)=>inventory.Files.Values.Single(file=>file.Path.Equals(path,StringComparison.OrdinalIgnoreCase)).Id;
            var map=Id(mapPath); var gx=Id(gxPath); var pm=Id(raster); var mb=Id(webp); var xy=Id(xyz); var mvt=Id(vector); var routeId=Id(route);
            var direct=new[]{guangdong.Id,map,pm,mb,xy};
            results["GOL MAP PMTiles MBTiles XYZ 自动登记独立图源"]=direct.All(id=>
                settings.MapSources.Count(source=>source.Id==id&&source.ManagedMountedFile&&source.LocalAvailable)==1);
            var sourceIds=settings.MapSources.Select(source=>source.Id).ToArray();
            await RefreshMapRegistryAsync(GlobalSettingsService);
            results["重复同步无重复源"]=sourceIds.SequenceEqual(settings.MapSources.Select(source=>source.Id));
            var removableId=Id(removable);
            var savedSlots=settings.MapLayerStack;
            settings.MapLayerStack=new(){BaseSourceId=removableId};
            File.Move(removable,removable+".moved");
            try
            {
                await RefreshMapRegistryAsync(GlobalSettingsService);
                results["文件临时丢失保留图源与槽位选择"] = settings.MapSources.Single(source=>source.Id==removableId).LocalAvailable==false&&
                    settings.MapLayerStack?.BaseSourceId==removableId;
            }
            finally{File.Move(removable+".moved",removable);}
            await RefreshMapRegistryAsync(GlobalSettingsService);
            results["文件恢复重新可用且源 ID 保持"]=settings.MapSources.Single(source=>source.Id==removableId).LocalAvailable;
            settings.MapLayerStack=savedSlots;
            var beforeRename=MountedCatalog.Read().Sources.Single(file=>file.Id==mb);
            await RenameMountedMapAsync(GlobalSettingsService,mb,"广州透明专题");
            await RenameMountedMapAsync(GlobalSettingsService,pm,"广州透明专题");
            var names=MapRegistry.Read().Files;
            results["中文同名不同地图，路径指纹与 ID 保持"]=names[mb].Name==names[pm].Name&&names[mb].Path!=names[pm].Path&&
                MountedCatalog.Read().Sources.Single(file=>file.Id==mb).Fingerprint==beforeRename.Fingerprint&&
                settings.MapSources.Single(source=>source.Id==mb).Name=="广州透明专题";
            await CaptureT10ClientAsync(manager,Path.Combine(directory,"04-单文件图源自动登记.png"));

            UnifiedMapMember Member(Guid id,double opacity=1,UnifiedMapRole role=UnifiedMapRole.BaseMap) =>
                new(Guid.NewGuid(),id,Opacity:opacity,Role:role);
            UnifiedMapCombination Combination(string name,params UnifiedMapMember[] members)=>new(Guid.NewGuid(),name,members);
            var a=Combination("A 广东 GOL ＋ 广西 MAP",Member(gx,role:UnifiedMapRole.Supplement),Member(guangdong.Id));
            var b=Combination("B 广州透明 MBTiles ＋ PNG PMTiles",Member(mb,.53,UnifiedMapRole.Overlay),Member(pm));
            var c=Combination("C 广东 MAP ＋ GOL 道路专题",
                Member(guangdong.Id,role:UnifiedMapRole.Overlay) with {Categories=["道路"]},Member(map));
            var overrideTheme=VectorThemes.Themes.FirstOrDefault(theme=>theme.Name=="花间主题");
            var originalTheme=VectorThemes.GetBinding(guangdong.Id)?.ThemeId;
            if(overrideTheme is not null)c=c with{Members=[c.Members[0] with{ThemeId=overrideTheme.Id,Mode=overrideTheme.DefaultMode},c.Members[1]]};
            var d=Combination("D 佛罗伦萨矢量 PMTiles ＋ 广东透明 MBTiles",Member(mb,.5,UnifiedMapRole.Overlay),Member(mvt));
            var e=Combination("E 华南三格式",Member(mb,.35,UnifiedMapRole.Overlay),Member(map),Member(guangxi.Id,role:UnifiedMapRole.Supplement),Member(routeId,.8));
            var state=MapRegistry.Read().State;
            MapRegistry.Save(state with{Combinations=[a,b,c,d,e]});
            await RefreshMapRegistryAsync(GlobalSettingsService);
            results["五个含真实文件的组合持久化并自动登记"]=MapRegistry.Read().State.Combinations.Length==5&&
                new[]{a,b,c,d,e}.All(combo=>settings.MapSources.Count(source=>source.UnifiedCombinationId==combo.Id)==1);
            var pendingDialog=Dispatcher.InvokeAsync(async () =>
            {
                await Task.Delay(220);
                var dialog=manager.OwnedWindows.OfType<UnifiedMapWindow>().Single();
                await T10ManualLayoutAsync(dialog);
                await CaptureT10ClientAsync(dialog,Path.Combine(directory,"05-统一跨格式地图组合.png"));
                dialog.Close();
            },System.Windows.Threading.DispatcherPriority.Background);
            unified!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await await pendingDialog.Task;
            manager.Close();

            var web=FavoritesPanel.Descendants<WebView2>(window).First(item=>item.Source?.Host=="hikingguide.local");
            async Task<JsonElement> Js(string script)=>JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(script));
            Task<JsonElement> Inspect()=>Js("window.hikingGuideMountedTest.inspect()");
            async Task<bool> Loaded(params string[] prefixes)
            {
                var actual=(await Inspect()).GetProperty("sources").EnumerateArray().Where(source=>source.GetProperty("readyTiles").GetInt32()>0)
                    .Select(source=>source.GetProperty("id").GetString()!).ToArray();
                return prefixes.All(prefix=>actual.Any(id=>id.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)));
            }
            async Task View(double lon,double lat,double zoom,double pitch=0) =>
                _=await Js(FormattableString.Invariant($"window.hikingGuideGeoDeskTest.camera([{lon},{lat}],{zoom},{pitch},0);true"));
            async Task Capture(string name)
            {
                await Task.Delay(250);
                samples[name]=await Inspect();
                await CaptureT10ClientAsync(window,Path.Combine(directory,name+".png"));
            }
            settings.OsmRoads.Enabled=false;
            settings.OfflineTerrain=new();
            settings.Terrain3D=new();
            await View(113.293,23.185,15.5);
            settings.MapLayerStack=new(){BaseSourceId=b.Id,Overlay1SourceId=c.Id,Overlay1Visible=true,Overlay1Opacity=.6,
                Overlay2SourceId=xy,Overlay2Visible=true,Overlay2Opacity=.23};
            var started=Stopwatch.StartNew();
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await Wait(()=>Loaded("mounted-base-"+b.Members[0].Id,"mounted-base-"+b.Members[1].Id,"mounted-overlay1","mounted-overlay2"),"广州三槽未全部实绘");
            samples["广州三槽显示毫秒"]=started.ElapsedMilliseconds;
            results["广州三槽，透明栅格及跨格式 MAP/GOL 实绘"]=true;
            if(overrideTheme is not null)
            {
                var compiled=ResolveMemberTheme(c.Members[0], null);
                results["组合成员独立应用主题、继承项未被改写"]=compiled?.Name==overrideTheme.Name&&
                    VectorThemes.GetBinding(guangdong.Id)?.ThemeId==originalTheme;
            }
            await Capture("06-广州三槽混合与透明2D");
            await Js("window.hikingGuideMountedTest.rememberSources();true");
            b=b with { Members=b.Members.Reverse().Select(member=>member with{Opacity=.71}).ToArray() };
            var edited=MapRegistry.Read().State;
            MapRegistry.Save(edited with {Combinations=edited.Combinations.Select(combo=>combo.Id==b.Id?b:combo).ToArray()});
            await RefreshMapRegistryAsync(GlobalSettingsService);
            await main.Map.ApplyGlobalMapLayersAsync();
            await Wait(async()=> (await Inspect()).GetProperty("sources").EnumerateArray()
                .Where(source=>source.GetProperty("id").GetString()!.StartsWith("mounted-base")).All(source=>source.GetProperty("opacity").GetDouble()==.71),
                "组合不透明度未应用");
            results["重排和调整不透明度复用 MapLibre Source"]=(await Js("window.hikingGuideMountedTest.sourcesUnchanged()")).GetBoolean();
            await Capture("07-组合顺序及透明度修改后");
            var dem=DemCatalog.Databases.First(db=>db.Name.Contains("Fathom",StringComparison.OrdinalIgnoreCase));
            settings.OfflineTerrain=new(){DemDatabaseId=dem.Id,ContoursVisible=true,HillshadeVisible=true};
            settings.Terrain3D=new(){TerrainDemDatabaseId=dem.Id};
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await Wait(async()=> (await Js("window.hikingGuideGpuTest.inspect()")).TryGetProperty("tiles",out var tiles)&&tiles.GetInt32()>0,
                "组合与 2D GPU 动态等高线未同步");
            results["2D GPU 动态等高线与统一组合并存"]=true;
            settings.Terrain3D=settings.Terrain3D with{Enabled=true};
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await View(113.293,23.185,15.5,48);
            try
            {
                await Wait(async()=> (await Inspect()).GetProperty("terrain").GetBoolean()&&
                    (await Js("window.hikingGuideGpuTest.inspect()")).GetProperty("tiles").GetInt32()>0&&await Loaded("mounted-base"),
                    "组合未与真实 3D Terrain 和 GPU 等高线同屏");
            }
            catch(TimeoutException)
            {
                samples["3D未就绪诊断"]=new {Map=await Inspect(),Gpu=await Js("window.hikingGuideGpuTest.inspect()"),main.Map.MapStatusText};
                throw;
            }
            results["3D Terrain 与全局 GPU 动态等高线"]=true;
            await Capture("08-跨格式及GPU等高线3D");
            settings.Terrain3D=settings.Terrain3D with{Enabled=false};
            settings.OfflineTerrain=new();
            settings.MapLayerStack=new(){BaseSourceId=d.Id};
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await View(11.254,43.766,12.6);
            await Wait(()=>Loaded("mounted-base-"+d.Members[1].Id),"佛罗伦萨 PMTiles MVT 未绘制");
            results["跨区域组合在佛罗伦萨绘制实际矢量瓦片"]=true;
            await Capture("09-异地区组合矢量PMTiles");
            await View(113.293,23.185,15.5);
            await Wait(()=>Loaded("mounted-base-"+d.Members[0].Id),"广州 MBTiles 未绘制");
            results["同一组合在广州绘制实际透明 MBTiles"]=true;
            await Capture("10-异地区组合透明MBTiles");
            settings.MapLayerStack=new(){BaseSourceId=b.Id,Overlay1SourceId=c.Id,Overlay1Visible=true};
            await GlobalSettingsService.SaveAsync();
            samples["注册及迁移统计"]=new { OriginalFiles=initial.Files.Count, OldSources=oldIds.Count,
                CurrentFiles=MapRegistry.Read().Files.Count, CurrentSources=settings.MapSources.Count };
        }
        catch(Exception error){failure=error.ToString();}
        var passed=failure is null&&results.Count>=12&&results.Values.All(value=>value);
        await File.WriteAllTextAsync(output,JsonSerializer.Serialize(new {Passed=passed,Checks=results,Samples=samples,Error=failure},
            new JsonSerializerOptions {WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));
        return passed;
    }
}
