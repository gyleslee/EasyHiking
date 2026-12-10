using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HikingGuide.Application.Maps;
using HikingGuide.Infrastructure.Maps.Themes;
using Microsoft.Win32;

namespace HikingGuide.App;

public partial class VectorThemePanel : UserControl
{
    private ThemeRegistry? _registry;
    private IGlobalSettingsService? _settings;
    private bool _updating;
    private bool _themeSelectionPending;
    private string? _themeDependencyError;
    private Guid? _requestedConfiguration;
    private readonly Dictionary<string, bool> _options = [];
    private MapsforgeTheme? SelectedTheme => Library.SelectedItems.Count == 1 ? Library.SelectedItem as MapsforgeTheme : null;
    private MapChoice? SelectedConfiguration => Configurations.SelectedItems.Count == 1 ? Configurations.SelectedItem as MapChoice : null;
    private string Mode => Modes.SelectedValue as string ?? SelectedTheme?.DefaultMode ?? "";

    public VectorThemePanel()
    {
        InitializeComponent();
        Library.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) =>
            Dispatcher.BeginInvoke(FinishThemeSelection)), handledEventsToo: true);
        Library.LostMouseCapture += (_, _) =>
        {
            if (Mouse.LeftButton == MouseButtonState.Released)
                Dispatcher.BeginInvoke(FinishThemeSelection);
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _settings is not null)
            {
                _registry ??= ((App)System.Windows.Application.Current).VectorThemes;
                Refresh();
            }
        };
    }

    public void Initialize(IGlobalSettingsService settings) => _settings = settings;
    
    internal void SelectMapCombination(Guid id)
    {
        _requestedConfiguration = id;
        if (Configurations.Items.OfType<MapChoice>().FirstOrDefault(c => c.Id == id) is { } config)
        {
            _requestedConfiguration = null;
            Configurations.UnselectAll();
            Configurations.SelectedItem = config;
        }
    }

    private void Refresh()
    {
        if (_registry is null) return;
        _updating = true;
        try
        {
            Library.ItemsSource = _registry.Themes.OrderBy(t => !ThemeRegistry.IsBuiltIn(t.Id)).ThenBy(t => t.Name).ToArray();
            UpdateTargets(UnifiedMapActions.Application.MapRegistry.Read());
        }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Configurations.ItemsSource = null;
            Status.Text = error.Message;
            return;
        }
        finally { _updating = false; }
        LoadConfiguration();
    }

    internal void SynchronizeTargets(UnifiedMaps.Inventory? inventory)
    {
        if (!IsVisible || _registry is null || inventory is null || _updating) return;
        _updating = true;
        bool changed;
        try { changed = UpdateTargets(inventory); }
        finally { _updating = false; }
        if (changed) LoadConfiguration();
    }

    private bool UpdateTargets(UnifiedMaps.Inventory inventory)
    {
        var choices = MapChoices(inventory);
        if (_requestedConfiguration is null && choices.SequenceEqual(Configurations.Items.OfType<MapChoice>()))
            return false;
        var current = _settings?.Current;
        var active = current?.MapSources.FirstOrDefault(s => s.Id == current.MapLayerStack?.BaseSourceId);
        var before = _requestedConfiguration ?? SelectedConfiguration?.Id ??
            active?.UnifiedCombinationId ?? active?.VectorConfigurationId ?? active?.OfflineCollectionId;
        _requestedConfiguration = null;
        Configurations.ItemsSource = choices;
        Configurations.SelectedItem = choices.FirstOrDefault(c => c.Id == before) ?? choices.FirstOrDefault();
        return true;
    }

    internal static MapChoice[] MapChoices(UnifiedMaps.Inventory inventory)
    {
        static bool CanTheme(UnifiedMapFile? file) =>
            file is { Available: true, Format: UnifiedMapFormat.Gol or UnifiedMapFormat.Map };
        bool HasThemeMap(IEnumerable<UnifiedMapMember> members) =>
            members.Any(member => member.Enabled && CanTheme(inventory.Files.GetValueOrDefault(member.FileId)));
        return inventory.Files.Values.Where(CanTheme).OrderBy(file => file.Name)
            .Select(file => new MapChoice(file.Id, file.Name, true))
            .Concat(inventory.State.Combinations.Where(item => HasThemeMap(item.Members))
                .Select(item => new MapChoice(item.Id, item.Name, true, true)))
            .Concat(inventory.Legacy.Where(item => !inventory.Files.ContainsKey(item.Id) && HasThemeMap(item.Members))
                .Select(item => new MapChoice(item.Id, item.Name, true, true)))
            .DistinctBy(item => item.Id).ToArray();
    }

    private void LoadConfiguration()
    {
        if (_registry is null || _updating) return;
        var bound = SelectedConfiguration is { } config ? _registry.GetExplicitBinding(config.Id) : null;
        _updating = true;
        Library.UnselectAll();
        Library.SelectedItem = _registry.Themes.FirstOrDefault(t => t.Id == bound?.ThemeId) ??
            Library.Items.OfType<MapsforgeTheme>().FirstOrDefault();
        RefreshTheme(bound?.Mode, bound?.Options);
        _updating = false;
        Status.Text = _themeDependencyError ?? _registry.ReadError ?? (SelectedConfiguration switch
        {
            null => "当前没有可用的 GOL 或 MAP 地图。",
            { SupportsTheme: false } => "当前地图没有可应用主题的矢量图层。",
            _ => "点选主题即可应用，显示类别会自动保存。"
        });
    }

    private void RefreshTheme(string? defaultMode = null, IReadOnlyDictionary<string, bool>? fallback = null)
    {
        _themeDependencyError = null;
        if (SelectedTheme is not { } theme)
        {
            Information.Text = Library.SelectedItems.Count > 1 ? "已选中多个主题。" : "主题库为空。";
            Modes.ItemsSource = null;
            Categories.Children.Clear();
            return;
        }
        var package = PersonalPackage(theme, out _themeDependencyError) ?? _registry!.GetPackage(theme.PackageHash);
        var version = theme.DeclaredVersion is { } declared ? $" {declared}" : "";
        Information.Text = $"{theme.Name}{version}  ·  Mapsforge V{theme.Version}\n" +
            $"{theme.AllRules.Count():N0} 条规则，{theme.Modes.Count()} 个模式，" +
            (package is null ? "原始资源包缺失" :
                $"{package.Paths.Count(p => Path.GetExtension(p).ToLowerInvariant() is ".svg" or ".png"):N0} 个图片资源");
        Modes.ItemsSource = theme.Modes.Select(layer => new ModeItem(layer.Id, ModeLabel(layer, theme.Language))).ToArray();
        Modes.SelectedValue = defaultMode ?? theme.DefaultMode;
        if (Modes.SelectedIndex < 0 && Modes.Items.Count > 0) Modes.SelectedIndex = 0;
        LoadCategories(fallback);
    }

    private ThemePackage? PersonalPackage(MapsforgeTheme theme, out string? error)
    {
        error = null;
        if (!_registry!.IsPersonal(theme.Id)) return null;
        try { return _registry.PersonalResources(_registry.OpenPersonal(theme.Id).Source); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or
            UnauthorizedAccessException or System.Xml.XmlException)
        { error = exception.Message; return null; }
    }

    private static string ModeLabel(ThemeStyleLayer layer, string language) =>
        layer.Names.ContainsKey("zh") || layer.Names.ContainsKey("zh-CN") ? layer.Label(language) :
        layer.Id.Split('-').Last() switch
        {
            "hiking" => "徒步", "city" => "城市", "cycling" => "骑行", "mtb" => "山地车",
            _ => layer.Label(language)
        };

    private void LoadCategories(IReadOnlyDictionary<string, bool>? fallback = null)
    {
        _options.Clear();
        if (SelectedTheme is { } theme)
            foreach (var option in fallback ?? _registry!.GetCategoryPreferences(theme.Id, Mode) ?? new Dictionary<string, bool>())
                _options[option.Key] = option.Value;
        RefreshCategories();
    }

    private void RefreshCategories()
    {
        Categories.Children.Clear();
        if (SelectedTheme is not { } theme) return;
        foreach (var option in theme.Select(Mode, _options).Options)
        {
            var box = new CheckBox
            {
                Content = option.Label(theme.Language), IsChecked = _options.GetValueOrDefault(option.Id, option.Enabled),
                Margin = new Thickness(5, 5, 16, 5), ToolTip = option.Id
            };
            box.Click += (_, _) =>
            {
                _options[option.Id] = box.IsChecked == true;
                Apply(rememberCategories: true);
            };
            Categories.Children.Add(box);
        }
    }

    private void SelectConfiguration(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        if (Configurations.SelectedItems.Count > 1)
        {
            Status.Text = $"已选中 {Configurations.SelectedItems.Count} 张地图。请选择一个主题进行应用。";
            return;
        }
        LoadConfiguration();
    }
    private void SelectTheme(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        _themeSelectionPending = true;
        if (Mouse.LeftButton == MouseButtonState.Released) FinishThemeSelection();
    }

    private void FinishThemeSelection()
    {
        if (!_themeSelectionPending || _updating) return;
        _themeSelectionPending = false;
        _updating = true;
        try { RefreshTheme(); }
        finally { _updating = false; }
        if (SelectedTheme is not null) Apply();
        else if (Library.SelectedItems.Count > 1) Status.Text = "已选中多个主题。应用、编辑或移除时请选择一个主题。";
    }
    private void SelectMode(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        LoadCategories();
        Apply();
    }

    private void Import(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Mapsforge 主题 (*.zip;*.xml)|*.zip;*.xml", Multiselect = true };
        if (dialog.ShowDialog() != true) return;
        Run(() =>
        {
            foreach (string file in dialog.FileNames) _registry!.Import(file);
            Refresh();
            Status.Text = "已导入主题，点选即可应用到当前地图。";
        });
    }

    private void OpenEditor(object sender, RoutedEventArgs e)
    {
        if (Library.SelectedItems.Count > 1 || Configurations.SelectedItems.Count > 1) return;
        if (System.Windows.Application.Current.MainWindow is not MainWindow main || _registry is null || _settings is null) return;
        var theme=SelectedTheme;
        var mode=Mode;
        var options=new Dictionary<string,bool>(_options);
        var configId=SelectedConfiguration is { SupportsTheme: true } selected ? selected.Id : (Guid?)null;
        var dialog=Window.GetWindow(this);
        if (dialog is null) return;
        dialog.Closed += (_,_)=>main.Dispatcher.BeginInvoke(()=>
            main.OpenThemeWorkspace(_registry,_settings,theme,mode,options,configId));
        dialog.Close();
    }

    private void Remove(object sender, RoutedEventArgs e)
    {
        if (SelectedTheme is { } selected && ThemeRegistry.IsBuiltIn(selected.Id))
        { Status.Text = "默认主题不可移除，可在编辑器中另存为个人主题。"; return; }
        if (SelectedTheme is not { } theme || _registry is null) return;
        bool personal = _registry.IsPersonal(theme.Id);
        string message = personal
            ? $"移除个人主题「{theme.Name}」？已使用此主题的地图会切回默认主题。"
            : $"移除「{theme.Name}」所在的主题包？仍有个人副本依赖的资源会保留。";
        if (MessageBox.Show(message, personal ? "移除个人主题" : "移除主题包",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Run(() => { _registry!.Remove(theme.Id); Refresh(); _settings!.NotifyMapSettingsChanged(); });
    }

    private void Apply(bool rememberCategories = false)
    {
        var targets = Configurations.SelectedItems.OfType<MapChoice>().Where(map => map.SupportsTheme).ToArray();
        if (SelectedTheme is not { } theme || targets.Length == 0)
        { Status.Text = "请选择主题和可应用主题的地图。"; return; }
        if (_themeDependencyError is { } error) { Status.Text = error + " 可在此移除此个人主题。"; return; }
        Run(() =>
        {
            foreach (var target in targets)
                _registry!.SetBinding(target.Id, new(theme.Id, Mode, new(_options)), rememberCategories);
            _settings!.NotifyMapSettingsChanged();
            Status.Text = targets.Length == 1 ? $"「{targets[0].Name}」已应用「{theme.Name}」。" :
                $"已为 {targets.Length} 张地图应用「{theme.Name}」。";
        });
    }

    private void ShowReport(object sender, RoutedEventArgs e)
    {
        if (SelectedTheme is not { } theme) return;
        Run(() =>
        {
            var style = _registry!.Inspect(theme, Mode, _options);
            var body = $"{theme.Name} · {theme.XmlPath}\nSHA256 {theme.PackageHash}\n" +
                $"编译图层 {style.Layers.Length:N0}，图片 {style.Images.Length:N0}，兼容项 {style.Diagnostics.Length:N0}\n\n" +
                string.Join("\n", style.Diagnostics.Select(d => $"{d.RuleId}  {d.Feature}  {d.Message}"));
            new Window
            {
                Owner = Window.GetWindow(this), Title = "矢量主题兼容性", Width = 850, Height = 580,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new TextBox { Text = body, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(12) }
            }.ShowDialog();
        });
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Xml.XmlException or UnauthorizedAccessException or ArgumentException)
        { Status.Text = error.Message; }
    }

    private sealed record ModeItem(string Id, string Label);
    internal sealed record MapChoice(Guid Id, string Name, bool SupportsTheme, bool IsCombination = false)
    {
        public string DisplayName => IsCombination && !Name.StartsWith("（组合）", StringComparison.Ordinal) ? "（组合）" + Name : Name;
    }
}
