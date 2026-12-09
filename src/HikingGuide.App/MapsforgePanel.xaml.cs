using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.IO.Path;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.Mapsforge;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Win32;

namespace HikingGuide.App;

public partial class MapsforgePanel : UserControl
{
    private readonly MapsforgeCatalog catalog = new(new ApplicationDataPaths().RootDirectory);
    private MapsforgeManifest manifest = new([], []);
    private CancellationTokenSource? operation;
    private IGlobalSettingsService? settings;

    public MapsforgePanel()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (IsVisible && operation is null) Reload(); };
    }

    public bool IsBusy => operation is not null;
    public void CancelCurrent() => operation?.Cancel();
    internal void Initialize(IGlobalSettingsService value)
    {
        settings = value;
        MountedMapColumnWidths.Attach(Files, value, "MAP", Status);
    }

    private Window? Owner => Window.GetWindow(this);
    private MapsforgeFile[] Selected => Files.SelectedItems.OfType<MapsforgeFile>().ToArray();

    private void Reload()
    {
        try
        {
            manifest = catalog.Read();
            Refresh();
        }
        catch (Exception error) when (IsExpected(error))
        {
            Record("无法打开 MAP 清单", error);
            IsEnabled = false;
        }
    }

    private void Refresh(Guid? select = null)
    {
        var selected = select ?? (Combinations.SelectedValue is Guid current ? current : null);
        var fileId = (Files.SelectedItem as MapsforgeFile)?.Id;
        var rows = manifest.Files.Select(file => file with { DisplayName=UnifiedMapActions.Application.MountedMapName(file.Id,file.Name) }).ToArray();
        Files.ItemsSource = rows;
        Files.SelectedItem = rows.FirstOrDefault(file=>file.Id==fileId);
        Combinations.ItemsSource = manifest.Combinations;
        Combinations.SelectedValue = selected;
        if (Combinations.SelectedIndex < 0 && manifest.Combinations.Length > 0) Combinations.SelectedIndex = 0;
    }

    private void Save(MapsforgeManifest updated, Guid? select = null)
    {
        catalog.Save(updated);
        manifest = updated;
        Refresh(select);
        if(settings is not null)_=UnifiedMapActions.Application.RefreshMapRegistryAsync(settings);
    }

    private void OpenLocation(object sender, RoutedEventArgs e) =>
        UnifiedMapActions.OpenMapLocation(Selected is [var map] ? map.Path : null, Status, "MAP");

    private void SetTheme(object sender, RoutedEventArgs e)
    {
        if (Selected is not [var map])
        { Status.Text = "请选择一个 MAP。"; return; }
        if (Owner is MapSourceManagerWindow manager)
            manager.ShowCombinationThemes(map.Id);
    }

    private void OpenUnified(object sender,RoutedEventArgs e) => UnifiedMapActions.ShowWindow(this,settings,UnifiedMapFormat.Map);
    private void OnSourceContext(object sender,System.Windows.Input.MouseButtonEventArgs e) => UnifiedMapActions.SelectContextRow(sender,e);
    private void OnSourceDoubleClick(object sender,System.Windows.Input.MouseButtonEventArgs e)
    {
        if(UnifiedMapActions.IsNameCell(e))RenameMounted(sender,e);
        else OnInfo(sender,e);
    }
    private async void RenameMounted(object sender,RoutedEventArgs e)
    {
        if(Selected is not [var file])return;
        await UnifiedMapActions.RenameAsync(this,settings,file.Id,file.Name);
        Refresh();
    }
    private string[] PickFiles(bool multiple)
    {
        var picker = new OpenFileDialog { Filter = "Mapsforge 地图 (*.map)|*.map", Multiselect = multiple };
        return picker.ShowDialog(Owner) == true ? picker.FileNames : [];
    }

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        var paths=PickFiles(true);
        var name=paths is [var file] && manifest.Files.All(item=>!item.Path.Equals(file,StringComparison.OrdinalIgnoreCase))
            ? UnifiedMapActions.AskName(Owner,Path.GetFileNameWithoutExtension(file),"挂载 MAP") : null;
        await UpdateFilesAsync(paths,newName:name);
    }

    internal async Task UpdateFilesAsync(IEnumerable<string> paths, MapsforgeFile? relocate = null,
        bool verifyExisting = false, string[]? folders = null, string? newName = null)
    {
        if (IsBusy) return;
        operation = new();
        var cancellationToken = operation.Token;
        IsEnabled = false;
        var staged = manifest.Files.ToList();
        int checkedCount = 0, errors = 0;
        try
        {
            foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var existing = staged.FirstOrDefault(file => file.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                if (existing is not null && (!verifyExisting && relocate is null || relocate is not null && existing.Id != relocate.Id))
                {
                    if (relocate is not null && existing.Id != relocate.Id)
                        Record("路径已登记", new InvalidOperationException(path));
                    continue;
                }
                var previous = relocate ?? existing;
                Status.Text = $"验证 {Path.GetFileName(path)}…";
                try
                {
                    var file = await MapsforgeCatalog.VerifyAsync(path, previous?.Id, previous?.Enabled ?? true, cancellationToken);
                    if (previous is null && staged.Any(item => item.Fingerprint == file.Fingerprint)
                        && MessageBox.Show(Owner, "另一个已登记文件的指纹相同。保留这份挂载吗？", "重复 MAP 文件",
                            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) continue;
                    if (previous is not null) staged.RemoveAll(item => item.Id == previous.Id);
                    staged.Add(file);
                    Record($"已验证 {file.Name}");
                    checkedCount++;
                }
                catch (Exception error) when (IsExpected(error))
                {
                    errors++;
                    Record($"验证 {Path.GetFileName(path)} 失败", error);
                }
            }
            if (checkedCount > 0 || folders is not null)
                Save(manifest with { Files = staged.ToArray(), Folders = folders ?? manifest.Folders });
            else Refresh();
            if (checkedCount==1 && newName is not null && settings is not null &&
                staged.FirstOrDefault(file=>file.Path.Equals(paths.Single(),StringComparison.OrdinalIgnoreCase)) is {} added)
            {
                await UnifiedMapActions.Application.RenameMountedMapAsync(settings,added.Id,newName);
                Refresh();
            }
            Status.Text = $"已验证 {checkedCount} 个文件，失败 {errors} 个。";
        }
        catch (OperationCanceledException) { Status.Text = "已取消验证。"; }
        catch (Exception error) when (IsExpected(error)) { Record("更新 MAP 清单失败", error); }
        finally
        {
            IsEnabled = true;
            operation.Dispose();
            operation = null;
        }
    }

    private void OnToggle(object sender, RoutedEventArgs e)
    {
        var ids = Selected.Select(file => file.Id).ToHashSet();
        if (ids.Count == 0) return;
        Apply(() => Save(manifest with { Files = manifest.Files.Select(file =>
            ids.Contains(file.Id) ? file with { Enabled = !file.Enabled } : file).ToArray() }));
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        var selected = Selected;
        var ids = selected.Select(file => file.Id).ToHashSet();
        if (ids.Count == 0) return;
        try
        {
            var paths = MountedMapRemoval.Confirm(Owner, ids, selected.Select(file => file.Path));
            if (paths is null) return;
            Save(manifest with
            {
                Files = manifest.Files.Where(file => !ids.Contains(file.Id)).ToArray(),
                Combinations = manifest.Combinations.Select(item => item with
                {
                    Members = item.Members.Where(member => !ids.Contains(member.FileId)).ToArray()
                }).ToArray()
            });
            if (paths.Length > 0 && UnifiedMapActions.Application.MapsforgeTiles is { } tiles)
            {
                IsEnabled = false;
                try { await tiles.ReleaseWorkerAsync(); }
                finally { IsEnabled = true; }
            }
            Status.Text = MountedMapRemoval.Recycle(Owner, paths);
        }
        catch (Exception error) when (IsExpected(error)) { Record("MAP 清单操作失败", error); }
    }

    private void OnInfo(object sender, RoutedEventArgs e)
    {
        if (Files.SelectedItem is not MapsforgeFile file) return;
        var dictionary = file.Header.DictionaryKeys.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var absent = new[] { "highway", "natural", "waterway", "building", "tracknet", "route_hiking", "hknetwork", "sac_scale", "contour_ext" }
            .Where(key => !dictionary.Contains(key)).ToArray();
        ShowText(file.Name, $"文件：{file.Path}\n状态：{file.Status}\n大小：{file.Length:N0} 字节\n" +
            $"格式：V{file.Header.Version}／{file.Header.Projection}\n文件头范围：{file.Header.Coverage}\n" +
            $"层级：Z{file.Header.MinZoom}–Z{file.Header.MaxZoom}\nPOI 标签字典：{file.Header.PoiTagCount}\n" +
            $"Way 标签字典：{file.Header.WayTagCount}\n验证时间：{file.VerifiedUtc.ToLocalTime():g}\nSHA-256：{file.Fingerprint}\n\n" +
            "主题兼容性（文件头字典，名称等可选字段另存于地物记录）\n" +
            $"字典字段：{file.Header.DictionaryKeys}\n常用主题字段中未列入字典：{string.Join("、", absent)}");
    }



    private void OnNewCombination(object sender, RoutedEventArgs e) => EditCombination(null, false);
    private void OnEditCombination(object sender, RoutedEventArgs e)
    {
        if (Combinations.SelectedItem is MapsforgeCombination item) EditCombination(item, false);
    }

    private void OnCopyCombination(object sender, RoutedEventArgs e)
    {
        if (Combinations.SelectedItem is MapsforgeCombination item) EditCombination(item, true);
    }

    private void EditCombination(MapsforgeCombination? item, bool copy)
    {
        if (manifest.Files.Length == 0)
        {
            Status.Text = "请先挂载至少一个 MAP 文件。";
            return;
        }
        var dialog = new MapsforgeCombinationWindow(manifest.Files, item, copy) { Owner = Owner };
        if (dialog.ShowDialog() != true || dialog.Result is not { } result) return;
        Apply(() => Save(manifest with
        {
            Combinations = manifest.Combinations.Where(current => current.Id != result.Id).Append(result).ToArray()
        }, result.Id));
    }

    private async void OnRemoveCombination(object sender, RoutedEventArgs e)
    {
        if (Combinations.SelectedItem is not MapsforgeCombination item) return;
        if (MessageBox.Show(Owner, $"移除地图组合「{item.Name}」？", "移除组合",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            Save(manifest with { Combinations = manifest.Combinations.Where(value => value.Id != item.Id).ToArray() });
            if (settings is not null && settings.Current.MapSources.RemoveAll(source => source.MapsforgeConfigurationId == item.Id) > 0)
            {
                settings.Current.MapLayerStack = MapLayerStackService.Normalize(settings.Current.MapLayerStack, settings.Current.MapSources);
                await SaveSettingsAsync();
            }
        }
        catch (Exception error) when (IsExpected(error)) { Record("移除组合失败", error); }
    }

    private async Task SaveSettingsAsync()
    {
        if (settings is null) return;
        await settings.SaveAsync();
        settings.NotifyMapSettingsChanged();
    }

    private async void OnCache(object sender, RoutedEventArgs e)
    {
        if (settings is null) return;
        var path = Path.Combine(new ApplicationDataPaths().RootDirectory, "MapsforgeMvtCache-v1");
        var capacity = new TextBox { Text = settings.Current.MapsforgeCacheCapacityMb.ToString(), Margin = new Thickness(0, 6, 0, 6) };
        var panel = new StackPanel { Margin = new Thickness(12) };
        var fileList = () => Directory.Exists(path) ? new DirectoryInfo(path).EnumerateFiles("*.tile").ToArray() : [];
        long bytes;
        try { bytes = fileList().Sum(file => file.Length); }
        catch (Exception error) when (IsExpected(error)) { Record("读取缓存目录失败", error); return; }
        panel.Children.Add(new TextBlock { Text = $"占用 {bytes / 1048576d:F1} MB。磁盘缓存容量（MB，0 为关闭）" });
        panel.Children.Add(capacity);
        var clear = new CheckBox { Content = "清除已生成的 MAP 瓦片", Margin = new Thickness(0, 5, 0, 10) };
        panel.Children.Add(clear);
        var dialog = new Window { Title = "MAP 瓦片缓存", Owner = Owner, Content = panel, Width = 380,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var save = new Button { Content = "应用", IsDefault = true };
        save.Click += (_, _) => dialog.DialogResult = true;
        panel.Children.Add(save);
        if (dialog.ShowDialog() != true) return;
        if (!int.TryParse(capacity.Text.Trim(), out int limit) || limit is < 0 or > 16384)
        {
            Status.Text = "请输入 0–16384 MB。";
            return;
        }
        try
        {
            settings.Current.MapsforgeCacheCapacityMb = limit;
            if (clear.IsChecked == true)
                foreach (var file in fileList()) file.Delete();
            await SaveSettingsAsync();
            Record("已保存 MAP 缓存设置。");
        }
        catch (Exception error) when (IsExpected(error)) { Record("更新 MAP 缓存失败", error); }
    }

    private void OnCombinationInfo(object sender, RoutedEventArgs e)
    {
        if (Combinations.SelectedItem is not MapsforgeCombination item) return;
        var info = new StringBuilder($"重叠策略：{MapsforgeCombinationWindow.OverlapLabel(item.Overlap)}\n文件头范围仅用于估计覆盖。\n");
        foreach (var member in item.Members.OrderByDescending(member => member.Priority))
        {
            var file = manifest.Files.FirstOrDefault(value => value.Id == member.FileId);
            info.AppendLine($"{member.Priority} ／ {member.Name} ／ {(member.Enabled ? "启用" : "停用")} ／ {file?.Header.Coverage}");
        }
        ShowText(item.Name, info.ToString());
    }

    private void OnCoverage(object sender, RoutedEventArgs e)
    {
        if (Combinations.SelectedItem is not MapsforgeCombination item) return;
        ShowCoverage(Owner,item,manifest.Files);
    }

    internal static void ShowCoverage(Window? owner, MapsforgeCombination item, IReadOnlyList<MapsforgeFile> files)
    {
        var members = item.Members.Join(files, member => member.FileId, file => file.Id,
            (member, file) => (member, file)).ToArray();
        if (members.Length == 0) return;
        const int width = 680, height = 330, padding = 20;
        var minX = members.Min(entry => entry.file.Header.Coverage.West);
        var maxX = members.Max(entry => entry.file.Header.Coverage.East);
        var minY = members.Min(entry => entry.file.Header.Coverage.South);
        var maxY = members.Max(entry => entry.file.Header.Coverage.North);
        double X(double longitude) => padding + (longitude - minX) / Math.Max(.0001, maxX - minX) * (width - 2 * padding);
        double Y(double latitude) => padding + (maxY - latitude) / Math.Max(.0001, maxY - minY) * (height - 2 * padding);
        var colors = new[] { Colors.RoyalBlue, Colors.DarkOrange, Colors.ForestGreen, Colors.MediumVioletRed, Colors.DarkCyan };
        var canvas = new Canvas { Width = width, Height = height, Background = Brushes.WhiteSmoke };
        string Display(MapsforgeFile file) => UnifiedMapActions.Application.MountedMapName(file.Id,file.Name);
        var selector = new ComboBox { ItemsSource = new[] { "全部成员" }.Concat(members.Select(entry => Display(entry.file))),
            SelectedIndex = 0, MinWidth = 200, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 5) };
        void Draw()
        {
            canvas.Children.Clear();
            for (int i = 0; i < members.Length; i++)
            {
                if (selector.SelectedIndex > 0 && selector.SelectedIndex != i + 1) continue;
                var (member, file) = members[i];
                var coverage = file.Header.Coverage;
                var color = member.Enabled && file.Enabled ? colors[i % colors.Length] : Colors.Gray;
                var rect = new Rectangle
                {
                    Width = Math.Max(1, X(coverage.East) - X(coverage.West)),
                    Height = Math.Max(1, Y(coverage.South) - Y(coverage.North)),
                    Fill = new SolidColorBrush(Color.FromArgb(62, color.R, color.G, color.B)),
                    Stroke = new SolidColorBrush(color), StrokeThickness = 2,
                    ToolTip = $"{Display(file)} · {coverage}"
                };
                if (!member.Enabled || !file.Enabled) rect.StrokeDashArray = new DoubleCollection { 3, 2 };
                Canvas.SetLeft(rect, X(coverage.West));
                Canvas.SetTop(rect, Y(coverage.North));
                canvas.Children.Add(rect);
            }
        }
        selector.SelectionChanged += (_, _) => Draw();
        Draw();
        var content = new StackPanel { Margin = new Thickness(10) };
        content.Children.Add(new TextBlock { Text = "色块为 MAP 文件头范围，叠色表示矩形相交，灰色虚线表示停用。空白及实际要素覆盖请在地图核对。",
            TextWrapping = TextWrapping.Wrap });
        content.Children.Add(selector);
        content.Children.Add(canvas);
        new Window { Title = $"覆盖范围 · {item.Name}", Owner = owner, Width = width + 42,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = content }.ShowDialog();
    }

    private void Apply(Action action)
    {
        try { action(); }
        catch (Exception error) when (IsExpected(error)) { Record("MAP 清单操作失败", error); }
    }

    private static bool IsExpected(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or NotSupportedException or JsonException;

    private void Record(string message, Exception? error = null)
    {
        var entry = error is null ? message : $"{message}：{error.Message}";
        Status.Text = entry;
    }

    private void ShowText(string title, string text)
    {
        var dialog = new Window
        {
            Title = title, Owner = Owner, Width = 620, Height = 380,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new TextBox
            {
                Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(10)
            }
        };
        dialog.ShowDialog();
    }
}
