using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace HikingGuide.App.LocalTracks;

internal sealed partial class LocalTrackPanel
{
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
        checks["两表标题一致"] = _a.Columns.Select(column => column.Header).SequenceEqual(_b.Columns.Select(column => column.Header)) && _a.Columns.Count == 17;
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
            columns.Any(column => column.Header == "距离" && column.Index == 4 && column.Width == 104 && column.Visible));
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
