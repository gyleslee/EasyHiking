using System.IO;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Win32;

namespace HikingGuide.App;

public partial class PbfMapPanel : UserControl
{
    private readonly GeoDeskTool _tool = new(GeoDeskTool.DefaultPath);
    private readonly PbfMapCatalog _catalog = new(Path.Combine(new ApplicationDataPaths().RootDirectory, "pbf-map-catalog.json"),
        new GeoDeskTool(GeoDeskTool.DefaultPath));
    private CancellationTokenSource? _operation;
    private HikingRouteIndex RouteIndex => HikingRouteIndex.ForDataDirectory(new ApplicationDataPaths().RootDirectory);
    private IGlobalSettingsService? _settings;
    public void Initialize(IGlobalSettingsService settings)
    {
        _settings = settings;
        MountedMapColumnWidths.Attach(Sources, settings, "PBF", Status);
    }

    public PbfMapPanel()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (IsVisible) Refresh(); };
        Loaded += (_, _) => RouteIndex.Changed += OnRouteIndexChanged;
        Unloaded += (_, _) => RouteIndex.Changed -= OnRouteIndexChanged;
    }

    public bool IsBusy => _operation is not null;
    public void CancelCurrent() => _operation?.Cancel();

    private PbfMapSource[] Selection() => Sources.SelectedItems.OfType<SourceRow>().Select(row => row.Source).ToArray();
    private void Refresh()
    {
        try
        {
            var selectedIds = Selection().Select(source => source.Id).ToHashSet();
            var selectedConfig = (Configurations.SelectedItem as VectorMapConfiguration)?.Id;
            var inventory = _catalog.Read();
            var rows = inventory.Sources.Select(source => new SourceRow(source,
                UnifiedMapActions.Application.MountedMapName(source.Id,source.DisplayName), ThemeName(source.Id),
                RouteIndex.Status(source).Status)).ToArray();
            if (Sources.ItemsSource is not SourceRow[] current ||
                !current.Select(row => (row.Source, row.DisplayName, row.Theme)).SequenceEqual(
                    rows.Select(row => (row.Source, row.DisplayName, row.Theme))))
            {
                Sources.ItemsSource = rows;
                foreach (var row in rows.Where(row => selectedIds.Contains(row.Source.Id)))
                    Sources.SelectedItems.Add(row);
            }
            else
            {
                foreach (var row in current) row.SetRouteStatus(RouteIndex.Status(row.Source).Status);
            }
            Configurations.ItemsSource = inventory.Configurations;
            Configurations.SelectedItem = inventory.Configurations.FirstOrDefault(config => config.Id == selectedConfig)
                ?? inventory.Configurations.FirstOrDefault();
            if (!_tool.IsAvailable)
                Status.Text = "当前程序目录缺少 GeoDesk GOL 工具。构建和查询需要随软件部署的工具。";
        }
        catch (Exception error) { Status.Text = $"无法读取 PBF 地图库：{error.Message}"; }
    }

    private string[] Pick(string title, string filter)
    {
        var picker = new OpenFileDialog { Title = title, Filter = filter, Multiselect = true, CheckFileExists = true };
        return picker.ShowDialog(Window.GetWindow(this)) == true ? picker.FileNames : [];
    }

    private async void AddPbf(object sender, RoutedEventArgs e)
    {
        var paths = Pick("添加 PBF 并构建 GOL", "OSM PBF|*.osm.pbf");
        if (paths.Length == 0) return;
        if (!_tool.IsAvailable) { Status.Text = "缺少 GeoDesk GOL 工具。"; return; }
        var picker = new OpenFolderDialog { Title = "选择 GOL 数据库保存目录" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        var choice = MessageBox.Show(Window.GetWindow(this), "构建并校验成功后，是否永久删除原始 PBF？",
            "构建后处理 PBF", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
        if (choice == MessageBoxResult.Cancel) return;
        await RunAsync(async (progress, token) =>
        {
            var completed = 0;
            var problems = new List<string>();
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var result = await _catalog.BuildAsync(_catalog.RegisterNewPbf(path), picker.FolderName, progress, token,
                        queueRouteIndex: false);
                    completed++;
                    try
                    {
                        if (choice == MessageBoxResult.Yes)
                        {
                            _catalog.DeleteBuiltPbf(result.Id);
                            result = result with { SourcePath = null };
                        }
                    }
                    finally { RouteIndex.Queue(result); }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    problems.Add($"{Path.GetFileName(path)}：{error.Message}");
                }
            }
            if (problems.Count > 0) ShowText("构建结果", string.Join(Environment.NewLine + Environment.NewLine, problems));
            return $"共 {paths.Length} 个 PBF，已验证 {completed} 个，失败 {problems.Count} 个。";
        });
    }

    private async void Mount(object sender, RoutedEventArgs e)
    {
        var paths = Pick("挂载现有 GeoDesk GOL", "GeoDesk GOL|*.gol");
        if (paths.Length == 0) return;
        string? custom = paths.Length == 1 && _catalog.Read().Sources.All(source=>!string.Equals(source.DatabasePath,paths[0],StringComparison.OrdinalIgnoreCase))
            ? UnifiedMapActions.AskName(Window.GetWindow(this),Path.GetFileNameWithoutExtension(paths[0]),"挂载 GOL") : null;
        await RunAsync(async (progress, token) =>
        {
            var count=await _catalog.MountAsync(paths,progress,token);
            if(count>0 && custom is not null && _settings is not null && _catalog.Read().Sources.FirstOrDefault(source=>
                string.Equals(source.DatabasePath,paths[0],StringComparison.OrdinalIgnoreCase)) is {} added)
                await UnifiedMapActions.Application.RenameMountedMapAsync(_settings,added.Id,custom);
            return $"已挂载 {count} 个 GOL。";
        });
    }

    private void OpenLocation(object sender, RoutedEventArgs e) =>
        UnifiedMapActions.OpenMapLocation(Selection() is [var source] ? source.DatabasePath : null, Status, "GOL");

    private void BuildRouteIndex(object sender, RoutedEventArgs e)
    {
        var selected = Selection();
        IEnumerable<PbfMapSource> candidates = selected.Length > 0 ? selected : _catalog.Read().Sources;
        var toBuild = candidates
            .Where(source => File.Exists(source.DatabasePath)).ToArray();
        foreach (var source in toBuild) RouteIndex.Queue(source);
        Status.Text = toBuild.Length == 0 ? "请选择可用的 GOL。" : $"已提交 {toBuild.Length} 个 GOL 的路线索引任务。";
    }

    private void CancelRouteIndex(object sender, RoutedEventArgs e)
    {
        foreach (var source in Selection()) RouteIndex.Cancel(source.Id);
    }

    private void OnRouteIndexChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(() =>
    {
        if (!IsVisible || Sources.ItemsSource is not SourceRow[] rows) return;
        foreach (var row in rows) row.SetRouteStatus(RouteIndex.Status(row.Source).Status);
    });

    private void SetTheme(object sender, RoutedEventArgs e)
    {
        if (Selection() is not [{ DatabasePath: not null } source])
        { Status.Text = "请选择一个 GOL。"; return; }
        if (Window.GetWindow(this) is MapSourceManagerWindow manager)
            manager.ShowCombinationThemes(source.Id);
    }

    internal static string ThemeName(Guid id)
    {
        var registry = UnifiedMapActions.Application.VectorThemes;
        var binding = registry.GetBinding(id);
        return registry.Themes.FirstOrDefault(theme => theme.Id == binding?.ThemeId)?.Name ?? "默认";
    }
    private async void Unmount(object sender, RoutedEventArgs e)
    {
        var sources = Selection();
        if (sources.Length == 0) { Status.Text = "请选择要移除挂载的地图。"; return; }
        var owner = Window.GetWindow(this);
        static string?[] SourcePaths(PbfMapSource source) =>
            [source.SourcePath, source.DatabasePath, source.PreviousDatabasePath];
        await RunAsync(async (_, _) =>
        {
            var paths = MountedMapRemoval.Confirm(owner, sources.Select(source => source.Id),
                sources.SelectMany(SourcePaths),
                "\n勾选 GOL 后，该文件移到回收站时，其瓦片缓存和构建日志也会一并移入。");
            if (paths is null) return "已取消移除。";
            var app = UnifiedMapActions.Application;
            var removed = new List<PbfMapSource>();
            var failures = new List<string>();
            foreach (var source in sources)
            {
                try
                {
                    await _catalog.UnmountAsync(source.Id);
                    removed.Add(source);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                { failures.Add($"{source.DisplayName}：{error.Message}"); }
            }
            if (removed.Count == 0) return string.Join("；", failures);
            if (paths.Length > 0)
            {
                if (_settings is not null) await app.RefreshMapRegistryAsync(_settings);
                if (app.GeoDeskTiles is { } tiles)
                    foreach (var source in removed) await tiles.ReleaseSourceAsync(source.Id);
                var removedPaths = removed.SelectMany(SourcePaths).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                var recycleStatus = MountedMapRemoval.Recycle(owner, paths.Where(removedPaths.Contains).ToArray(),
                    path => removed.SelectMany(source => MountedMapRemoval.GolArtifacts(source, path,
                        _settings?.Current.GeoDeskCacheDirectory)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
                return $"已移除 {removed.Count} 项。{recycleStatus}" + string.Join("；", failures);
            }
            return $"已移除 {removed.Count} 项。" + string.Join("；", failures);
        });
    }

    private async void Query(object sender, RoutedEventArgs e)
    {
        if (Selection() is not [{ DatabasePath: not null } source]) { Status.Text = "请选择一个已构建或挂载的 GOL。"; return; }
        await RunAsync(async (_, token) =>
        {
            var data = await _tool.QueryExamplesAsync(source.DatabasePath, source.Coverage, token);
            ShowText("OSM 查询结果", $"范围：{source.Coverage}{Environment.NewLine}" +
                string.Join(Environment.NewLine, data.Select(item => $"{item.Query} · {item.Count:N0} 个{Environment.NewLine}{item.Example}")));
            return "OSM 查询完成。";
        });
    }

    private void ShowLog(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Selection() is not [{ BuildLog: not null } source]) { Status.Text = "此来源没有构建日志。"; return; }
            ShowText("GeoDesk 构建日志", File.ReadAllText(source.BuildLog));
        }
        catch (Exception error) { Status.Text = error.Message; }
    }

    private void ShowText(string title, string text)
    {
        var dialog = new Window { Owner = Window.GetWindow(this), Title = title, Width = 760, Height = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Content = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(12) } };
        dialog.ShowDialog();
    }

    private async void NewCombination(object sender, RoutedEventArgs e) => await EditCombinationAsync(null);
    private async void EditCombination(object sender, RoutedEventArgs e)
    {
        if (Configurations.SelectedItem is VectorMapConfiguration config) await EditCombinationAsync(config);
        else Status.Text = "请先选择地图组合。";
    }

    private async Task EditCombinationAsync(VectorMapConfiguration? original)
    {
        await RunAsync((_, _) =>
        {
            var sources = _catalog.Read().Sources.Where(item => item.DatabasePath is not null).ToArray();
            if (sources.Length == 0) return Task.FromResult("请先构建或挂载 GOL。");
            var dialog = new PbfCombinationWindow(sources, original) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true) return Task.FromResult("未保存组合。");
            _catalog.SaveConfiguration(dialog.Result!);
            return Task.FromResult("已保存地图组合。");
        });
    }

    private async void RemoveCombination(object sender, RoutedEventArgs e)
    {
        if (Configurations.SelectedItem is not VectorMapConfiguration config) return;
        await RunAsync(async (_, _) =>
        {
            _catalog.RemoveConfiguration(config.Id);
            if (_settings is not null && _settings.Current.MapSources.RemoveAll(source => source.GeoDeskConfigurationId == config.Id) > 0)
                await _settings.SaveAsync();
            return "已移除组合。";
        });
    }

    private async void ConfigureCache(object sender, RoutedEventArgs e)
    {
        if (_settings is null) return;
        var current = _settings.Current;
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock { Text = "磁盘容量（MB，0 表示关闭）" });
        var size = new TextBox { Text = current.GeoDeskCacheCapacityMb.ToString(), Margin = new Thickness(0, 4, 0, 8) };
        panel.Children.Add(size);
        var directory = current.GeoDeskCacheDirectory;
        var display = new TextBlock { Text = directory ?? "GOL 所在目录", TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(display);
        var picker = new Button { Content = "选择缓存目录…", Margin = new Thickness(0, 6, 0, 6) };
        panel.Children.Add(picker);
        var reset = new Button { Content = "使用 GOL 所在目录", Margin = new Thickness(0, 0, 0, 6) };
        reset.Click += (_, _) => { directory = null; display.Text = "GOL 所在目录"; };
        panel.Children.Add(reset);
        var save = new Button { Content = "保存", IsDefault = true };
        panel.Children.Add(save);
        var dialog = new Window { Owner = Window.GetWindow(this), Title = "GOL 瓦片缓存", Width = 440,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        picker.Click += (_, _) =>
        {
            var select = new OpenFolderDialog { Title = "选择 GOL 瓦片缓存所在目录" };
            if (select.ShowDialog(dialog) == true) display.Text = directory = select.FolderName;
        };
        save.Click += (_, _) =>
        {
            if (int.TryParse(size.Text, out var number) && number is >= 0 and <= 16384) dialog.DialogResult = true;
            else MessageBox.Show(dialog, "请输入 0 到 16384 MB 的整数。");
        };
        if (dialog.ShowDialog() != true) return;
        await RunAsync(async (_, _) =>
        {
            current.GeoDeskCacheCapacityMb = int.Parse(size.Text);
            current.GeoDeskCacheDirectory = directory;
            await _settings.SaveAsync();
            return "瓦片缓存设置已保存。";
        });
    }

    private void OnCombinationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CombinationMembers is null) return;
        ChooseThemeButton.IsEnabled = Configurations.SelectedItem is VectorMapConfiguration;
        CombinationMembers.Text = Configurations.SelectedItem is VectorMapConfiguration config
            ? string.Join("  /  ", config.Members.Select(m => $"{m.Priority} · {Sources.Items.OfType<SourceRow>().FirstOrDefault(row => row.Source.Id == m.SourceId)?.DisplayName ?? "缺失来源"}{(m.Enabled ? "" : "（停用）")}"))
            : "尚未选择组合。";
    }

    private void ChooseDisplayTheme(object sender, RoutedEventArgs e)
    {
        if (Configurations.SelectedItem is VectorMapConfiguration config &&
            Window.GetWindow(this) is MapSourceManagerWindow manager)
            manager.ShowCombinationThemes(config.Id);
    }

    private void Cancel(object sender, RoutedEventArgs e) => CancelCurrent();

    internal async Task RunAsync(Func<IProgress<GeoDeskProgress>, CancellationToken, Task<string>> work)
    {
        if (IsBusy) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        SourceActions.IsEnabled = ConfigurationActions.IsEnabled = false;
        CancelWork.IsEnabled = true;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        var progress = new Progress<GeoDeskProgress>(item =>
        {
            if (ReferenceEquals(_operation, operation))
                Status.Text = $"{item.Stage} · {item.Message}";
        });
        string result;
        try
        {
            result = await work(progress, operation.Token);
            if (_settings is not null) await UnifiedMapActions.Application.RefreshMapRegistryAsync(_settings);
            Refresh();
        }
        catch (OperationCanceledException) { result = "操作已取消，已验证的数据库仍可使用。"; }
        catch (Exception error) { result = $"操作失败：{error.Message}"; }
        finally
        {
            _operation = null;
            SourceActions.IsEnabled = ConfigurationActions.IsEnabled = true;
            CancelWork.IsEnabled = false;
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
        }
        Status.Text = result;
    }

    private void OpenUnified(object sender,RoutedEventArgs e) => UnifiedMapActions.ShowWindow(this,_settings,UnifiedMapFormat.Gol);
    private void OnSourceContext(object sender,System.Windows.Input.MouseButtonEventArgs e) => UnifiedMapActions.SelectContextRow(sender,e);
    private void OnSourceDoubleClick(object sender,System.Windows.Input.MouseButtonEventArgs e)
    {
        if(UnifiedMapActions.IsNameCell(e))RenameMounted(sender,e);
    }
    private async void RenameMounted(object sender,RoutedEventArgs e)
    {
        if(Selection() is not [var source])return;
        await UnifiedMapActions.RenameAsync(this,_settings,source.Id,UnifiedMapActions.Application.MountedMapName(source.Id,source.DisplayName));
        Refresh();
    }
    private sealed record SourceRow(PbfMapSource Source, string DisplayName, string Theme, string InitialRouteStatus)
        : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public string RouteStatus { get; private set; } = InitialRouteStatus;
        public void SetRouteStatus(string status)
        {
            if (RouteStatus == status) return;
            RouteStatus = status;
            PropertyChanged?.Invoke(this, new(nameof(RouteStatus)));
        }
        public string SourceType => Source.SourceType;
        public string? SourcePath => Source.SourcePath;
        public string? DatabasePath => Source.DatabasePath;
        public string Status => DatabasePath is not null && !File.Exists(DatabasePath) ? "GOL 文件缺失" : Source.BuildStatus;
        public string Coverage => Source.Coverage?.ToString() ?? "构建后读取";
        public string Size => Source.SourcePath is null ? $"{Source.DatabaseBytes / 1048576d:F1} MB" :
            $"PBF {Source.SourceBytes / 1048576d:F1} MB / GOL {Source.DatabaseBytes / 1048576d:F1} MB";
    }
}
