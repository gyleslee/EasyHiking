using System.IO;
using System.Text.Json;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Wpf;
using HikingGuide.App.ViewModels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace HikingGuide.App.LocalTracks;

internal sealed partial class LocalTrackPanel
{
    internal async Task CheckKmzReplacementAsync(string folder,TrackIndexSnapshot snapshot,string report,Dictionary<string,object?> checks)
    {
        for(int i=0;i<100 && _job is not null;i++) await Task.Delay(50);
        _refresh.Stop();
        _state.Roots=[folder];
        _state.Left=_state.Right=folder;
        _snapshot=snapshot;
        UpdateFolders();
        var inputs=new List<(string,HikingGuide.Application.TrackFiles.TrackImportResult)>();
        foreach(var row in snapshot.Files)
            inputs.Add((row.Name,await _main.LocalTrackFiles.ImportAsync(row.Path)));
        await ExportImagesAsync(snapshot.Files,report);
        checks["列表实际内容"]=new[]{_a,_b}.Select(grid=>grid.Items.Cast<TrackIndexRow>().Select(row=>new{row.Path,row.Bytes,row.Format}).ToArray()).ToArray();
        checks["两个列表立即显示KMZ"]=inputs.Count>0 &&
            new[]{_a,_b}.All(grid=>grid.Items.Count==inputs.Count && grid.Items.Cast<TrackIndexRow>()
                .All(row=>row.Format=="KMZ" && row.Bytes==new FileInfo(row.Path).Length));
        foreach(var (name,input) in inputs)
        {
            var path=Path.ChangeExtension(input.SourceFile!,".kmz");
            using var zip=System.IO.Compression.ZipFile.OpenRead(path);
            using var stream=zip.GetEntry("doc.kml")!.Open();
            var xml=System.Xml.Linq.XDocument.Load(stream);
            System.Xml.Linq.XNamespace kml="http://www.opengis.net/kml/2.2";
            var lines=xml.Descendants(kml+"LineString").ToArray();
            checks[name+"标准轨迹线"]=lines.Length>0 && lines.Sum(line=>line.Element(kml+"coordinates")!.Value
                .Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Length)==input.TrackPointCount;
            var read=await _main.LocalTrackFiles.ImportAsync(path);
            checks[name+"回读"]=read.IsSuccess && read.TrackPointCount==input.TrackPointCount &&
                read.TrackPointsWithTimestamp==input.TrackPointsWithTimestamp && read.TrackPointsWithElevation==input.TrackPointsWithElevation &&
                read.MediaAttachments.Count==1 && read.Waypoints.Count==1;
        }
        var scanned=await _index.ScanAsync([folder],new Progress<string>(),default);
        checks["重扫后只剩KMZ"]=scanned.Files.Length==inputs.Count && scanned.Files.All(row=>row.Format=="KMZ" && row.Error is null);
    }
    internal async Task ShowAutomationLibraryAsync(string root, TrackIndexSnapshot snapshot, string report,
        Dictionary<string, object?> checks)
    {
        _state.Roots = [root];
        _state.Left = root;
        var right = snapshot.Folders.FirstOrDefault(folder => folder.Direct > 0 && folder.Path != root);
        _state.Right = right?.Path ?? root;
        _snapshot = snapshot;
        UpdateFolders();
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
        checks["三栏可见"] = _folders.ActualWidth > 100 && _a.ActualWidth > 100 && _b.ActualWidth > 100;
        checks["两列表默认平分"] = Math.Abs(_a.ActualWidth - _b.ActualWidth) < 2;
        var leftViewport = FavoritesPanel.Descendants<ScrollViewer>(_a).First();
        var rightViewport = FavoritesPanel.Descendants<ScrollViewer>(_b).First();
        checks["两列表的数据可视宽度一致"] = Math.Abs(leftViewport.ViewportWidth - rightViewport.ViewportWidth) < 2;
        var initialColumns = Columns(_a).OrderBy(column => column.Index).ToArray();
        checks["两列表使用中间列表的默认列布局"] = initialColumns.Length == Fields.Length &&
            initialColumns.Zip(Fields).All(pair => pair.First.Header == pair.Second.Header &&
                Math.Abs(pair.First.Width - pair.Second.Width) < .01) &&
            initialColumns.Select(column => (column.Header, column.Width, column.Visible))
                .SequenceEqual(Columns(_b).OrderBy(column => column.Index).Select(column => (column.Header, column.Width, column.Visible)));
        checks["两表标题一致"] = _a.Columns.Select(column => column.Header).SequenceEqual(_b.Columns.Select(column => column.Header)) && _a.Columns.Count == Fields.Length + 1;
        checks["数值单元格使用空格分隔单位"] = _a.Columns.OfType<DataGridTextColumn>()
            .Where(column => Fields.Any(field => Equals(field.Header, column.Header) && field.Unit is not null))
            .Count(column => column.Binding is System.Windows.Data.Binding binding &&
                binding.Converter.Convert(12.5, typeof(string), binding.ConverterParameter,
                    System.Globalization.CultureInfo.InvariantCulture).ToString()?.Contains(' ') == true &&
                !column.Header.ToString()!.Contains('(')) == 8;
        checks["标题"] = _a.Columns.Select(column => column.Header).ToArray();
        checks["树真实路径"] = _folders.Items.Count == 1 && _folders.Items[0] is TreeViewItem { Tag: TrackFolder folder } && folder.Path == root;
        checks["右侧独立目录"] = _destination.SelectedItem is TrackFolder selected && selected.Path == _state.Right;
        if (_folders.Items[0] is TreeViewItem rootNode)
        {
            var wasExpanded = rootNode.IsExpanded;
            rootNode.IsExpanded = true;
            var nodes = VisibleFolders(_folders).Take(3).ToArray();
            if (nodes.Length == 3)
            {
                SelectFolder(nodes[0], ModifierKeys.None);
                SelectFolder(nodes[2], ModifierKeys.Control);
                checks["Ctrl 点选保留不相邻文件夹"] = SelectedFolders().Length == 2;
                SelectFolder(nodes[0], ModifierKeys.Shift);
                checks["Shift 选择可见范围"] = SelectedFolders().Length == 3;
                SelectFolder(nodes[0], ModifierKeys.None);
                _folderDragStart = nodes[0];
                SelectFolderDrag(nodes[2], deferView: true);
                checks["拖选过程中预览范围并保持当前列表"] =
                    SelectedFolders().Length == 3 && LocalTrackIndex.Paths.Equals(_state.Left, root);
                SelectFolderDrag(nodes[2], deferView: false);
                _folderDragStart = null;
                checks["结束拖选更新当前文件夹"] =
                    LocalTrackIndex.Paths.Equals(_state.Left, ((TrackFolder)nodes[2].Tag).Path);
                var folderMenu = FolderMenu();
                folderMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
                var actions = folderMenu.Items.OfType<MenuItem>().Where(item => item.IsEnabled)
                    .Select(item => item.Header as string).ToHashSet();
                checks["多选文件夹启用批量操作"] = actions.Contains("批量重命名…") &&
                    actions.Contains("复制文件夹路径") && actions.Contains("检测所选文件夹重复轨迹…") &&
                    actions.Contains("删除（移动到回收站）") && !actions.Contains("打开文件夹");
                await App.CaptureTrackPanelAsync(this, Path.Combine(report, "17-轨迹文件夹多选.png"));
                SelectFolder(nodes[0], ModifierKeys.None);
            }
            rootNode.IsExpanded = wasExpanded;
        }
        await App.CaptureTrackPanelAsync(this, Path.Combine(report, "02-三栏与左侧目录.png"));
        await App.CaptureTrackPanelAsync(this, Path.Combine(report, "04-两个列表表头-前段.png"));
        foreach (var grid in new[] { _a, _b })
        {
            var scroll = FavoritesPanel.Descendants<ScrollViewer>(grid).FirstOrDefault();
            if (scroll is not null) scroll.ScrollToHorizontalOffset(scroll.ScrollableWidth * .5);
        }
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
        await App.CaptureTrackPanelAsync(this, Path.Combine(report, "04-两个列表表头-中段.png"));
        foreach (var grid in new[] { _a, _b })
            FavoritesPanel.Descendants<ScrollViewer>(grid).FirstOrDefault()?.ScrollToRightEnd();
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
        await App.CaptureTrackPanelAsync(this, Path.Combine(report, "04-两个列表表头-后段.png"));
        foreach (var grid in new[] { _a, _b })
            FavoritesPanel.Descendants<ScrollViewer>(grid).FirstOrDefault()?.ScrollToLeftEnd();
        checks["左侧默认搜索全部挂载且右侧默认搜索当前文件夹"] = _leftSearch.Scope.SelectedIndex == 0 &&
            _rightSearch.Scope.SelectedIndex == 1;
        checks["右侧目录显示名称与路径"] = _destination.DisplayMemberPath == nameof(TrackFolder.DisplayPath);
        var row = snapshot.Files.First();
        _leftSearch.Input.Text = row.Name;
        UpdateLists(true, false);
        checks["全局搜索"] = _a.Items.OfType<TrackIndexRow>().Any(item => LocalTrackIndex.Paths.Equals(item.Path, row.Path));
        await App.CaptureTrackPanelAsync(this, Path.Combine(report, "07-全局搜索结果.png"));
        var leftCount = _a.Items.Count;
        _rightSearch.Input.Text = snapshot.Files.First(file => LocalTrackIndex.Paths.Equals(file.Folder, _state.Right)).Name;
        UpdateLists(false, true);
        checks["右侧搜索独立且限于所选文件夹"] = _b.Items.OfType<TrackIndexRow>().All(file => LocalTrackIndex.Paths.Equals(file.Folder, _state.Right)) &&
            _b.Items.OfType<TrackIndexRow>().Any() && _a.Items.Count == leftCount;
        await App.CaptureTrackPanelAsync(this, Path.Combine(report, "08-指定文件夹搜索.png"));
        _leftSearch.Input.Text = "";
        _rightSearch.Input.Text = "";
        _leftSearch.Stop();
        _rightSearch.Stop();
        UpdateLists(true, true);
        foreach (var track in _a.Items.OfType<TrackIndexRow>().Take(2)) _a.SelectedItems.Add(track);
        var menu = RowMenu(_a);
        var labels = menu.Items.OfType<MenuItem>().Select(item => item.Header as string).ToArray();
        checks["轨迹右键菜单改名及精简"] = labels.Contains("导入到当前项目") && labels.Contains("导入到项目...") &&
            labels.Contains("打开所在文件夹") && !labels.Intersect(["地图定位", "预览轨迹", "清除轨迹预览", "属性"]).Any();
        await CaptureMenuAsync(_a, menu, Path.Combine(report, "09-轨迹右键操作.png"));
        await CaptureMenuAsync(_folders, FolderMenu(), Path.Combine(report, "11-文件夹右键操作.png"));
    }

    private async Task CaptureMenuAsync(FrameworkElement target, ContextMenu menu, string path)
    {
        menu.PlacementTarget = target;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Center;
        menu.IsOpen = true;
        try
        {
            await Dispatcher.InvokeAsync(menu.UpdateLayout, DispatcherPriority.Render);
            if (menu.ActualWidth > 10) await App.CaptureTrackPanelAsync(menu, path);
        }
        finally { menu.IsOpen = false; }
    }

    internal void SelectSingleAutomationTrack(string root, TrackIndexSnapshot snapshot)
    {
        _state.Roots = [root];
        _state.Left = _state.Right = root;
        _snapshot = snapshot;
        UpdateFolders();
        _a.SelectedItem = _a.Items.OfType<TrackIndexRow>().Single(row => row.Stats?.Points > 1);
    }

    internal Task PreviewAutomationTrackAsync(TrackIndexSnapshot snapshot) =>
        PreviewAsync([snapshot.Files.First(row => row.Stats?.Points > 1)]);

    internal async Task CheckTrackVisibilityAutomationAsync(MainWindow window, WebView2 web, string root,
        Dictionary<string, object?> checks)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "轨迹显示验收")).FullName;
        for (var i = 1; i <= 3; i++)
        {
            var lat = (24.20 + .002 * i).ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(Path.Combine(folder, $"验收轨迹{i}.gpx"),
                $"""
                <gpx version="1.1" xmlns="http://www.topografix.com/GPX/1/1" creator="EasyHiking">
                  <trk><name>验收轨迹{i}</name><trkseg><trkpt lat="{lat}" lon="113.200"/><trkpt lat="{lat}" lon="113.208"/></trkseg></trk>
                </gpx>
                """);
        }
        var tabs = (TabControl)window.FindName("BottomTabs");
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => ReferenceEquals(tab.Content, this));
        var fixture = await Task.Run(() => _index.ScanAsync([folder], new Progress<string>(), default));
        _snapshot = fixture;
        _state.Roots = [folder];
        _state.Left = _state.Right = folder;
        _leftSearch.Input.Clear(); _rightSearch.Input.Clear();
        if (window.FindName("WindowPanels") is Grid mainLayout && mainLayout.RowDefinitions.Count > 3)
            mainLayout.RowDefinitions[3].Height = new GridLength(330);
        _a.EnableRowVirtualization = _b.EnableRowVirtualization = false;
        UpdateFolders();
        window.UpdateLayout();
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
        var rows = _a.Items.OfType<TrackIndexRow>().Where(row => row.Stats?.Points > 1).ToArray();
        if (rows.Length != 3) throw new IOException("可用的验收轨迹不足三条。");
        var ids = rows.Select(row => MapViewModel.LocalTrackMapId(row.Path).ToString("D")).ToArray();
        async Task<JsonElement> State() => JsonSerializer.Deserialize<JsonElement>(
            await web.ExecuteScriptAsync("window.hikingGuideLocalTrackTest.inspect()"));
        async Task<bool> Wait(Func<JsonElement, bool> test)
        {
            for (var i = 0; i < 50; i++)
            {
                if (test(await State())) return true;
                await Task.Delay(60);
            }
            return false;
        }
        static HashSet<string?> Tracks(JsonElement state) => state.GetProperty("lines").EnumerateArray()
            .Select(line => line.GetProperty("properties").GetProperty("trackId").GetString()).ToHashSet();
        static HashSet<string?> Picked(JsonElement state) => state.GetProperty("selected").EnumerateArray()
            .Select(value => value.GetString()).ToHashSet();
        static MenuItem Item(ContextMenu menu, string label) => menu.Items.OfType<MenuItem>()
            .Single(item => Equals(item.Header, label));

        checks["显示勾选列固定在两个列表最前方"] =
            _a.Columns[0].DisplayIndex == 0 && _b.Columns[0].DisplayIndex == 0 && _a.FrozenColumnCount >= 1;
        await SetTrackVisibilityAsync([rows[0],rows[1]],true,false);
        var savedPaths = LoadState().ShownPaths;
        _remembered.Clear();
        _visibleTracks.Clear();
        foreach(var row in rows) row.ShownOnMap=false;
        _remembered.UnionWith(savedPaths);
        await RefreshMountedTrackRowsAsync();
        checks["从面板设置恢复勾选及地图显示"] = rows[0].ShownOnMap && rows[1].ShownOnMap && !rows[2].ShownOnMap &&
            await Wait(state => Tracks(state).SetEquals(ids.Take(2)));
        await SetTrackVisibilityAsync(rows,false,false);
        checks["隐藏后清除显示记忆"] = LoadState().ShownPaths.Length==0;
        var originalWidth = _a.Columns[0].Width.Value;
        _b.Columns[0].Width = 68;
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        SaveState();
        checks["首列允许调整宽度并同步保存"] = _a.Columns[0].CanUserResize && _b.Columns[0].CanUserResize &&
            _a.Columns[0].Width.Value == 68 && LoadState().VisibilityColumnWidth == 68;
        _b.Columns[0].Width = originalWidth;
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        _a.UnselectAll();
        await ClearPreviewAsync();
        _a.SelectedItem = rows[0];
        checks["点选未勾选文件仍以选中样式预览"] =
            !rows[0].ShownOnMap && await Wait(state => Tracks(state).Contains(ids[0]) && Picked(state).SetEquals([ids[0]]));
        await web.ExecuteScriptAsync("window.hikingGuideOfflineTest.click(113,23)");
        checks["点击地图空白处取消未勾选轨迹预览"] = await Wait(state => Tracks(state).Count == 0 && Picked(state).Count == 0);

        var foreground = FavoritesPanel.MouseProbe.GetForegroundWindow();
        FavoritesPanel.MouseProbe.GetCursorPos(out var previousCursor);
        var topmost = window.Topmost;
        try
        {
            window.Topmost = true;
            window.Activate();
            FavoritesPanel.MouseProbe.SetForegroundWindow(new WindowInteropHelper(window).Handle);
            await Task.Delay(250);
            foreach (var grid in new[] { _a, _b })
            {
                grid.SelectedItems.Clear();
                grid.ScrollIntoView(rows[2], grid.Columns[1]);
                await Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
                await Task.Delay(120);
                var first = grid.ItemContainerGenerator.ContainerFromIndex(grid.Items.IndexOf(rows[0])) as DataGridRow;
                var last = grid.ItemContainerGenerator.ContainerFromIndex(grid.Items.IndexOf(rows[2])) as DataGridRow;
                if (first is null || last is null)
                    throw new IOException($"鼠标拖选测试无法读取列表行。行数 {grid.Items.Count}，高度 {grid.ActualHeight}，可见 {grid.IsVisible}。");
                var x = Math.Min(134, first.ActualWidth - 4);
                var start = first.PointToScreen(new Point(x, first.ActualHeight / 2));
                var end = last.PointToScreen(new Point(x, last.ActualHeight / 2));
                FavoritesPanel.MouseProbe.SetCursorPos((int)start.X, (int)start.Y);
                await Task.Delay(70);
                FavoritesPanel.MouseProbe.mouse_event(2, 0, 0, 0, UIntPtr.Zero);
                for (var step = 1; step <= 4; step++)
                {
                    FavoritesPanel.MouseProbe.SetCursorPos((int)end.X, (int)(start.Y + (end.Y - start.Y) * step / 4));
                    await Task.Delay(60);
                }
                FavoritesPanel.MouseProbe.mouse_event(4, 0, 0, 0, UIntPtr.Zero);
                await Task.Delay(100);
                checks[grid == _a ? "实体鼠标左列表连续拖选范围" : "实体鼠标右列表连续拖选范围"] =
                    Selection(grid).Contains(rows[0]) && Selection(grid).Contains(rows[2]) &&
                    Selection(grid).Length == Math.Abs(grid.Items.IndexOf(rows[0]) - grid.Items.IndexOf(rows[2])) + 1;
                checks[grid == _a ? "左拖选行索引" : "右拖选行索引"] =
                    new { Start = grid.Items.IndexOf(rows[0]), End = grid.Items.IndexOf(rows[2]),
                        Selected = Selection(grid).Select(row => grid.Items.IndexOf(row)).ToArray() };
            }
        }
        finally
        {
            FavoritesPanel.MouseProbe.mouse_event(4, 0, 0, 0, UIntPtr.Zero);
            FavoritesPanel.MouseProbe.SetCursorPos(previousCursor.X, previousCursor.Y);
            window.Topmost = topmost;
            if (foreground != IntPtr.Zero) FavoritesPanel.MouseProbe.SetForegroundWindow(foreground);
        }
        _a.SelectedItems.Clear();
        _a.SelectedItems.Add(rows[0]); _a.SelectedItems.Add(rows[1]);
        Item(RowMenu(_a), "在地图上显示").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        checks["批量显示同步两个列表勾选"] = await Wait(state => Tracks(state).IsSupersetOf([ids[0], ids[1]])) &&
            rows[0].ShownOnMap && rows[1].ShownOnMap &&
            _b.Items.OfType<TrackIndexRow>().Count(row => row.ShownOnMap) == 2;

        _a.UnselectAll();
        _a.SelectedItems.Add(rows[2]);
        checks["改选后保留已勾选轨迹及统一普通样式"] = await Wait(state =>
            Tracks(state).SetEquals(ids) && Picked(state).SetEquals([ids[2]]) &&
            state.GetProperty("color").GetString() == "#146d89");
        await web.ExecuteScriptAsync("window.hikingGuideOfflineTest.click(113,23)");
        checks["点击地图空白处保留勾选轨迹并恢复一般样式"] = await Wait(state =>
            Tracks(state).SetEquals([ids[0], ids[1]]) && Picked(state).Count == 0);
        _rightSearch.Input.Text = "不存在的名称";
        LocateRightRow(rows[1]);
        checks["地图定位右侧轨迹"] = Equals(_b.SelectedItem, rows[1]) && _rightSearch.Input.Text.Length == 0;
        await PreviewAsync([rows[2]], _a, fit: false);
        checks["选中轨迹属性"] = _main.DisplayedProperties.First().Value == rows[2].Name &&
            _main.DisplayedProperties.Any(p => p.Name == "GPS 下降" && p.Value == "—");
        await Wait(state => Picked(state).SetEquals([ids[2]]));
        var selectionState = await State();
        checks["改选后地图状态"] = new { Lines = Tracks(selectionState).ToArray(),
            Picked = Picked(selectionState).ToArray(), Expected = ids, Color = selectionState.GetProperty("color"),
            RowsSelected = Selection(_a).Select(row => row.Name).ToArray() };
        var clicked = await web.ExecuteScriptAsync($$"""
            (()=>{const m=window.hikingGuideLocalTrackTest;
            const line=m.inspect().lines.find(f=>f.properties.trackId==='{{ids[0]}}');
            if(!line)return false;const [a,b]=line.geometry.coordinates;
            window.hikingGuide3DTest.at([(a[0]+b[0])/2,(a[1]+b[1])/2],16);return true;})()
            """);
        await Task.Delay(500);
        if (clicked == "true")
        {
            await web.ExecuteScriptAsync($"window.hikingGuideLocalTrackTest.hit('{ids[0]}')");
            checks["地图点击切换高亮样式"] = await Wait(state => Picked(state).SetEquals([ids[0]]));
            await web.ExecuteScriptAsync($"window.hikingGuideLocalTrackTest.hit('{ids[0]}',true)");
            for (var i = 0; i < 15 && _localMapMenu is null; i++) await Task.Delay(60);
            var commands = _localMapMenu?.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).ToArray() ?? [];
            checks["地图右键显示项目导入和回收入口"] = commands.SequenceEqual(
                ["导入到当前项目", "导入到项目...", "删除轨迹（移动到回收站）"]);
            if (_localMapMenu is { } mapMenu) mapMenu.IsOpen = false;
        }
        else checks["地图点击切换高亮样式"] = false;
        _b.UnselectAll();
        _b.SelectedItems.Add(rows[0]);
        Item(RowMenu(_b), "在地图上隐藏").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        checks["右键隐藏同步勾选且保留其它轨迹"] = await Wait(state =>
            !Tracks(state).Contains(ids[0]) && Tracks(state).Contains(ids[1])) && !rows[0].ShownOnMap && rows[1].ShownOnMap;
        checks["隐藏后地图状态"] = new { Lines = Tracks(await State()).ToArray(),
            Checked = rows.Select(row => row.ShownOnMap).ToArray(), RowsSelected = Selection(_b).Select(row => row.Name).ToArray() };
        _a.ScrollIntoView(rows[0], _a.Columns[0]);
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
        if (_a.ItemContainerGenerator.ContainerFromItem(rows[0]) is DataGridRow checkboxRow &&
            FavoritesPanel.Descendants<CheckBox>(checkboxRow).FirstOrDefault() is { } checkbox)
        {
            checkbox.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            checks["列表勾选框可直接显示轨迹"] = await Wait(state => Tracks(state).Contains(ids[0])) && rows[0].ShownOnMap;
            checkbox.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            checks["列表取消勾选直接隐藏轨迹"] = await Wait(state => !Tracks(state).Contains(ids[0])) && !rows[0].ShownOnMap;
        }
        else checks["列表显示列有可操作勾选框"] = false;
        var originalMode = _main.Map.MarkerDisplayMode;
        try
        {
            _main.Map.MarkerDisplayMode = originalMode == 0 ? 3 : 0;
            checks["轨迹管理标注遵循全局显示方式"] = await Wait(state =>
                state.GetProperty("markerMode").GetInt32() == _main.Map.MarkerDisplayMode);
        }
        finally { _main.Map.MarkerDisplayMode = originalMode; }
        await SetTrackVisibilityAsync(rows, false, fit: false);
        await ClearPreviewAsync();
    }

    internal async Task CaptureAutomationLayoutAsync(string report, Dictionary<string, object?> checks)
    {
        _layout.ColumnDefinitions[0].Width = new GridLength(240);
        _layout.ColumnDefinitions[2].Width = new GridLength(2, GridUnitType.Star);
        _layout.ColumnDefinitions[4].Width = new GridLength(1, GridUnitType.Star);
        var reset = FavoritesPanel.Descendants<Button>(this).Single(button => Equals(button.Content, "恢复默认格局"));
        reset.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
        checks["恢复默认格局保留窄左栏并平分剩余宽度"] =
            Math.Abs(_layout.ColumnDefinitions[0].ActualWidth - DefaultFolderWidth) < 1 &&
            Math.Abs(_a.ActualWidth - _b.ActualWidth) < 2;

        var aDistance = _a.Columns.Single(column => Equals(column.Header, "距离"));
        var bDistance = _b.Columns.Single(column => Equals(column.Header, "距离"));
        aDistance.Width = new DataGridLength(112);
        aDistance.DisplayIndex = 3;
        aDistance.Visibility = Visibility.Collapsed;
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
        checks["中间列调整同步到右侧"] = bDistance.Width.Value == 112 && bDistance.DisplayIndex == 3 &&
            bDistance.Visibility == Visibility.Collapsed;
        bDistance.Width = new DataGridLength(104);
        bDistance.DisplayIndex = 4;
        bDistance.Visibility = Visibility.Visible;
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
        checks["右侧列调整同步到中间"] = aDistance.Width.Value == 104 && aDistance.DisplayIndex == 4 &&
            aDistance.Visibility == Visibility.Visible;
        SaveState();
        var reloaded = LoadState();
        checks["同步后的列设置持久化"] = new[] { reloaded.A, reloaded.B }.All(columns =>
            columns.Any(column => column.Header == "距离" && column.Index == 3 && column.Width == 104 && column.Visible));
        await App.CaptureTrackPanelAsync(this, Path.Combine(report, "05-调整列宽和列序.png"));
        _destination.IsDropDownOpen = true;
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
        if (_destination.Template.FindName("PART_Popup", _destination) is System.Windows.Controls.Primitives.Popup { Child: FrameworkElement drop })
            await App.CaptureTrackPanelAsync(drop, Path.Combine(report, "06-右侧目录下拉列表.png"));
        _destination.IsDropDownOpen = false;
    }

    internal async Task CheckAutomationDuplicatesAsync(TrackIndexSnapshot snapshot, string report, Dictionary<string, object?> checks)
    {
        var result = await FindDuplicatesAsync(snapshot.Files, snapshot.Files, true, default);
        checks["真实副本 SHA-256 重复识别"] = result.Results.Count > 0;
        var similar = await FindDuplicatesAsync(snapshot.Files, snapshot.Files, false, default);
        checks["真实副本几何识别"] = similar.Results.Any(match => match.Score >= .9);
        if (result.Results.Count == 0) return;
        var list = new ListBox { MinWidth = 620, MaxHeight = 420, ItemsSource = result.Results,
            DisplayMemberPath = nameof(DuplicateMatch.Label) };
        var window = Dialog("相同文件", list);
        window.Show();
        try { await App.CaptureTrackPanelAsync(list, Path.Combine(report, "13-重复轨迹结果.png")); }
        finally { window.Close(); }
    }
}
