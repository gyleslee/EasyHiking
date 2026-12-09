using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HikingGuide.App.Services;
using HikingGuide.Application.Maps;
using HikingGuide.Infrastructure.Maps.Themes;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Win32;

namespace HikingGuide.App;

internal sealed partial class ThemeWorkspace
{
    private readonly MainWindow _window;
    private readonly ThemeRegistry _registry;
    private readonly IGlobalSettingsService _settings;
    private readonly WebViewMapBridge _bridge;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private readonly TextBox _search = new() { ToolTip = "搜索中文名称、类别或 OSM 标签（例如 tourism=camp_site）" };
    private readonly TreeView _catalog = new() { BorderThickness = new(0) };
    private readonly ComboBox _themes = new() { DisplayMemberPath = "Name" };
    private readonly ComboBox _slots = new() { ItemsSource = new[] { "底图", "叠加层1", "叠加层2" } };
    private readonly StyleSection _shape = new("shape", "地物外观");
    private readonly StyleSection _name = new("name", "名称标注");
    private readonly StackPanel _fields = new();
    private readonly TextBlock _heading = new() { FontSize = 21, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _context = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 3, 0, 7) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 5, 0, 0) };
    private readonly Button _undo;
    private readonly Button _redo;
    private readonly Dictionary<(string, string), ThemeVisualStyle> _observed = new();
    private readonly ThemeReferenceCatalog _reference = new(Path.Combine(new ApplicationDataPaths().RootDirectory, "VectorThemes"));
    private readonly Dictionary<string, bool> _options;
    private readonly HashSet<string> _openGroups = new(StringComparer.Ordinal);
    private readonly string _presetFile = Path.Combine(new ApplicationDataPaths().RootDirectory, "VectorThemes", "visual-style-presets.json");
    private string PersonalIconDirectory => Path.Combine(Path.GetDirectoryName(_presetFile)!, "UserIcons");
    private List<PersonalPreset> _personalPresets = [];
    private MapsforgeTheme? _theme;
    private ThemeEditDocument? _document;
    private CompiledTheme? _compiled;
    private ThemeFeatureKind _feature = ThemeFeatureCatalog.All.First(f => f.Source == "waterways" && f.Value == "river");
    private sealed class StyleSection(string channel, string title)
    {
        public string Channel { get; } = channel;
        public string Title { get; } = title;
        public StackPanel Fields { get; } = new();
        public ThemeVisualStyle Style { get; set; } = null!;
        public string? PartId { get; set; }
        public bool RangeOpen { get; set; }
    }
    private Task<IReadOnlyList<ThemeIconOption>>? _icons;
    private Task<IReadOnlyList<ThemeIconOption>>? _patterns;
    private string? _objectName;
    private string _mode;
    private bool _updating, _closed, _compare;
    private long _sequence;
    private int _matches;
    private double _displayZoom = 14;
    private JsonElement? _pickedTags;
    private KeyValuePair<string, string>[] _refinements = [];
    private bool _scopeOpen = true;
    private readonly HashSet<string> _expandedChoices = [];
    private readonly List<Expander> _choiceControls = [];

    internal FrameworkElement Left { get; }
    internal FrameworkElement Right { get; }
    internal event Action? CloseRequested;
    internal Action? ToggleLeft { get; set; }
    internal Action? ToggleRight { get; set; }
    private string Slot => _slots.SelectedIndex switch { 1 => "overlay1", 2 => "overlay2", _ => "base" };

    private MapsforgeTheme? Current => _document?.Parse() ?? _theme;

    public ThemeWorkspace(MainWindow window, ThemeRegistry registry, IGlobalSettingsService settings,
        WebViewMapBridge bridge, MapsforgeTheme? theme, string mode, Dictionary<string, bool> options, int initialSlot = 0)
    {
        _window = window;
        _registry = registry;
        _settings = settings;
        _bridge = bridge;
        _theme = theme;
        _mode = mode;
        _options = new(options);
        _feature = _reference.Features.First(feature => feature.Id == _feature.Id);
        _slots.SelectedIndex = initialSlot;

        if (File.Exists(_presetFile))
        {
            try
            {
                if (new FileInfo(_presetFile).Length <= 16 * 1024 * 1024)
                    _personalPresets = JsonSerializer.Deserialize<List<PersonalPreset>>(File.ReadAllText(_presetFile)) ?? [];
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                _status.Text = "个人样式预设无法读取。";
            }
        }
        if (theme is not null && registry.IsPersonal(theme.Id)) _document = registry.OpenPersonal(theme.Id);
        _bridge.ThemeFeatureSelected += OnFeature;
        _timer.Tick += async (_, _) => { _timer.Stop(); await PreviewAsync(); };

        var left = new DockPanel();
        var top = new StackPanel();
        top.Children.Add(new TextBlock { Text = "地物样式编辑器", FontSize = 18, FontWeight = FontWeights.SemiBold });
        top.Children.Add(Buttons(Button("退出编辑器", () => CloseRequested?.Invoke())));
        top.Children.Add(new TextBlock { Text = "选地物，或直接点地图上的地物", TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 5) });
        top.Children.Add(_search);
        DockPanel.SetDock(top, Dock.Top);
        left.Children.Add(top);
        left.Children.Add(_catalog);
        Left = Panel(left);

        var right = new DockPanel();
        var actions = new StackPanel();
        actions.Children.Add(Row("显示主题", _themes));
        actions.Children.Add(Row("地图图层", _slots));
        _undo = Button("撤销", () => History(false));
        _redo = Button("重做", () => History(true));
        actions.Children.Add(Buttons(_undo, _redo, Button("原样对比", Compare)));
        actions.Children.Add(Buttons(Button("保存个人主题", () => Save(false)), Button("保存并应用", () => Save(true))));
        actions.Children.Add(Buttons(Button("另存主题…", CopyPrompt), Button("导出…", Export)));
        actions.Children.Add(_status);
        DockPanel.SetDock(actions, Dock.Top);
        right.Children.Add(actions);
        var form = new StackPanel { Margin = new(0, 9, 0, 0) };
        form.Children.Add(_heading);
        form.Children.Add(_context);

        form.Children.Add(_fields);
        right.Children.Add(CreatePresetTabs(form));
        Right = Panel(right);

        _search.TextChanged += (_, _) => RefreshCatalog();
        _catalog.SelectedItemChanged += (_, e) =>
        {
            if (!_updating && e.NewValue is TreeViewItem { Tag: ThemeFeatureKind feature } && feature.Id != _feature.Id)
                SelectFeature(feature, alignCatalog: false);
        };

        _slots.SelectionChanged += (_, _) => { if (!_updating) { _observed.Clear(); _pickedTags = null; LoadStyle(); QueuePreview(); } };
        _themes.SelectionChanged += (_, _) => { if (!_updating) Run(ChangeTheme); };
        RefreshThemes(theme?.Id);
        RefreshCatalog();
        LoadStyle();
        _status.Text = _reference.Error is null ? "" : "Vespucci 参考库无法读取：" + _reference.Error;
    }

    internal void Start() => RunAsync(async () =>
    {
        await Send("ThemeEditorMode", new { enabled = true });
        await PreviewAsync();
    });

    private void RefreshThemes(string? selected)
    {
        _updating = true;
        try
        {
            _themes.ItemsSource = _registry.Themes.OrderBy(t => !ThemeRegistry.IsBuiltIn(t.Id)).ThenBy(t => t.Name, StringComparer.CurrentCulture).ToArray();
            _themes.SelectedItem = _themes.Items.OfType<MapsforgeTheme>().FirstOrDefault(t => t.Id == selected);
        }
        finally { _updating = false; }
    }

    private void ChangeTheme()
    {
        if (_themes.SelectedItem is not MapsforgeTheme selected) return;
        if (!CanClose()) { RefreshThemes(Current?.Id); return; }
        _theme = selected;
        _document = _registry.IsPersonal(selected.Id) ? _registry.OpenPersonal(selected.Id) : null;
        _mode = selected.DefaultMode;
        _options.Clear();
        _observed.Clear();
        _compare = false;
        LoadStyle();
        QueuePreview();
    }

    private void RefreshCatalog()
    {
        _updating = true;
        try
        {
            foreach (var item in _catalog.Items.OfType<TreeViewItem>()
                         .SelectMany(group => group.Items.OfType<TreeViewItem>().Where(item => item.Tag is string).Prepend(group)))
            {
                if (item.Tag is not string id) continue;
                if (item.IsExpanded) _openGroups.Add(id);
                else _openGroups.Remove(id);
            }
            _catalog.Items.Clear();
            string query = _search.Text.Trim();
            foreach (var group in _reference.Features.Append(_feature).DistinctBy(f => f.Id)
                         .Where(f => query.Length == 0 || f.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                             || f.Group.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                             || f.Category.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                             || $"{f.Key}={f.Value}".Contains(query, StringComparison.OrdinalIgnoreCase)).GroupBy(f => f.Group))
            {
                var header = new TreeViewItem { Header = group.Key, Tag = group.Key,
                    IsExpanded = query.Length > 0 || group.Key == _feature.Group || _openGroups.Contains(group.Key) };
                _catalog.Items.Add(header);
                foreach (var category in group.GroupBy(feature => feature.Category))
                {
                    var parent = header;
                    if (category.Key.Length > 0 && category.Key != group.Key)
                    {
                        var id = group.Key + "/" + category.Key;
                        parent = new TreeViewItem { Header = category.Key, Tag = id,
                            IsExpanded = query.Length > 0 || category.Any(feature => feature.Id == _feature.Id) || _openGroups.Contains(id) };
                        header.Items.Add(parent);
                    }
                    foreach (var feature in category)
                        parent.Items.Add(new TreeViewItem
                        {
                            Header = $"{feature.Name} · {feature.Geometry}", Tag = feature,
                            ToolTip = $"{feature.Key}={feature.Value}", IsSelected = feature.Id == _feature.Id
                        });
                }
            }
        }
        finally { _updating = false; }
    }

    private void SelectFeature(ThemeFeatureKind feature, string? objectName = null, bool alignCatalog = true)
    {
        if (objectName is null)
        {
            _shape.PartId = _name.PartId = null;
            _observed.Clear();
            _pickedTags = null;
            _refinements = [];
        }
        _feature = feature;
        _objectName = objectName;
        if (alignCatalog)
        {
            if (_search.Text.Length > 0) _search.Clear();
            RefreshCatalog();
            if (_catalog.SelectedItem is TreeViewItem row) row.BringIntoView();
        }
        LoadStyle();
    }

    private void LoadStyle()
    {
        foreach (var section in new[] { _shape, _name })
        {
            var channel = section.Channel;
            var rule = _document is null || _compare ? null : ThemeFeatureCatalog.FindStyle(_document, _feature, channel);
            section.Style = _observed.GetValueOrDefault((_feature.Id, channel)) ??
                (rule is not null ? ReadEditableStyle(rule, section) : ReadThemeStyle(section));
        }
        _heading.Text = _feature.Name;
        _context.Text = string.Join(" · ", new[] { _objectName, _feature.Group, _feature.Category, $"{_feature.Key}={_feature.Value}",
                _pickedTags.HasValue ? $"Z{Math.Floor(_displayZoom)}" : null }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct());
        BuildFields();
        RefreshPresetLibrary();
        UpdateHistory();
    }

    private void BuildFields()
    {
        _choiceControls.Clear();
        _fields.Children.Clear();
        bool readOnly = _theme is { } builtIn && ThemeRegistry.IsBuiltIn(builtIn.Id) && _document is null;
        if (readOnly)
            _fields.Children.Add(new TextBlock { Text = "默认主题为只读。点击「另存主题…」创建可编辑副本。", TextWrapping = TextWrapping.Wrap });
        AddFeatureScope();
        if (!readOnly) _fields.Children.Add(Row("样式预设", CreatePresetCombo()));
        foreach (var section in new[] { _shape, _name })
        {
            section.Fields.Children.Clear();
            section.Fields.IsEnabled = !readOnly;
            _fields.Children.Add(new GroupBox { Header = section.Title, Content = section.Fields,
                Margin = new(0, 6, 0, 0), Padding = new(5, 2, 5, 4) });
            BuildSection(section);
        }
        if (!readOnly) _fields.Children.Add(Buttons(Button("保存为个人样式…", () => Run(SavePreset))));
    }

    private void AddFeatureScope()
    {
        if (_refinements.Length == 0) return;
        var tags = new StackPanel();
        tags.Children.Add(new TextBlock { Text = $"{_feature.Key}={_feature.Value}", Margin = new(4, 3, 0, 3) });
        foreach (var tag in _refinements)
        {
            var check = new CheckBox { IsChecked = _feature.Tags.Contains(tag), Margin = new(4, 2, 0, 2),
                Content = new TextBlock { Text = $"{tag.Key}={tag.Value}", TextWrapping = TextWrapping.Wrap } };
            check.Click += (_, _) =>
            {
                var prior = _feature;
                var selected = _refinements.Where(item => item.Key == tag.Key ? check.IsChecked == true : prior.Tags.Contains(item)).ToArray();
                _feature = prior with { Tags = selected };
                _shape.PartId = _name.PartId = null;
                foreach (var section in new[] { _shape, _name })
                    if (_observed.TryGetValue((prior.Id, section.Channel), out var style))
                        _observed[(_feature.Id, section.Channel)] = style;
                LoadStyle();
            };
            tags.Children.Add(check);
        }
        var scope = new Expander { Header = _feature.Tags.Count == 0 ? "作用范围 · 所有同类地物" :
            $"作用范围 · 同时匹配 {_feature.Tags.Count} 个附加标签", Content = tags, IsExpanded = _scopeOpen,
            Margin = new(0, 3, 0, 3) };
        scope.Expanded += (_, _) => _scopeOpen = true;
        scope.Collapsed += (_, _) => _scopeOpen = false;
        _fields.Children.Add(scope);
    }

    private void BuildSection(StyleSection section)
    {
        bool label = section.Channel == "name";
        bool point = !label && _feature.Geometry == "点", area = !label && _feature.Geometry == "面";
        string color = label ? "文字颜色" : area ? "填充颜色" : point ? "标记颜色" : "主线颜色";

        AddCompoundPartSelector(section);
        var visible = new CheckBox { IsChecked = section.Style.Visible, VerticalAlignment = VerticalAlignment.Center };
        visible.Click += (_, _) => Run(() => Apply(section, section.Style with { Visible = visible.IsChecked == true }));
        section.Fields.Children.Add(Row(label ? "显示名称" : "显示地物", visible));
        if (!section.Style.Visible)
        {
            section.Fields.Children.Add(new TextBlock { Text = "当前层级没有匹配的样式。", TextWrapping = TextWrapping.Wrap });
            section.Fields.Children.Add(Buttons(Button("恢复主题原样", () => Run(() => RestoreStyle(section)))));
            return;
        }
        if (point)
            section.Fields.Children.Add(Buttons(Button("打开图标库…", () => RunAsync(() => ChooseImageAsync(section, false))),
                Button("改用圆点", () => Run(() => Apply(section, section.Style with { Icon = null })))));
        if (point && section.Style.Icon is { } icon)
        {
            section.Fields.Children.Add(Row("当前图标", new TextBlock { Text = Path.GetFileName(icon), TextWrapping = TextWrapping.Wrap }));
            var tint = new CheckBox { IsChecked = section.Style.TintIcon };
            tint.Click += (_, _) => Run(() => Apply(section, section.Style with { TintIcon = tint.IsChecked == true }));
            section.Fields.Children.Add(Row("图标着色", tint));
            if (section.Style.TintIcon) AddColor(section, "图标颜色", section.Style.Color, value => section.Style with { Color = value });
        }
        if (area)
        {
            section.Fields.Children.Add(Buttons(Button("选择填充纹理…", () => RunAsync(() => ChooseImageAsync(section, true))),
                Button("清除纹理", () => Run(() => Apply(section, section.Style with { Icon = null })))));
            if (section.Style.Icon is { } texture)
            {
                section.Fields.Children.Add(Row("当前纹理", new TextBlock { Text = Path.GetFileName(texture), TextWrapping = TextWrapping.Wrap }));
                AddNumber(section, "纹理尺寸", section.Style.Size, 2, 256, value => section.Style with { Size = value });
            }
        }
        if (!point || section.Style.Icon is null)
        {
            AddColor(section, color, section.Style.Color, value => section.Style with { Color = value });
            AddColor(section, "描边颜色", section.Style.Outline, value => section.Style with { Outline = value });
            AddNumber(section, "描边宽度", section.Style.Border, 0, 6, value => section.Style with { Border = value });
        }
        if (!area) AddNumber(section, label ? "文字大小" : point ? "标记大小" : "线宽", section.Style.Size,
            point || label ? 4 : .1, point || label ? 64 : 28, value => section.Style with { Size = value });
        if (!label && !point && !area)
        {
            var patterns = new List<(string, string)> { ("solid", "实线"), ("dash", "短虚线"), ("long-dash", "长虚线"),
                ("dot", "点线"), ("dash-dot", "点划线") };
            if (section.Style.Pattern == "custom" && !string.IsNullOrWhiteSpace(section.Style.DashArray))
                patterns.Add(("custom", $"原始段长（{section.Style.DashArray}）"));
            section.Fields.Children.Add(ChoiceRow("线型", patterns.ToArray(), section.Style.Pattern,
                value => Apply(section, section.Style with { Pattern = value }),
                value => LineChoiceSample("线型", value, section.Style)));
            section.Fields.Children.Add(ChoiceRow("线端", [("round", "圆头"), ("butt", "平头"), ("square", "方头")], section.Style.LineCap,
                value => Apply(section, section.Style with { LineCap = value }),
                value => LineChoiceSample("线端", value, section.Style)));
            section.Fields.Children.Add(ChoiceRow("转角", [("round", "圆角"), ("bevel", "斜角"), ("miter", "尖角")], section.Style.LineJoin,
                value => Apply(section, section.Style with { LineJoin = value }),
                value => LineChoiceSample("转角", value, section.Style)));
        }
        if (label && _feature.Geometry != "线")
        {
            section.Fields.Children.Add(ChoiceRow("名称位置", [("auto", "自动"), ("above", "上方"), ("below", "下方"),
                ("left", "左侧"), ("right", "右侧"), ("center", "居中"), ("above_left", "左上"),
                ("above_right", "右上"), ("below_left", "左下"), ("below_right", "右下")],
                section.Style.Position ?? "auto", value => Apply(section, section.Style with { Position = value })));
            AddNumber(section, "换行宽度", section.Style.WrapWidth, 0, 2000, value => section.Style with { WrapWidth = value });
        }
        if (label)
        {
            section.Fields.Children.Add(ChoiceRow("字体", [("sans_serif", "无衬线"), ("serif", "衬线"), ("monospace", "等宽")],
                section.Style.FontFamily ?? "sans_serif", value => Apply(section, section.Style with { FontFamily = value }),
                value => TextChoiceSample(value, section.Style.FontStyle)));
            section.Fields.Children.Add(ChoiceRow("字形", [("normal", "常规"), ("bold", "粗体"), ("italic", "斜体"), ("bold_italic", "粗斜体")],
                section.Style.FontStyle ?? "normal", value => Apply(section, section.Style with { FontStyle = value }),
                value => TextChoiceSample(section.Style.FontFamily, value)));
        }
        AddNumber(section, area ? "描边不透明度 %" : "不透明度 %", section.Style.Opacity, 0, 100, value =>
            section.Style with { Opacity = (int)Math.Round(value), FillOpacity = area ? section.Style.FillOpacity ?? section.Style.Opacity : section.Style.FillOpacity });
        if (area) AddNumber(section, "填充不透明度 %", section.Style.FillOpacity ?? section.Style.Opacity, 0, 100,
            value => section.Style with { FillOpacity = (int)Math.Round(value) });
        var levels = Enumerable.Range(0, 23).Select(i => (i.ToString(CultureInfo.InvariantCulture), $"Z{i}")).ToArray();
        var range = new StackPanel();
        range.Children.Add(ChoiceRow("最小层级", levels, section.Style.Min.ToString(CultureInfo.InvariantCulture), value =>
        {
            int min = int.Parse(value, CultureInfo.InvariantCulture);
            Apply(section, section.Style with { Min = min, Max = Math.Max(min, section.Style.Max) });
        }, stateKey: section.Channel + ":min"));
        range.Children.Add(ChoiceRow("最大层级", levels, section.Style.Max.ToString(CultureInfo.InvariantCulture), value =>
        {
            int max = int.Parse(value, CultureInfo.InvariantCulture);
            Apply(section, section.Style with { Max = max, Min = Math.Min(max, section.Style.Min) });
        }, stateKey: section.Channel + ":max"));
        var expander = new Expander { Header = "显示范围", Content = range, IsExpanded = section.RangeOpen };
        expander.Expanded += (_, _) => section.RangeOpen = true;
        expander.Collapsed += (_, _) => section.RangeOpen = false;
        section.Fields.Children.Add(expander);
        section.Fields.Children.Add(Buttons(Button("新建空白样式", () => Run(() => Apply(section, ThemeVisualStyle.Default(_feature, section.Channel), replaceChannel: true))),
            Button("恢复主题原样", () => Run(() => RestoreStyle(section)))));

    }

    private void AddColor(StyleSection section, string label, string hex, Func<string, ThemeVisualStyle> change)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new Border { Width = 18, Height = 14, CornerRadius = new(2), Margin = new(0, 0, 6, 0),
            BorderBrush = Brushes.DarkGray, BorderThickness = new(1),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)) });
        content.Children.Add(new TextBlock { Text = "选择颜色" });
        var button = Button("", () => Run(() =>
        {
            var dialog = new TrackColorWindow(hex) { Owner = _window, Title = label };
            if (dialog.ShowDialog() == true) Apply(section, change(dialog.SelectedColor));
        }));
        button.Content = content;
        section.Fields.Children.Add(Row(label, button));
    }

    private void AddNumber(StyleSection section, string label, double current, double min, double max, Func<double, ThemeVisualStyle> change)
    {
        var field = new TextBox { Text = current.ToString("0.###", CultureInfo.CurrentCulture), MinWidth = 56 };
        string initial = field.Text;
        var feature = _feature;

        void Commit()
        {
            if (field.Text == initial || feature.Id != _feature.Id) return;
            if (!double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) ||
                !double.IsFinite(value) || value < min || value > max)
            {
                _status.Text = $"{label}请输入 {min}–{max} 之间的数值。";
                return;
            }
            initial = field.Text;
            Run(() => Apply(section, change(value), false));
        }
        field.LostKeyboardFocus += (_, _) => Commit();
        field.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Commit(); } };
        section.Fields.Children.Add(Row(label, field));
    }

    private FrameworkElement ChoiceRow(string label, (string Id, string Label)[] options, string selected,
        Action<string> change, Func<string, FrameworkElement>? sample = null, string? stateKey = null)
    {
        var key = stateKey ?? label;
        var values = new StackPanel();
        var chooser = new Expander
        {
            Header = options.FirstOrDefault(item => item.Id == selected).Label ?? selected,
            Padding = new(3), Background = Brushes.WhiteSmoke,
            IsExpanded = _expandedChoices.Contains(key),
            Content = new ScrollViewer { Content = values, MaxHeight = 192, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        System.Windows.Automation.AutomationProperties.SetName(chooser, label);
        _choiceControls.Add(chooser);
        chooser.Expanded += (_, e) => { if (e.Source == chooser) _expandedChoices.Add(key); };
        chooser.Collapsed += (_, e) => { if (e.Source == chooser) _expandedChoices.Remove(key); };
        chooser.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || !chooser.IsExpanded) return;
            chooser.IsExpanded = false;
            chooser.Focus();
            e.Handled = true;
        };
        foreach (var (id, title) in options)
        {
            var display = new DockPanel();
            if (sample?.Invoke(id) is { } example)
            {
                DockPanel.SetDock(example, Dock.Right);
                display.Children.Add(example);
            }
            display.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center,
                FontWeight = id == selected ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap });
            var button = Button(title, () =>
            {
                if (id != selected) Run(() => change(id));
            });
            button.Content = display;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Margin = new(0, 0, 0, 2);
            System.Windows.Automation.AutomationProperties.SetName(button, title);
            values.Children.Add(button);
        }
        return Row(label, chooser);
    }

    private static FrameworkElement LineChoiceSample(string label, string value, ThemeVisualStyle style)
    {
        PenLineCap cap = (label == "线端" ? value : style.LineCap) switch
        {
            "round" => PenLineCap.Round, "square" => PenLineCap.Square, _ => PenLineCap.Flat
        };
        var sample = new System.Windows.Shapes.Path
        {
            Width = 54, Height = 20, Margin = new(5, 0, 0, 0),
            Data = Geometry.Parse(label == "转角" ? "M4,15 L23,5 L48,15" : "M5,10 L49,10"),
            Stroke = Brushes.SteelBlue, StrokeThickness = label == "线端" ? 5 : 3,
            StrokeStartLineCap = cap, StrokeEndLineCap = cap, StrokeDashCap = cap,
            StrokeLineJoin = value switch { "bevel" => PenLineJoin.Bevel, "miter" => PenLineJoin.Miter, _ => PenLineJoin.Round }
        };
        if (label == "线型" && ThemeVisualStyle.DashPattern(value, style.DashArray) is { } pattern)
        {
            var lengths = pattern.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (lengths.All(length => double.TryParse(length, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) &&
                double.IsFinite(n) && n >= 0))
                sample.StrokeDashArray = new DoubleCollection(lengths.Select(length =>
                    double.Parse(length, CultureInfo.InvariantCulture) / sample.StrokeThickness));
        }
        return sample;
    }

    private static FrameworkElement TextChoiceSample(string? family, string? style) =>
        new TextBlock { Text = "山径 Aa", Width = 54, Margin = new(5, 0, 0, 0),
            FontFamily = new(family switch { "serif" => "Times New Roman, SimSun", "monospace" => "Consolas, Microsoft YaHei",
                _ => "Arial, Microsoft YaHei" }),
            FontWeight = style is "bold" or "bold_italic" ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = style is "italic" or "bold_italic" ? FontStyles.Italic : FontStyles.Normal };

    private ThemeEditDocument EnsureDocument()
    {
        if (_document is not null) return _document;
        if (_theme is { } theme && ThemeRegistry.IsBuiltIn(theme.Id))
            throw new InvalidOperationException("默认主题为只读，请先点击「另存主题…」。");
        string name = (_theme?.Name ?? "离线地图") + " · 我的样式";
        return _document = _theme is null ? ThemeEditDocument.Blank(name, ThemePackage.EmptyHash) : ThemeEditDocument.Copy(_theme, name);
    }

    private void Apply(StyleSection section, ThemeVisualStyle style, bool refresh = true, bool replaceChannel = false)
    {
        var document = EnsureDocument();
        _compare = false;
        if (replaceChannel || !TryEditCompoundPart(document, section, style))
            ThemeFeatureCatalog.SetStyle(document, _feature, section.Channel, style.Min, style.Max,
                style.Instructions(_feature, section.Channel, document.Root.Name.Namespace));
        section.Style = style;
        _observed.Remove((_feature.Id, section.Channel));
        if (refresh) LoadStyle();
        UpdateHistory();
        _status.Text = "正在预览个人修改。";
        QueuePreview();
    }

    private void RestoreStyle(StyleSection section)
    {
        if (_document is null || ThemeFeatureCatalog.FindStyle(_document, _feature, section.Channel) is not { } rule) return;
        _document.Remove(ThemeEditDocument.NodeId(rule));
        _observed.Remove((_feature.Id, section.Channel));
        _pickedTags = null;
        LoadStyle();
        QueuePreview();
    }

    private void UpdateHistory()
    {
        _undo.IsEnabled = _document?.CanUndo == true;
        _redo.IsEnabled = _document?.CanRedo == true;
    }

    private void OnFeature(JsonElement message)
    {
        _matches = 0;
        if (!message.TryGetProperty("found", out var found) || !found.GetBoolean())
        {
            _status.Text = "此处没有可编辑的矢量地物。";
            return;
        }
        var tags = message.GetProperty("properties");
        if (ThemeFeatureCatalog.Resolve(message.GetProperty("sourceLayer").GetString(), tags, _reference.Features,
                ReadText(message, "geometry")) is not { } feature)
        {
            _status.Text = "此地物的标签暂未纳入样式编辑。";
            return;
        }
        Run(() =>
        {
            string? layerSlot = message.GetProperty("slot").GetString();
            if (layerSlot != Slot)
            {
                _status.Text = $"该地物在{(layerSlot == "base" ? "底图" : layerSlot == "overlay1" ? "叠加层1" : "叠加层2")}。请先选择对应地图图层。";
                return;
            }
            var hits = message.GetProperty("layers");
            _matches = hits.GetArrayLength();
            _observed.Clear();
            _refinements = ThemeFeatureCatalog.Refinements(feature, tags);
            feature = feature with { Tags = _refinements };
            _pickedTags = tags.Clone();
            if (message.TryGetProperty("zoom", out var zoom) && zoom.TryGetDouble(out double currentZoom))
                _displayZoom = currentZoom;
            ReadExistingPaint(feature, hits);
            if (_feature.Id != feature.Id) _shape.PartId = _name.PartId = null;
            foreach (var section in new[] { _shape, _name })
                if (_document is not null && ThemeFeatureCatalog.FindStyle(_document, feature, section.Channel) is { } rule)
                    SelectRenderedPart(section, rule, hits, feature);
            SelectFeature(feature, ReadText(tags, "name:zh") ?? ReadText(tags, "name") ?? feature.Name);
            _status.Text = "调整会直接在地图中预览。";
        });
    }

    private MapsforgeTheme? DisplayedTheme => _compare && _document is not null
        ? _registry.ComparisonTheme(_document) ?? Current
        : Current;

    private void SelectRenderedPart(StyleSection section, XElement rule, JsonElement hits, ThemeFeatureKind feature)
    {
        if (rule.Attribute(ThemeFeatureCatalog.Compound) is null) return;
        var ids = hits.EnumerateArray().Select(hit => hit.GetProperty("id").GetString()).OfType<string>().ToArray();
        var active = EditableParts(rule).Where(item =>
            ids.Any(id => id.StartsWith(ThemeEditDocument.NodeId(item) + "-", StringComparison.Ordinal))).ToArray();
        var match = feature.Geometry == "面" && section == _shape
            ? active.LastOrDefault(item => item.Name.LocalName == "area" && item.Attribute("fill") is { } color &&
                ColorAlpha(color.Value, mapsforge: true) > 0) ?? active.LastOrDefault()
            : active.LastOrDefault();
        section.PartId = match is null ? null : ThemeEditDocument.NodeId(match);
        if (match is not null) _observed.Remove((feature.Id, section.Channel));
    }

    private ThemeVisualStyle ReadThemeStyle(StyleSection section)
    {
        var basis = ThemeVisualStyle.Default(_feature, section.Channel) with { Visible = false };
        if (_pickedTags.HasValue || DisplayedTheme is not { } theme) return basis;
        var passes = ThemeImportedStyles.ReadCurrent(_feature, theme, _mode, _options);
        var active = (section == _name ? passes.Names : passes.Shape)
            .Where(pass => pass.Min <= _displayZoom && pass.Max + 1 > _displayZoom &&
                pass.Conditions.All(condition => ThemeImportedStyles.MatchesPreview(condition, _feature)))
            .SelectMany(pass => pass.Instructions.Select(item => (Item: item, pass.Min, pass.Max))).ToArray();
        var visual = active.LastOrDefault();
        if (visual.Item is null) return basis;
        var style = VisualStyle(visual.Item, visual.Min, visual.Max, section.Channel);
        if (_feature.Geometry == "面" && section == _shape)
        {
            var fill = active.LastOrDefault(item => item.Item.Name.LocalName == "area" &&
                ColorAlpha((string?)item.Item.Attribute("fill"), mapsforge: true) > 0 &&
                item.Item.Attribute("fill") is not null);
            var texture = active.LastOrDefault(item => item.Item.Name.LocalName == "area" &&
                item.Item.Attribute("src") is not null);
            if (fill.Item is not null) style = VisualStyle(fill.Item, fill.Min, fill.Max, section.Channel);
            if (texture.Item is not null)
            {
                var image = VisualStyle(texture.Item, texture.Min, texture.Max, section.Channel);
                style = style with { Icon = image.Icon, Size = image.Size };
            }
        }
        return style;
    }

    private void ReadExistingPaint(ThemeFeatureKind feature, JsonElement matches)
    {
        if (_compiled is null || DisplayedTheme is not { } theme) return;
        var hits = matches.EnumerateArray().Select(hit => hit.GetProperty("id").GetString()).ToHashSet(StringComparer.Ordinal);
        var layers = _compiled.Layers.Where(layer => hits.Contains(layer.Id)).ToArray();
        var instructions = theme.AllRules.SelectMany(rule => rule.Instructions)
            .ToDictionary(instruction => instruction.Order, instruction => instruction.Xml);
        XElement? Instruction(ThemePaintLayer layer) => instructions.GetValueOrDefault(layer.Order);

        var label = layers.LastOrDefault(layer => Instruction(layer) is { } item &&
            item.Name.LocalName is ("caption" or "pathText") && (string?)item.Attribute("k") is ("name" or "name:zh" or "name_hike"));
        label ??= layers.LastOrDefault(layer => layer.Layout.ContainsKey("text-field"));
        if (label is not null)
        {
            var basis = FromLayer(label, "name");
            _observed[(feature.Id, "name")] = ReadPaint(label, basis, "text", "text-size", "text-halo");
        }

        var shapeLayers = layers.Where(layer => feature.Geometry switch
        {
            "线" => layer.Type == "line",
            "面" => layer.Type == "fill",
            _ => layer.Type == "circle" || layer.Layout.ContainsKey("icon-image")
        }).ToArray();
        var shape = feature.Geometry == "面"
            ? shapeLayers.LastOrDefault(layer => layer.Paint.TryGetValue("fill-color", out var color) &&
                color is string raw && ColorAlpha(raw) > 0) ?? shapeLayers.LastOrDefault()
            : shapeLayers.LastOrDefault();
        if (shape is null) return;

        var style = FromLayer(shape, "shape");
        if (shape.Type == "symbol")
        {
            var image = _compiled.Images.FirstOrDefault(item => item.Id == shape.Layout.GetValueOrDefault("icon-image")?.ToString());
            style = style with { Size = image is { Width: > 0 } ? image.Width : image?.Height ?? style.Size };
        }
        else
        {
            string prefix = shape.Type;
            style = ReadPaint(shape, style, prefix, prefix == "line" ? "line-width" : "circle-radius", "circle-stroke");
            if (prefix == "circle" && shape.Paint.GetValueOrDefault("circle-radius") is double radius)
                style = style with { Size = radius * 2 };
        }
        if (feature.Geometry == "面")
        {
            var texture = shapeLayers.LastOrDefault(layer => layer.Paint.GetValueOrDefault("fill-pattern") is string);
            var outline = layers.LastOrDefault(layer => layer.Type == "line" && layer.Phase == "area");
            if (texture is not null && Instruction(texture)?.Attribute("src") is { } src)
            {
                var image = _compiled.Images.FirstOrDefault(item => item.Id == texture.Paint.GetValueOrDefault("fill-pattern")?.ToString());
                style = style with { Icon = src.Value, Size = image is { Height: > 0 } ? image.Height :
                    FromLayer(texture, "shape").Size };
            }
            else style = style with { Icon = null };
            var edge = outline is null ? null : FromLayer(outline, "shape");
            style = style with { FillOpacity = style.Opacity, Opacity = edge is null ? 0 :
                ColorAlpha(outline!.Paint.GetValueOrDefault("line-color") as string),
                Border = edge?.Border ?? 0, Outline = edge?.Outline ?? style.Outline };
        }
        else if (shape.Type == "line" && shapeLayers.Reverse().Skip(1).FirstOrDefault(layer =>
                     layer.Type == "line" && FromLayer(layer, "shape").Size > style.Size) is { } casing)
        {
            var border = FromLayer(casing, "shape");
            style = style with { Outline = border.Color, Border = (border.Size - style.Size) / 2 };
        }
        _observed[(feature.Id, "shape")] = style;

        ThemeVisualStyle FromLayer(ThemePaintLayer layer, string channel) => Instruction(layer) is { } item
            ? VisualStyle(item, layer.MinZoom, Math.Min(22, layer.MaxZoom - 1), channel)
            : ThemeVisualStyle.Default(feature, channel) with { Min = layer.MinZoom, Max = Math.Min(22, layer.MaxZoom - 1) };
    }

    private static int ColorAlpha(string? color, bool mapsforge = false) =>
        color is { Length: 9 } && byte.TryParse(color.AsSpan(mapsforge ? 1 : 7, 2),
            NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte alpha) ? (int)Math.Round(alpha * 100 / 255d) : 100;

    private static ThemeVisualStyle ReadPaint(ThemePaintLayer layer, ThemeVisualStyle basis, string prefix, string sizeKey, string outlineKey)
    {
        var raw = layer.Paint.GetValueOrDefault(prefix + "-color") as string;
        string? edge = layer.Paint.GetValueOrDefault(outlineKey + "-color") as string;
        double number = (layer.Layout.GetValueOrDefault(sizeKey) ?? layer.Paint.GetValueOrDefault(sizeKey)) is double size ? size : basis.Size;
        double border = layer.Paint.GetValueOrDefault(outlineKey + "-width") is double width ? width : basis.Border;
        double opacity = layer.Paint.GetValueOrDefault(prefix + "-opacity") is double op ? op : 1;
        return basis with { Color = ThemeVisualStyle.Rgb(raw is { Length: 9 } ? raw[..7] : raw, basis.Color),
            Outline = ThemeVisualStyle.Rgb(edge is { Length: 9 } ? edge[..7] : edge, basis.Outline),
            Size = number, Border = border, Opacity = (int)Math.Round(ColorAlpha(raw) * opacity) };
    }


    private static string? ReadText(JsonElement tags, string name) =>
        tags.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    private Task<IReadOnlyList<ThemeIconOption>> IconsAsync(bool patterns = false)
    {
        if ((patterns ? _patterns : _icons) is { } existing) return existing;
        var sources = ImportedThemes();
        var items = Task.Run<IReadOnlyList<ThemeIconOption>>(() => ThemeIconCatalog.Read(sources, patterns)
            .Concat(patterns ? [] : _reference.ReadIcons().Concat(ThemeIconCatalog.ReadPersonal(PersonalIconDirectory)))
            .GroupBy(icon => icon.Asset.Id).Select(group => group.First() with
            {
                Sources = group.SelectMany(icon => icon.Sources).Distinct().ToArray(),
                Tags = group.SelectMany(icon => icon.Tags).Distinct().ToArray()
            }).OrderBy(icon => icon.Name, StringComparer.CurrentCulture).ToArray());
        if (patterns) _patterns = items; else _icons = items;
        return items;
    }

    private (MapsforgeTheme Theme, ThemePackage Package)[] ImportedThemes() =>
        _registry.Themes.Where(theme => !ThemeRegistry.IsBuiltIn(theme.Id) && !_registry.IsPersonal(theme.Id))
            .Select(theme => (Theme: theme, Package: _registry.GetPackage(theme.PackageHash)!))
            .Where(entry => entry.Package is not null).ToArray();

    private async Task ChooseImageAsync(StyleSection section, bool patterns)
    {
        string type = patterns ? "纹理" : "图标";
        _status.Text = $"正在读取{type}库…";
        var icons = (await IconsAsync(patterns)).ToList();
        if (_closed) return;
        if (patterns && icons.Count == 0) { _status.Text = "请先在主题管理中导入带纹理的主题包。"; return; }
        string tag = _feature.Key + "=" + _feature.Value;
        var dialog = new Window { Owner = _window, Title = "选择主题" + type, Width = 580, Height = 490,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var body = new DockPanel { Margin = new(12) };
        var search = new TextBox { ToolTip = "按地物、图标名或主题来源筛选", Margin = new(0, 3, 0, 6) };
        var related = new CheckBox { Content = $"仅显示「{_feature.Name}」相关{type}",
            IsChecked = icons.Any(icon => icon.Tags.Contains(tag)), Margin = new(0, 0, 0, 6) };
        var list = new ListBox { DisplayMemberPath = nameof(ThemeIconOption.Display) };
        var preview = new Image { Width = 88, Height = 88, Margin = new(6) };
        var feedback = new TextBlock { Margin = new(6), TextWrapping = TextWrapping.Wrap };
        var top = new StackPanel();
        if (!patterns)
        {
            top.Children.Add(Buttons(Button("导入个人图标…", () =>
            {
                var picker = new OpenFileDialog { Title = "导入个人图标", Filter = "图标（PNG、SVG）|*.png;*.svg" };
                if (picker.ShowDialog(dialog) != true) return;
                try
                {
                    var imported = ThemeIconCatalog.ImportPersonal(picker.FileName, PersonalIconDirectory);
                    icons.RemoveAll(icon => icon.Asset.Id == imported.Asset.Id);
                    icons.Add(imported);
                    _icons = null;
                    related.IsChecked = false;
                    search.Clear();
                    Filter();
                    list.SelectedItem = imported;
                }
                catch (Exception error) when (IsError(error))
                {
                    feedback.Text = error.Message;
                }
            })));
            top.Children.Add(new TextBlock { Text = ThemeIconCatalog.PersonalIconRequirements,
                TextWrapping = TextWrapping.Wrap, Margin = new(0, 2, 0, 6) });
        }
        top.Children.Add(search);
        top.Children.Add(related);
        DockPanel.SetDock(top, Dock.Top);
        body.Children.Add(top);
        var choose = Button("应用" + type, () => { if (list.SelectedItem is ThemeIconOption) dialog.DialogResult = true; });
        DockPanel.SetDock(choose, Dock.Bottom);
        body.Children.Add(choose);
        var right = new StackPanel { Width = 122 };
        right.Children.Add(preview);
        right.Children.Add(feedback);
        DockPanel.SetDock(right, Dock.Right);
        body.Children.Add(right);
        body.Children.Add(list);
        dialog.Content = body;
        CancellationTokenSource? request = null;

        void Filter()
        {
            list.ItemsSource = icons.Where(icon => (related.IsChecked != true || icon.Tags.Contains(tag)) &&
                (icon.Display.Contains(search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase) ||
                 icon.Tags.Any(tag => tag.Contains(search.Text.Trim(), StringComparison.OrdinalIgnoreCase)))).ToArray();
            if (list.Items.Count > 0) list.SelectedIndex = 0;
        }

        search.TextChanged += (_, _) => Filter();
        related.Click += (_, _) => Filter();
        list.SelectionChanged += async (_, _) =>
        {
            request?.Cancel();
            preview.Source = null;
            if (list.SelectedItem is not ThemeIconOption icon) return;
            using var next = new CancellationTokenSource();
            request = next;
            feedback.Text = "正在生成预览…";
            try
            {
                var png = await _bridge.RenderThemeThumbnailAsync(icon.Asset.Mime, icon.Asset.Bytes, next.Token);
                if (next.IsCancellationRequested) return;
                if (png is not null)
                {
                    using var input = new MemoryStream(png, false);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = input;
                    bitmap.EndInit();
                    preview.Source = bitmap;
                }
                feedback.Text = png is null ? "该资源无法生成缩略图。" : string.Join("、", icon.Sources);
            }
            catch (OperationCanceledException) when (next.IsCancellationRequested) { }
            catch (Exception error) when (IsError(error)) { if (!next.IsCancellationRequested) feedback.Text = error.Message; }
            finally { if (request == next) request = null; }
        };
        dialog.Closed += (_, _) => request?.Cancel();
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is ThemeIconOption) dialog.DialogResult = true; };
        Filter();
        if (dialog.ShowDialog() == true && list.SelectedItem is ThemeIconOption chosen) ApplyIcon(section, chosen, patterns);
        else _status.Text = "";
    }

    private void ApplyIcon(StyleSection section, ThemeIconOption icon, bool pattern = false)
    {
        var document = EnsureDocument();
        using var data = new MemoryStream(icon.Asset.Bytes, false);
        document.Transaction(pattern ? "更换填充纹理" : "更换图标", () =>
            Apply(section, section.Style with { Visible = true, Size = pattern && section.Style.Icon is null ? 24 : section.Style.Size,
                Icon = document.AddResource(Path.GetFileName(icon.Asset.Path), data) }, false));
        LoadStyle();
    }

    private void Compare()
    {
        _compare = !_compare;
        _observed.Clear();
        _pickedTags = null;
        LoadStyle();
        _status.Text = _compare ? "正在查看原主题。" : "正在预览个人修改。";
        QueuePreview();
    }

    private void QueuePreview()
    {
        if (_closed) return;
        _timer.Stop();
        _timer.Start();
    }

    private async Task PreviewAsync()
    {
        if (_closed) return;
        try
        {
            var theme = Current;
            _compiled = _document is not null ? (_compare
                    ? _registry.PreviewComparison(_document, _mode, _options)
                    : _registry.Preview(_document, _mode, _options)) :
                theme is not null ? _registry.Inspect(theme, _mode, _options) : null;
            var result = _compiled;
            object? payload = result is null ? null : new { result.Revision, result.Name, result.Mode, result.Background, result.Layers, result.Images };
            await Send("ThemeEditorPreview", new { slot = Slot, sequence = ++_sequence, theme = payload });
        }
        catch (Exception error) when (IsError(error)) { _status.Text = error.Message; }
    }

    internal Guid? SelectedConfiguration()
    {
        var settings = _settings.Current;
        var id = Slot switch
        {
            "overlay1" => settings.MapLayerStack?.Overlay1SourceId,
            "overlay2" => settings.MapLayerStack?.Overlay2SourceId,
            _ => settings.MapLayerStack?.BaseSourceId
        };
        return settings.MapSources.FirstOrDefault(source => source.Id == id)?.VectorConfigurationId;
    }

    private void Save(bool apply)
    {
        Run(() =>
        {
            if (apply && SelectedConfiguration() is null) { _status.Text = "请先在地图上选择一个矢量地图组合。"; return; }
            if (_document is null) { _status.Text = "调整外观后可以保存个人主题。"; return; }
            _registry.SavePersonal(_document);
            RefreshThemes(_document.Source.Id);
            if (apply && SelectedConfiguration() is { } config)
                _registry.SetBinding(config, new(_document.Source.Id, _mode, new(_options)));
            _settings.NotifyMapSettingsChanged();
            QueuePreview();
            _status.Text = apply ? "已保存并应用到当前地图组合。" : $"已保存「{_document.Source.Name}」。";
        });
    }

    private void CopyPrompt()
    {
        string? name = AskName("另存个人主题", "主题名称", (Current?.Name ?? "地图") + " · 个人主题");
        if (name is not null) Run(() => { CopyTheme(name); Save(false); });
    }

    private string? AskName(string title, string label, string suggested)
    {
        var input = new TextBox { Text = suggested, MaxLength = 100, Margin = new(0, 6, 0, 6) };
        var content = new StackPanel { Margin = new(12) };
        var dialog = new Window { Owner = _window, Title = title, Width = 380, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = content };
        content.Children.Add(new TextBlock { Text = label });
        content.Children.Add(input);
        var confirm = Button("保存", () => { if (!string.IsNullOrWhiteSpace(input.Text)) dialog.DialogResult = true; });
        confirm.IsDefault = true;
        content.Children.Add(confirm);
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

    private void SavePreset()
    {
        string? name = AskName("保存个人样式", "样式名称", _feature.Name + " · 我的样式");
        if (name is null) return;
        SaveCompoundPreset(name);
    }
    private void WritePersonalPresets(List<PersonalPreset> next)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(next);
        if (bytes.Length > 16 * 1024 * 1024) throw new InvalidDataException("个人样式库超过 16 MiB。");
        Directory.CreateDirectory(Path.GetDirectoryName(_presetFile)!);
        string staged = _presetFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(staged, bytes); File.Move(staged, _presetFile, true); }
        finally { if (File.Exists(staged)) File.Delete(staged); }
        _personalPresets = next;
        BuildFields();
        RefreshPresetLibrary();
    }

    private void ApplyPersonalPreset(PersonalPreset preset)
    {
        if (preset.Complete is not null) { ApplySavedComplete(preset.Complete); return; }
        var section = preset.Channel == "name" ? _name : _shape;
        if (preset.IconFile is null || preset.IconBytes is null) { Apply(section, preset.Style, replaceChannel: true); return; }
        var document = EnsureDocument();
        using var stream = new MemoryStream(preset.IconBytes, false);
        document.Transaction("应用个人图标样式", () =>
            Apply(section, preset.Style with { Icon = document.AddResource(preset.IconFile, stream) }, false, true));
        LoadStyle();
    }

    internal void CopyTheme(string name)
    {
        _document = _registry.CreateIndependentCopy(_theme, _document, name);
        _compare = false;
        _shape.PartId = _name.PartId = null;
        LoadStyle();
        QueuePreview();
    }

    private void Export()
    {
        Run(() =>
        {
            if (_document is null) { _status.Text = "先修改或另存个人主题，再导出。"; return; }
            var file = new SaveFileDialog { FileName = _document.Source.Name, AddExtension = true,
                Filter = "易行主题工程|*.theme.json|Locus 主题 ZIP|*.zip|Mapsforge XML|*.xml" };
            if (file.ShowDialog(_window) != true) return;
            if (file.FilterIndex == 1) ThemeRegistry.BackupPersonal(_document, file.FileName);
            else
            {
                var package = _registry.PersonalResources(_document.Source);
                var diagnostics = _document.Validate(package);
                const string message = "易行地物样式的替换顺序与隐藏选项，可能无法在 Locus 完全还原。";
                if (MessageBox.Show(_window, message + "\n\n" + string.Join("\n", diagnostics.Take(4)), "导出兼容性",
                        MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
                if (file.FilterIndex == 2) _document.ExportZip(file.FileName, package, _reference.ReadNotices);
                else _document.ExportStandaloneXml(file.FileName, package, _reference.ReadNotices);
            }
            _status.Text = $"已导出「{Path.GetFileName(file.FileName)}」。";
        });
    }

    private void History(bool redo)
    {
        if (_document is null) return;
        if (redo) _document.Redo(); else _document.Undo();
        _observed.Clear();
        _pickedTags = null;
        LoadStyle();
        QueuePreview();
    }

    internal bool CanClose()
    {
        if (_document?.Dirty != true) return true;
        var choice = MessageBox.Show(_window, "保存个人主题的修改？", "地物样式编辑器",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (choice == MessageBoxResult.Cancel) return false;
        if (choice == MessageBoxResult.No) return true;
        Save(false);
        return _document.Dirty != true;
    }

    internal bool HandleKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_choiceControls.LastOrDefault(choice => choice.IsExpanded) is { } chooser) chooser.IsExpanded = false;
            else CloseRequested?.Invoke();
            return e.Handled = true;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control) return false;
        switch (e.Key)
        {
            case Key.S: Save(false); break;
            case Key.Z: History(false); break;
            case Key.Y: History(true); break;
            case Key.F: _search.Focus(); break;
            case Key.D1: ToggleLeft?.Invoke(); break;
            case Key.D2: ToggleRight?.Invoke(); break;
            default: return false;
        }
        return e.Handled = true;
    }

    internal async Task DisposeAsync()
    {
        _closed = true;
        _timer.Stop();
        _bridge.ThemeFeatureSelected -= OnFeature;
        await Send("ThemeEditorMode", new { enabled = false });
    }

    internal ThemeEditDocument? DocumentForTest => _document;
    internal int MatchedInstructionsForTest => _matches;
    internal string SelectedFeatureForTest => _feature.Name;
    internal string? PreviewRevisionForTest => _compiled?.Revision;
    internal Task PreviewForTestAsync() { _timer.Stop(); return PreviewAsync(); }
    internal void SaveForTest() => Save(false);
    internal void CloseForTest() => CloseRequested?.Invoke();

    internal bool EditMatchedForTest(string color)
    {
        if (_matches == 0) return false;
        Apply(_shape, _shape.Style with { Color = color, Visible = true, Min = 0, Max = 22 });
        return _document?.Dirty == true && _shape.Style.Color.Equals(color, StringComparison.OrdinalIgnoreCase);
    }

    internal bool EditLabelForTest()
    {

        Apply(_name, _name.Style with { Color = "#872584", Size = 17, Visible = true, Min = 0, Max = 22,
            FontFamily = "serif", FontStyle = "bold_italic" });
        return _document is not null && ThemeFeatureCatalog.FindStyle(_document, _feature, "name") is not null;
    }

    internal async Task<bool> RenderSymbolThumbnailForTestAsync()
    {
        var icons = await IconsAsync();
        if (icons.Count == 0 || icons.Select(item => item.Asset.Id).Distinct().Count() != icons.Count) return false;
        var first = icons.FirstOrDefault(icon => icon.Sources.Count > 1 && icon.Asset.Mime == "image/svg+xml");
        if (first is null) return false;
        var png = await _bridge.RenderThemeThumbnailAsync(first.Asset.Mime, first.Asset.Bytes, CancellationToken.None);
        return png is { Length: > 24 } && png[19] == 88 && png[23] == 88;
    }

    internal async Task<string?> EditIconForTestAsync()
    {
        if (_feature.Geometry != "点") return null;

        var icons = await IconsAsync();
        var icon = icons.FirstOrDefault(item => item.Sources.Count > 1 && item.Asset.Mime == "image/svg+xml");
        if (icon is null) return null;
        ApplyIcon(_shape, icon);
        Apply(_shape, _shape.Style with { Min = 0, Max = 22 });
        return icon.Asset.Id;
    }

    private Task Send(string type, object payload) => _bridge.SendAsync(MapProtocol.SerializeCommand(type, payload));
    private void Run(Action work) { try { work(); } catch (Exception error) when (IsError(error)) { _status.Text = error.Message; } }
    private async void RunAsync(Func<Task> work)
    {
        try { await work(); } catch (Exception error) when (IsError(error)) { _status.Text = error.Message; }
    }
    private static bool IsError(Exception error) => error is IOException or InvalidDataException or
        UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Xml.XmlException or
        System.Runtime.InteropServices.COMException;

    private static Border Panel(UIElement content) => new() { Margin = new(5), Padding = new(10),
        BorderThickness = new(1), BorderBrush = new SolidColorBrush(Color.FromRgb(207, 220, 211)),
        Background = new SolidColorBrush(Color.FromRgb(248, 250, 247)), Child = content };
    private static Button Button(string label, Action action)
    {
        var button = new Button { Content = label, Padding = new(7, 4, 7, 4), Margin = new(0, 2, 5, 2), MinHeight = 27 };
        button.Click += (_, _) => action();
        return button;
    }
    private static WrapPanel Buttons(params Button[] buttons)
    {
        var panel = new WrapPanel { Margin = new(0, 3, 0, 3) };
        foreach (var button in buttons) panel.Children.Add(button);
        return panel;
    }
    private static FrameworkElement Row(string label, FrameworkElement field)
    {
        var row = new Grid { Margin = new(0, 4, 0, 3) };
        row.ColumnDefinitions.Add(new() { Width = new(89) });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.Children.Add(new Label { Content = label, Target = field, Padding = new(0), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        return row;
    }
    private sealed record PersonalPreset(string Feature, string Channel, string Name, ThemeVisualStyle Style,
        string? IconFile, byte[]? IconBytes, SavedCompletePreset? Complete = null);
}
