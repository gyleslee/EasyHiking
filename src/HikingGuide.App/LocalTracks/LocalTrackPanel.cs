using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HikingGuide.App.ViewModels;
using HikingGuide.Application.Projects;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Win32;

namespace HikingGuide.App.LocalTracks;

internal sealed partial class LocalTrackPanel : UserControl, IDisposable
{
    private const double DefaultFolderWidth = 168.2;
    private sealed record ColumnState(string Header, int Index, double Width, bool Visible, ListSortDirection? Sort);
    private const double DefaultVisibilityWidth = 42;

    private sealed class PanelState
    {
        public double VisibilityColumnWidth { get; set; } = DefaultVisibilityWidth;
        public string[] ShownPaths { get; set; } = [];
        public List<string> Roots { get; set; } = [];
        public List<string> Expanded { get; set; } = [];
        public string? Left { get; set; }
        public string? Right { get; set; }
        public double[] Widths { get; set; } = [DefaultFolderWidth, 1, 1];
        public bool SplitWidthsAdjusted { get; set; }
        public bool UsesEqualWidthDefaults { get; set; }
        public ColumnState[] A { get; set; } = [];
        public ColumnState[] B { get; set; } = [];
    }

    private readonly MainViewModel _main;
    private readonly LocalTrackIndex _index;
    private readonly string _stateFile;
    private readonly PanelState _state;
    private readonly Grid _layout = new();
    private readonly TreeView _folders = new() { AllowDrop = true };
    private readonly ComboBox _destination = new() { DisplayMemberPath = nameof(TrackFolder.DisplayPath),
        IsTextSearchEnabled = true, Width = 96, VerticalContentAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 7, 2) };
    private readonly TrackSearchControls _leftSearch = new(0);
    private readonly TrackSearchControls _rightSearch = new(1);
    private readonly DataGrid _a = CreateGrid();
    private readonly DataGrid _b = CreateGrid();
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _periodic = new() { Interval = TimeSpan.FromMinutes(2) };
    private readonly List<FileSystemWatcher> _watchers = [];
    private TrackIndexSnapshot _snapshot = new([], [], [], 0, 0);
    private event Action? _indexUpdated;
    private ILookup<string, TrackFolder> _children = Array.Empty<TrackFolder>().ToLookup(folder => folder.Path);
    private CancellationTokenSource? _job;
    private CancellationTokenSource? _preview;
    private readonly HashSet<string> _selectedFolderPaths = new(LocalTrackIndex.Paths);
    private string? _folderAnchor;
    private bool _selectingFolders;
    private TreeViewItem? _folderDragStart;
    private TreeViewItem? _folderDragEnd;
    private Point _folderPressPoint;
    private HashSet<string>? _folderDragBase;
    private bool _needsScan;
    private bool _updating;
    private bool _disposed;

    internal LocalTrackPanel(MainViewModel main)
    {
        _main = main;
        var root = Path.Combine(new ApplicationDataPaths().RootDirectory, "LocalTrackLibrary");
        _stateFile = Path.Combine(root, "panel.json");
        _index = new LocalTrackIndex(main.LocalTrackFiles, Path.Combine(root, "index.json"));
        _state = LoadState();
        _remembered.UnionWith((_state.ShownPaths ?? []).Where(Path.IsPathFullyQualified));
        _state.Roots = _state.Roots.Distinct(LocalTrackIndex.Paths).ToList();
        if (!_state.UsesEqualWidthDefaults)
        {
            _state.Widths = [DefaultFolderWidth, 1, 1];
            _state.SplitWidthsAdjusted = false;
            _state.UsesEqualWidthDefaults = true;
        }
        BuildLayout();
        RestoreColumns(_a, _state.A);
        RestoreColumns(_b, _state.B);
        if (double.IsFinite(_state.VisibilityColumnWidth))
            _a.Columns[0].Width = Math.Clamp(_state.VisibilityColumnWidth, 28, 300);
        CopyColumnLayout(_a, _b);
        _refresh.Tick += (_, _) => { _refresh.Stop(); StartScan(); };
        _periodic.Tick += (_, _) => { if (_state.Roots.Count != 0) QueueScan(); };
        _periodic.Start();
        _leftSearch.Bind(() => UpdateLists(left: true, right: false));
        _rightSearch.Bind(() => UpdateLists(left: false, right: true));
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || _job is null) return;
            _job.Cancel();
            e.Handled = true;
        };
        _folders.SelectedItemChanged += (_, _) =>
        {
            if (!_updating && !_selectingFolders && _folders.SelectedItem is TreeViewItem { Tag: TrackFolder } node)
                SelectFolder(node, ModifierKeys.None);
        };
        _destination.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            _state.Right = (_destination.SelectedItem as TrackFolder)?.Path;
            SaveState();
            UpdateLists(left: false, right: true);
        };
        _folders.PreviewMouseLeftButtonDown += (_, e) =>
        {
            var target = e.OriginalSource as DependencyObject;
            if (Ancestor<ToggleButton>(target) is not null ||
                Ancestor<TreeViewItem>(target) is not { Tag: TrackFolder } node) return;
            if (e.ClickCount == 2 && node.HasItems)
            {
                node.IsExpanded = !node.IsExpanded;
                e.Handled = true;
                return;
            }
            _folderDragBase = Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
                ? new HashSet<string>(_selectedFolderPaths, LocalTrackIndex.Paths) : null;
            SelectFolder(node, Keyboard.Modifiers);
            if (_folders.CaptureMouse())
            {
                _folderDragStart = node;
                _folderPressPoint = e.GetPosition(_folders);
            }
            e.Handled = true;
        };
        _folders.PreviewMouseMove += (_, e) =>
        {
            if (_folderDragStart is null || e.LeftButton != MouseButtonState.Pressed) return;
            var point = e.GetPosition(_folders);
            if (_folderDragEnd is null &&
                Math.Abs(point.X - _folderPressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(point.Y - _folderPressPoint.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            var scroll = FavoritesPanel.Descendants<ScrollViewer>(_folders).FirstOrDefault();
            if (point.Y < 10) scroll?.LineUp();
            else if (point.Y > _folders.ActualHeight - 20) scroll?.LineDown();
            var visiblePoint = new Point(_folderPressPoint.X, Math.Clamp(point.Y, 0, Math.Max(0, _folders.ActualHeight - 20)));
            if (Ancestor<TreeViewItem>(_folders.InputHitTest(visiblePoint) as DependencyObject) is not { Tag: TrackFolder } node ||
                ReferenceEquals(node, _folderDragEnd)) return;
            _folderDragEnd = node;
            SelectFolderDrag(node, deferView: true);
        };
        _folders.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (_folderDragEnd is { } node) SelectFolderDrag(node, deferView: false);
            if (_folders.IsMouseCaptured) _folders.ReleaseMouseCapture();
        };
        _folders.LostMouseCapture += (_, _) =>
        {
            _folderDragStart = _folderDragEnd = null;
            _folderDragBase = null;
        };
        _folders.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (Ancestor<TreeViewItem>(e.OriginalSource as DependencyObject) is { Tag: TrackFolder folder } node &&
                !_selectedFolderPaths.Contains(folder.Path))
                SelectFolder(node, ModifierKeys.None);
        };
        _folders.ContextMenu = FolderMenu();
        _folders.DragOver += (_, e) => UpdateDragEffect(e, FolderAt(e));
        _folders.Drop += async (_, e) => await DropAsync(e, FolderAt(e));
        BindGrid(_a);
        BindGrid(_b);
        _columnSave.Tick += (_, _) => { _columnSave.Stop(); SaveState(); };
        _rowDragTimer.Tick += (_, _) => UpdateRowDrag();
        IsVisibleChanged += (_, _) => { if (!IsVisible) _ = ClearPreviewAsync(); };
        _main.Map.LocalTrackPicked += OnLocalTrackPicked;
        _main.Map.PropertyChanged += OnLocalMapPropertyChanged;
        ResetWatchers();
        QueueScan();
    }

    private void BuildLayout()
    {
        var weights = _state.Widths.Length == 3 && _state.Widths.All(value => double.IsFinite(value) && value > 0)
            ? _state.Widths : [DefaultFolderWidth, 1d, 1d];
        var folderWidth = weights[0] >= 130 ? Math.Min(weights[0], 500) : DefaultFolderWidth;
        for (var i = 0; i < 5; i++)
            _layout.ColumnDefinitions.Add(i % 2 == 0
                ? new ColumnDefinition { Width = i == 0 ? new GridLength(folderWidth) :
                    new GridLength(_state.SplitWidthsAdjusted ? weights[i / 2] : 1, GridUnitType.Star), MinWidth = i == 0 ? 130 : 145 }
                : new ColumnDefinition { Width = new GridLength(5) });
        for (var i = 1; i <= 3; i += 2)
        {
            var splitter = new GridSplitter { Width = 5, HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch, ResizeDirection = GridResizeDirection.Columns,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext };
            splitter.DragCompleted += (_, _) => { _state.SplitWidthsAdjusted = true; UpdateLayout(); SaveState(); };
            Grid.SetColumn(splitter, i); _layout.Children.Add(splitter);
        }
        var folderControls = new WrapPanel();
        folderControls.Children.Add(Button("新建", async () => await NewFolderAsync()));
        folderControls.Children.Add(Button("挂载", () => { Mount(); return Task.CompletedTask; }));
        folderControls.Children.Add(new TextBlock { Text = "轨迹文件夹", FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 0, 3) });
        ScrollViewer.SetHorizontalScrollBarVisibility(_folders, ScrollBarVisibility.Auto);
        var leftControls = new WrapPanel();
        _leftSearch.AddTo(leftControls, "搜索左侧轨迹");
        var rightControls = new WrapPanel();
        _destination.SetBinding(ToolTipProperty, new Binding("SelectedItem.DisplayPath") { Source = _destination });
        var folderPicker = new StackPanel { Orientation = Orientation.Horizontal };
        folderPicker.Children.Add(new Label { Content = "轨迹文件夹：", Target = _destination,
            Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center });
        folderPicker.Children.Add(_destination);
        rightControls.Children.Add(folderPicker);
        _rightSearch.AddTo(rightControls, "搜索右侧轨迹");
        var rightToolbar = new DockPanel();
        var resetLayout = Button("恢复默认格局", () => { ResetRegionWidths(); return Task.CompletedTask; });
        resetLayout.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(resetLayout, Dock.Right);
        rightToolbar.Children.Add(resetLayout);
        rightToolbar.Children.Add(rightControls);
        AddRegion(0, folderControls, _folders);
        AddRegion(2, leftControls, _a);
        AddRegion(4, rightToolbar, _b);
        Grid.SetIsSharedSizeScope(_layout, true);
        _layout.Margin = new Thickness(7, 4, 7, 5);
        Content = _layout;
    }

    private void ResetRegionWidths()
    {
        _state.Widths = [DefaultFolderWidth, 1, 1];
        _state.SplitWidthsAdjusted = false;
        _layout.ColumnDefinitions[0].Width = new GridLength(DefaultFolderWidth);
        _layout.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
        _layout.ColumnDefinitions[4].Width = new GridLength(1, GridUnitType.Star);
        SaveState();
    }

    private void AddRegion(int column, FrameworkElement header, UIElement body)
    {
        var box = new Grid { Margin = new Thickness(3, 0, 3, 0) };
        header.MinHeight = 25;
        header.Margin = new Thickness(0, 0, 0, 3);
        box.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, SharedSizeGroup = "TrackToolbar" });
        box.RowDefinitions.Add(new RowDefinition());
        Grid.SetRow(body, 1);
        box.Children.Add(header);
        box.Children.Add(body);
        Grid.SetColumn(box, column); _layout.Children.Add(box);
    }

    private static Button Button(string text, Func<Task> action)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 4, 3), Padding = new Thickness(5, 1, 5, 1) };
        button.Click += async (_, _) => await action();
        return button;
    }

    private void QueueScan()
    {
        if (_disposed) return;
        _needsScan = true;
        _refresh.Stop(); _refresh.Start();
    }

    private async void StartScan()
    {
        if (_disposed || !_needsScan || _job is not null) return;
        _needsScan = false;
        var roots = _state.Roots.ToArray();
        await RunAsync("正在扫描轨迹文件夹…", async token =>
        {
            var clock = Stopwatch.StartNew();
            var progress = new Progress<string>(text => SetStatus(text));
            var snapshot = await Task.Run(() => _index.ScanAsync(roots, progress, token), token);
            token.ThrowIfCancellationRequested();
            _snapshot = snapshot;
            _indexUpdated?.Invoke();
            await RefreshMountedTrackRowsAsync();
            UpdateFolders();
            ResetWatchers();
            SetStatus($"{snapshot.Files.Length} 个轨迹文件 · 解析 {snapshot.Parsed} · 缓存 {snapshot.Reused} · {clock.Elapsed.TotalSeconds:0.0} 秒",
                snapshot.Failures);
        }, reportFailure: false);
    }

    private void ResetWatchers()
    {
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
        foreach (var root in _state.Roots.Where(Directory.Exists))
        {
            try
            {
                var watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
                watcher.Created += Changed; watcher.Changed += Changed; watcher.Deleted += Changed;
                watcher.Renamed += (_, _) => Dispatcher.BeginInvoke(QueueScan);
                watcher.Error += (_, _) => Dispatcher.BeginInvoke(QueueScan);
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { SetStatus(ex.Message); }
        }
    }

    private void Changed(object sender, FileSystemEventArgs e)
    {
        if (e.ChangeType != WatcherChangeTypes.Changed || LocalTrackIndex.IsTrackFile(e.FullPath))
            Dispatcher.BeginInvoke(QueueScan);
    }

    private async Task RunAsync(string status, Func<CancellationToken, Task> run, bool reportFailure = true)
    {
        if (_disposed || _job is not null) return;
        using var job = new CancellationTokenSource();
        _job = job;
        SetStatus(status);
        try { await run(job.Token); }
        catch (OperationCanceledException) { SetStatus("操作已取消。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.Runtime.InteropServices.COMException or ProjectFileException)
        {
            SetStatus(ex.Message);
            if (reportFailure) MessageBox.Show(Owner, ex.Message, "轨迹管理", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _job = null;
            if (_needsScan && !_disposed) QueueScan();
        }
    }

    private void SetStatus(string message, IReadOnlyList<string>? errors = null)
    {
        var text = errors is { Count: > 0 } ? message + "\n" + string.Join("\n", errors) : message;
        _layout.ToolTip = text;
        AutomationProperties.SetHelpText(this, text);
    }

    private void UpdateFolders()
    {
        if (_folders.IsMouseCaptured) _folders.ReleaseMouseCapture();
        _updating = true;
        try
        {
            _children = _snapshot.Folders.ToLookup(folder => Path.GetDirectoryName(folder.Path) ?? "", LocalTrackIndex.Paths);
            if (!_snapshot.Folders.Any(folder => LocalTrackIndex.Paths.Equals(folder.Path, _state.Left)))
                _state.Left = _state.Roots.FirstOrDefault();
            var indexed = _snapshot.Folders.Select(folder => folder.Path).ToHashSet(LocalTrackIndex.Paths);
            _selectedFolderPaths.IntersectWith(indexed);
            if (_selectedFolderPaths.Count == 0 && _state.Left is { } path && indexed.Contains(path))
                _selectedFolderPaths.Add(path);
            _folders.Items.Clear();
            foreach (var root in _state.Roots)
                if (_snapshot.Folders.FirstOrDefault(folder => LocalTrackIndex.Paths.Equals(folder.Path, root)) is { } model)
                    _folders.Items.Add(FolderNode(model));
            _destination.ItemsSource = _snapshot.Folders;
            _destination.SelectedItem = _snapshot.Folders.FirstOrDefault(folder => LocalTrackIndex.Paths.Equals(folder.Path, _state.Right));
            if (_destination.SelectedItem is null) _destination.SelectedIndex = _destination.Items.Count > 0 ? 0 : -1;
            _state.Right = (_destination.SelectedItem as TrackFolder)?.Path;
            _state.Left = (_folders.SelectedItem as TreeViewItem)?.Tag is TrackFolder selected ? selected.Path
                : _snapshot.Folders.FirstOrDefault()?.Path;
        }
        finally { _updating = false; }
        UpdateLists(true, true);
        SaveState();
    }

    private TreeViewItem FolderNode(TrackFolder folder)
    {
        var item = new TreeViewItem { Header = folder.Title,
            ToolTip = $"{folder.Path}\n当前 {folder.Direct} 个，含子目录 {folder.Recursive} 个", Tag = folder };
        item.SetResourceReference(StyleProperty, "LocalTrackFolderItem");
        PaintFolderSelection(item, folder);
        var children = _children[folder.Path];
        if (children.Any()) item.Items.Add("");
        void Populate()
        {
            if (item.Items.Count == 0 || item.Items[0] is not string) return;
            item.Items.Clear();
            foreach (var child in children) item.Items.Add(FolderNode(child));
        }
        item.Expanded += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, item)) return;
            Populate();
            foreach (var child in VisibleFolders(item)) PaintFolderSelection(child, (TrackFolder)child.Tag);
            if (!_state.Expanded.Contains(folder.Path, LocalTrackIndex.Paths)) _state.Expanded.Add(folder.Path);
            if (!_updating) SaveState();
        };
        item.Collapsed += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, item)) return;
            _state.Expanded.RemoveAll(path => LocalTrackIndex.Paths.Equals(path, folder.Path));
            if (!_updating) SaveState();
        };
        if (_state.Expanded.Contains(folder.Path, LocalTrackIndex.Paths) ||
            _state.Left is { } selection && !LocalTrackIndex.Paths.Equals(folder.Path, selection) && LocalTrackIndex.Contains(folder.Path, selection))
        { Populate(); item.IsExpanded = true; }
        item.IsSelected = LocalTrackIndex.Paths.Equals(folder.Path, _state.Left);
        return item;
    }

    private static IEnumerable<TreeViewItem> VisibleFolders(ItemsControl parent)
    {
        foreach (var node in parent.Items.OfType<TreeViewItem>())
        {
            yield return node;
            if (node.IsExpanded)
                foreach (var child in VisibleFolders(node)) yield return child;
        }
    }

    private void SelectFolderDrag(TreeViewItem target, bool deferView)
    {
        _folderAnchor = ((TrackFolder)_folderDragStart!.Tag).Path;
        _selectedFolderPaths.Clear();
        if (_folderDragBase is not null) _selectedFolderPaths.UnionWith(_folderDragBase);
        SelectFolder(target, ModifierKeys.Shift | (_folderDragBase is null ? ModifierKeys.None : ModifierKeys.Control), deferView);
    }

    private void SelectFolder(TreeViewItem target, ModifierKeys keys, bool deferView = false)
    {
        var path = ((TrackFolder)target.Tag).Path;
        var visible = VisibleFolders(_folders).ToArray();
        var control = keys.HasFlag(ModifierKeys.Control);
        var anchorIndex = Array.FindIndex(visible, node =>
            LocalTrackIndex.Paths.Equals((node.Tag as TrackFolder)?.Path, _folderAnchor));
        var targetIndex = Array.IndexOf(visible, target);
        if (keys.HasFlag(ModifierKeys.Shift) && anchorIndex >= 0 && targetIndex >= 0)
        {
            if (!control) _selectedFolderPaths.Clear();
            for (var index = Math.Min(anchorIndex, targetIndex); index <= Math.Max(anchorIndex, targetIndex); index++)
                _selectedFolderPaths.Add(((TrackFolder)visible[index].Tag).Path);
        }
        else
        {
            if (!control) _selectedFolderPaths.Clear();
            if (!_selectedFolderPaths.Add(path)) _selectedFolderPaths.Remove(path);
            _folderAnchor = path;
        }

        foreach (var node in visible) PaintFolderSelection(node, (TrackFolder)node.Tag);
        if (deferView) return;
        _selectingFolders = true;
        try
        {
            target.Focus();
            target.IsSelected = true;
        }
        finally { _selectingFolders = false; }
        if (LocalTrackIndex.Paths.Equals(_state.Left, path)) return;
        _state.Left = path;
        SaveState();
        UpdateLists(left: true, right: false);
    }

    private void PaintFolderSelection(TreeViewItem item, TrackFolder folder)
    {
        if (_selectedFolderPaths.Contains(folder.Path))
            item.SetResourceReference(BackgroundProperty, SystemColors.InactiveSelectionHighlightBrushKey);
        else item.Background = Brushes.Transparent;
    }

    private void UpdateLists(bool left, bool right, IReadOnlyDictionary<string,string>? renamed = null)
    {
        if (_updating || _disposed) return;
        _updating = true;
        try
        {
            if (left) SetItems(_a, FilterTracks(_leftSearch, _state.Left),renamed);
            if (right) SetItems(_b, FilterTracks(_rightSearch, _state.Right),renamed);
        }
        finally { _updating = false; }
        if (_previewGrid is { } previewGrid && (left && previewGrid == _a || right && previewGrid == _b) &&
            previewGrid.SelectedItems.Count == 0)
            _ = ClearPreviewAsync();
    }

    private IEnumerable<TrackIndexRow> FilterTracks(TrackSearchControls settings, string? folder)
    {
        var tokens = settings.Input.Text.Split((char[]?)null,
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var all = tokens.Length > 0 && settings.Scope.SelectedIndex == 0;
        return _snapshot.Files.Where(row => (all || folder is not null && (settings.Recursive.IsChecked == true
            ? LocalTrackIndex.Contains(folder, row.Path) : LocalTrackIndex.Paths.Equals(row.Folder, folder))) &&
            tokens.All(token => row.Name.Contains(token, StringComparison.OrdinalIgnoreCase)));
    }

    private sealed class TrackSearchControls(int defaultScope)
    {
        internal TextBox Input { get; } = new() { Width = 100, Margin = new Thickness(0, 0, 3, 2),
            VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "按轨迹名称搜索，空格分隔多个关键词" };
        internal ComboBox Scope { get; } = new() { ItemsSource = new[] { "全部挂载", "当前文件夹" },
            SelectedIndex = defaultScope, Margin = new Thickness(0, 0, 3, 2) };
        internal CheckBox Recursive { get; } = new() { Content = "含子目录", VerticalAlignment = VerticalAlignment.Center };
        private readonly DispatcherTimer _delay = new() { Interval = TimeSpan.FromMilliseconds(220) };

        internal void AddTo(WrapPanel panel, string accessibleName)
        {
            AutomationProperties.SetName(Input, accessibleName);
            panel.Children.Add(new TextBlock { Text = "搜索：", VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(Input);
            panel.Children.Add(Scope);
            panel.Children.Add(Recursive);
        }

        internal void Bind(Action update)
        {
            _delay.Tick += (_, _) => { _delay.Stop(); update(); };
            Input.TextChanged += (_, _) => { _delay.Stop(); _delay.Start(); };
            Scope.SelectionChanged += (_, _) => update();
            Recursive.Checked += (_, _) => update();
            Recursive.Unchecked += (_, _) => update();
        }

        internal void Stop() => _delay.Stop();
    }

    private static void SetItems(DataGrid grid, IEnumerable<TrackIndexRow> rows, IReadOnlyDictionary<string,string>? renamed = null)
    {
        var selected = Selection(grid).Select(row => renamed?.GetValueOrDefault(row.Path) ?? row.Path).ToHashSet(LocalTrackIndex.Paths);
        grid.ItemsSource = rows.OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (grid.Columns.FirstOrDefault(column => column.SortDirection.HasValue) is { } sorted)
            ApplySort(grid, sorted, sorted.SortDirection!.Value);
        foreach (var row in (TrackIndexRow[])grid.ItemsSource)
            if (selected.Contains(row.Path)) grid.SelectedItems.Add(row);
    }

    private PanelState LoadState()
    {
        try { return JsonSerializer.Deserialize<PanelState>(File.ReadAllText(_stateFile)) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private void SaveState()
    {
        if (_updating) return;
        _state.ShownPaths = _remembered.ToArray();
        _state.VisibilityColumnWidth = _a.Columns[0].Width.Value;
        _state.A = Columns(_a); _state.B = Columns(_b);
        var widths = _layout.ColumnDefinitions.Where((_, index) => index % 2 == 0).Select(column => column.ActualWidth).ToArray();
        if (_state.SplitWidthsAdjusted && widths.All(width => width > 0)) _state.Widths = widths;
        var temp = _stateFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(_state));
            File.Move(temp, _stateFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetStatus(ex.Message); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Dispose()
    {
        _disposed = true;
        _refresh.Stop(); _leftSearch.Stop(); _rightSearch.Stop(); _periodic.Stop();
        FinishColumnSynchronization();
        foreach (var watcher in _watchers) watcher.Dispose();
        _job?.Cancel();
        _preview?.Cancel();
        _main.Map.LocalTrackPicked -= OnLocalTrackPicked;
        _main.Map.PropertyChanged -= OnLocalMapPropertyChanged;
        EndRowDrag();
        SaveState();
    }
}
