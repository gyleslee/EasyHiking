using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using HikingGuide.Infrastructure.Maps.Themes;

namespace HikingGuide.App;

internal sealed partial class ThemeWorkspace
{
    private readonly Dictionary<string, IReadOnlyList<ThemeImportedStyle>> _featurePresets = new();
    private readonly Dictionary<string, ImageSource> _presetImages = new();
    private string[] _presetSources = [];

    private ListBox? _presetLibraryList;
    private TabControl? _presetTabs;
    private TextBlock? _presetLibraryTitle;
    private TextBox? _presetSearch;
    private CheckBox? _showHiddenPresets;
    private HashSet<string> _hiddenPresets = [];
    private string HiddenPresetsFile => Path.Combine(Path.GetDirectoryName(_presetFile)!, "hidden-theme-presets.json");

    private sealed record SavedCompletePreset(string? Shape, string? Names, Dictionary<string, byte[]> Assets);
    private sealed record StyleLayerChoice(string Id, string Label);
    private sealed class StyleChoice(string label, Action? apply, ImageSource? thumbnail = null,
        ThemeAsset? icon = null, string? importedId = null, PersonalPreset? personal = null) : INotifyPropertyChanged
    {
        public string Label { get; } = label;
        public Action? Apply { get; } = apply;
        public ThemeAsset? Icon { get; } = icon;
        public string? ImportedId { get; } = importedId;
        public PersonalPreset? Personal { get; } = personal;
        public ImageSource? Thumbnail { get; private set; } = thumbnail;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void SetThumbnail(ImageSource image)
        {
            Thumbnail = image;
            PropertyChanged?.Invoke(this, new(nameof(Thumbnail)));
        }
    }

    private FrameworkElement CreatePresetTabs(FrameworkElement editor)
    {
        if (File.Exists(HiddenPresetsFile))
        {
            try
            {
                if (new FileInfo(HiddenPresetsFile).Length <= 4 * 1024 * 1024)
                    _hiddenPresets = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(HiddenPresetsFile)) ?? [];
            }
            catch (Exception error) when (IsError(error) || error is JsonException)
            { _status.Text = "隐藏预设设置无法读取。"; }
        }

        var library = new DockPanel { Margin = new(4, 8, 4, 0) };
        var controls = new StackPanel();
        _presetLibraryTitle = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        controls.Children.Add(_presetLibraryTitle);
        _presetSearch = new TextBox { Margin = new(0, 6, 0, 4), ToolTip = "搜索预设、主题或模式名称" };
        controls.Children.Add(Row("筛选预设", _presetSearch));
        _showHiddenPresets = new CheckBox { Content = "显示隐藏的预设", Margin = new(0, 4, 0, 4) };
        controls.Children.Add(_showHiddenPresets);
        _presetLibraryList = new ListBox { ItemTemplate = PresetTemplate(), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        ScrollViewer.SetHorizontalScrollBarVisibility(_presetLibraryList, ScrollBarVisibility.Disabled);
        controls.Children.Add(Buttons(Button("应用", () => Run(() => SelectedPreset()?.Apply?.Invoke())),
            Button("隐藏／恢复", () => Run(TogglePresetVisibility)),
            Button("重命名", () => Run(RenameLibraryPreset)),
            Button("删除个人预设", () => Run(RemoveLibraryPreset))));
        DockPanel.SetDock(controls, Dock.Top);
        library.Children.Add(controls);
        library.Children.Add(_presetLibraryList);
        _presetSearch.TextChanged += (_, _) => RefreshPresetLibrary();
        _showHiddenPresets.Click += (_, _) => RefreshPresetLibrary();
        _presetLibraryList.MouseDoubleClick += (_, _) => Run(() => SelectedPreset()?.Apply?.Invoke());

        var tabs = _presetTabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "地物样式", Content = new ScrollViewer
        {
            Content = editor, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        } });
        var libraryTab = new TabItem { Header = "样式预设库", Content = library };
        tabs.Items.Add(libraryTab);
        tabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.Source, tabs) && ReferenceEquals(tabs.SelectedItem, libraryTab))
                RefreshPresetLibrary();
        };
        return tabs;
    }

    private Control CreatePresetCombo()
    {
        var choices = GetStyleChoices().ToArray();
        var list = new ComboBox
        {
            ItemsSource = choices.Prepend(new StyleChoice("选择样式…", null)).ToArray(), SelectedIndex = 0,
            ItemTemplate = PresetTemplate(), MaxDropDownHeight = 360, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ToolTip = "导入主题的完整样式会同时应用地物外观和名称标注"
        };
        list.DropDownOpened += (_, _) => RunAsync(() => LoadPresetThumbnailsAsync(choices));
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is StyleChoice { Apply: { } apply }) Run(apply);
        };
        return list;
    }

    private static DataTemplate PresetTemplate()
    {
        var stack = new FrameworkElementFactory(typeof(DockPanel));
        stack.SetValue(FrameworkElement.MarginProperty, new Thickness(2));
        var icon = new FrameworkElementFactory(typeof(Image));
        icon.SetValue(DockPanel.DockProperty, Dock.Left);
        icon.SetValue(FrameworkElement.WidthProperty, 64d);
        icon.SetValue(FrameworkElement.HeightProperty, 26d);
        icon.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 7, 0));
        icon.SetBinding(Image.SourceProperty, new Binding(nameof(StyleChoice.Thumbnail)));
        stack.AppendChild(icon);
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        text.SetValue(FrameworkElement.MaxWidthProperty, 245d);
        text.SetBinding(TextBlock.TextProperty, new Binding(nameof(StyleChoice.Label)));
        text.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(StyleChoice.Label)));
        stack.AppendChild(text);
        return new DataTemplate(typeof(StyleChoice)) { VisualTree = stack };
    }

    private IReadOnlyList<ThemeImportedStyle> ImportedPresets()
    {
        var sources = ImportedThemes();
        var signature = sources.Select(source => source.Theme.Id).Order(StringComparer.Ordinal).ToArray();
        if (!_presetSources.SequenceEqual(signature))
        {
            _presetSources = signature;
            _featurePresets.Clear();
            _icons = null;
            _patterns = null;
        }
        if (!_featurePresets.TryGetValue(_feature.BaseId, out var imported))
            _featurePresets[_feature.BaseId] = imported = ThemeImportedStyles.For(_feature with { Tags = [] }, sources);
        return imported;
    }

    private IEnumerable<StyleChoice> GetStyleChoices(bool includeHidden = false)
    {
        foreach (var preset in ImportedPresets())
        {
            bool hidden = _hiddenPresets.Contains(preset.Id);
            if (hidden && !includeHidden) continue;
            var sample = Sample(preset.Shape, preset.Names);
            var asset = FindPreviewAsset(sample, image => preset.Package.Resolve(preset.Theme, image));
            yield return new(preset.Label + (hidden ? "（已隐藏）" : ""), () => ApplyImportedStyle(preset),
                DrawSample(sample), asset, preset.Id);
        }
        foreach (var preset in _personalPresets.Where(p => p.Feature == _feature.Id))
        {
            var sample = preset.Complete is { } bundle ? Sample(ReadRules(bundle.Shape), ReadRules(bundle.Names)) :
                [new PreviewPaint(_feature.Geometry, preset.Channel, preset.Style)];
            var icon = preset.Complete is { } complete ? FindPreviewAsset(sample, reference =>
            {
                return PersonalAsset(Path.GetFileName(reference), complete.Assets[reference]);
            }) : preset.IconFile is { } file && preset.IconBytes is { } bytes ? PersonalAsset(file, bytes) : null;
            yield return new(preset.Name + " · 个人", () => ApplyPersonalPreset(preset), DrawSample(sample), icon, personal: preset);
        }
        foreach (var section in new[] { _shape, _name })
            foreach (var preset in ThemeVisualPreset.For(_feature, section.Channel)
                         .Concat(section == _name ? [] : _reference.StylesFor(_feature)).DistinctBy(item => item.Style))
                yield return new(preset.ToString(), () => Apply(section, preset.Style, replaceChannel: true),
                    DrawSample([new(_feature.Geometry, section.Channel, preset.Style)]));
    }

    private static ThemeAsset PersonalAsset(string file, byte[] bytes) => new(
        "personal-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), file,
        file.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? "image/svg+xml" : "image/png", bytes);

    private StyleChoice? SelectedPreset() => _presetLibraryList?.SelectedItem as StyleChoice;

    private void RefreshPresetLibrary()
    {
        if (_presetLibraryList is null || _presetTabs?.SelectedIndex != 1) return;
        var selected = SelectedPreset();
        var query = _presetSearch?.Text.Trim() ?? "";
        var choices = GetStyleChoices(_showHiddenPresets?.IsChecked == true)
            .Where(choice => choice.Label.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        _presetLibraryTitle!.Text = $"「{_feature.Name}」样式预设  ·  {choices.Length} 项";
        _presetLibraryList.ItemsSource = choices;
        _presetLibraryList.SelectedItem = choices.FirstOrDefault(choice => choice.Label == selected?.Label);
        RunAsync(() => LoadPresetThumbnailsAsync(choices));
    }

    private void TogglePresetVisibility()
    {
        if (SelectedPreset()?.ImportedId is not { } id) { _status.Text = "请选择一个导入主题的预设。"; return; }
        var next = new HashSet<string>(_hiddenPresets);
        if (!next.Remove(id)) next.Add(id);
        Directory.CreateDirectory(Path.GetDirectoryName(HiddenPresetsFile)!);
        string temporary = HiddenPresetsFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(next)); File.Move(temporary, HiddenPresetsFile, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        _hiddenPresets = next;
        BuildFields();
        RefreshPresetLibrary();
    }

    private void RenameLibraryPreset()
    {
        if (SelectedPreset()?.Personal is not { } preset) { _status.Text = "请选择一个个人预设。"; return; }
        if (AskName("重命名个人样式", "样式名称", preset.Name) is not { } name || name == preset.Name) return;
        if (_personalPresets.Any(item => item.Feature == preset.Feature && item.Channel == preset.Channel && item.Name == name))
            throw new InvalidDataException("已有相同名称的个人预设。");
        WritePersonalPresets(_personalPresets.Select(item => item == preset ? item with { Name = name } : item).ToList());
    }

    private void RemoveLibraryPreset()
    {
        if (SelectedPreset()?.Personal is not { } preset) { _status.Text = "请选择一个个人预设。"; return; }
        if (MessageBox.Show(_window, $"删除个人预设「{preset.Name}」？", "样式预设库",
            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            WritePersonalPresets(_personalPresets.Where(item => item != preset).ToList());
    }

    private static ThemeAsset? FindPreviewAsset(IEnumerable<PreviewPaint> paints, Func<string, ThemeAsset> resolve)
    {
        foreach (string source in paints.Select(paint => paint.Style.Icon).OfType<string>().Distinct())
        {
            try { return resolve(source); }
            catch (Exception error) when (IsError(error) || error is KeyNotFoundException) { }
        }
        return null;
    }

    private async Task LoadPresetThumbnailsAsync(IEnumerable<StyleChoice> choices)
    {
        foreach (var choice in choices)
        {
            if (_closed) return;
            if (choice.Icon is not { } icon) continue;
            try
            {
                if (!_presetImages.TryGetValue(icon.Id, out var image))
                {
                    byte[]? png = icon.Mime == "image/png" ? icon.Bytes :
                        await _bridge.RenderThemeThumbnailAsync(icon.Mime, icon.Bytes, CancellationToken.None);
                    if (png is null || _closed) continue;
                    using var data = new MemoryStream(png, false);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = data;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    if (_presetImages.Count >= 192) _presetImages.Clear();
                    _presetImages[icon.Id] = image = bitmap;
                }
                choice.SetThumbnail(image);
            }
            catch (Exception error) when (IsError(error)) { }
        }
    }

    private sealed record PreviewPaint(string Geometry, string Channel, ThemeVisualStyle Style);

    private PreviewPaint[] Sample(ThemePresetPass[] shape, ThemePresetPass[] names)
    {
        var paints = new List<PreviewPaint>();
        Add(shape, "shape"); Add(names, "name");
        return paints.ToArray();
        void Add(ThemePresetPass[] passes, string channel)
        {
            if (passes.Length == 0) return;
            var typical = passes.Where(pass => pass.Conditions.All(condition =>
                ThemeImportedStyles.MatchesPreview(condition, _feature))).ToArray();
            var lead = (typical.Length == 0 ? passes : typical)
                .MinBy(pass => Math.Abs(Math.Clamp(16, pass.Min, pass.Max) - 16))!;
            int zoom = Math.Clamp(16, lead.Min, lead.Max);
            foreach (var pass in (typical.Length == 0 ? [lead] : typical)
                         .Where(pass => zoom >= pass.Min && zoom <= pass.Max))
                foreach (var item in pass.Instructions)
                    paints.Add(new(_feature.Geometry, channel, VisualStyle(item, pass.Min, pass.Max, channel)));
        }

    }

    private ThemeVisualStyle VisualStyle(XElement item, int min, int max, string channel) =>
        ThemeVisualStyle.FromRule(_feature, channel, new XElement("rule", new XAttribute("zoom-min", min),
            new XAttribute("zoom-max", max), new XElement(item)));

    private static ImageSource DrawSample(IReadOnlyList<PreviewPaint> paints)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRoundedRectangle(Brushes.WhiteSmoke, null, new Rect(0, 0, 64, 26), 3, 3);
            foreach (var paint in paints.Where(p => p.Channel == "shape"))
            {
                var style = paint.Style;
                Brush main = PreviewBrush(style.Color, (style.FillOpacity ?? style.Opacity) / 100d);
                var outline = PreviewBrush(style.Outline, style.Opacity / 100d);
                var pen = style.Border > 0 ? new Pen(outline, Math.Clamp(style.Border, .5, 4)) : null;
                if (paint.Geometry == "线")
                {
                    if (pen is not null) dc.DrawLine(new Pen(outline, Math.Clamp((style.Size + 2 * style.Border) * 1.8, 1.5, 12)), new(5, 19), new(61, 9));
                    double width = Math.Clamp(style.Size * 1.8, 1.25, 12);
                    var line = new Pen(main, width);
                    if (style.Pattern == "custom" && style.DashArray is { } dash)
                    {
                        var steps = dash.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)
                            .Select(value => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double length)
                                ? length / width : -1).ToArray();
                        if (steps.Length > 0 && steps.All(step => double.IsFinite(step) && step >= 0) && steps.Any(step => step > 0))
                            line.DashStyle = new DashStyle(steps, 0);
                    }
                    else if (style.Pattern != "solid") line.DashStyle = style.Pattern == "dot" ? DashStyles.Dot : DashStyles.Dash;
                    dc.DrawLine(line, new(5, 19), new(61, 9));
                }
                else if (paint.Geometry == "面") dc.DrawRoundedRectangle(main, pen, new Rect(7, 4, 50, 18), 3, 3);
                else dc.DrawEllipse(main, pen, new Point(32, 12), Math.Clamp(style.Size / 2, 2, 9), Math.Clamp(style.Size / 2, 2, 9));
            }
            if (paints.LastOrDefault(p => p.Channel == "name") is { Style: { } text })
            {
                var glyph = new FormattedText("Aa", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), Math.Clamp(text.Size, 8, 15), Brushes.Black, 1);
                var geometry = glyph.BuildGeometry(new Point(64 - glyph.Width - 5, 25 - glyph.Height));
                dc.DrawGeometry(PreviewBrush(text.Color, text.Opacity / 100d),
                    new Pen(PreviewBrush(text.Outline, 1), Math.Clamp(text.Border, .5, 2)), geometry);
            }
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private static Brush PreviewBrush(string color, double opacity) =>
        new SolidColorBrush((Color)ColorConverter.ConvertFromString(ThemeVisualStyle.Rgb(color, "#444444"))) { Opacity = opacity };

    private void ApplyImportedStyle(ThemeImportedStyle preset)
    {
        var document = EnsureDocument();
        var resources = new Dictionary<string, string>();
        string prefix = "eh-" + Guid.NewGuid().ToString("N")[..12] + "-";
        document.Transaction("应用完整主题预设", () =>
        {
            foreach (string channel in new[] { "shape", "name" })
                ThemeFeatureCatalog.SetStyle(document, _feature, channel, 0, 22,
                    preset.RulesFor(channel, document.Root.Name.Namespace, Copy), compound: true);
        });
        AfterFullPresetChange();
        XElement Copy(XElement item)
        {
            var copy = new XElement(document.Root.Name.Namespace + item.Name.LocalName, item.Attributes()
                .Where(a => !a.IsNamespaceDeclaration && a.Name != "cat" && a.Name != ThemeEditDocument.Extension("id"))
                .Select(a => new XAttribute(a)));
            if ((string?)copy.Attribute("src") is { Length: > 0 } image)
            {
                if (!resources.TryGetValue(image, out string? relative))
                {
                    var asset = preset.Package.Resolve(preset.Theme, image);
                    using var stream = new MemoryStream(asset.Bytes, false);
                    resources[image] = relative = document.AddResource(Path.GetFileName(asset.Path), stream);
                }
                copy.SetAttributeValue("src", relative);
            }
            foreach (var key in new[] { "id", "symbol-id" })
                if (copy.Attribute(key) is { } link) link.Value = prefix + link.Value;
            NormalizeInstructionScale(copy, preset.Theme.Original.Root!, document.Root);
            return copy;
        }
    }

    private static void NormalizeInstructionScale(XElement item, XElement source, XElement target)
    {
        double Ratio(string name)
        {
            double scale = ThemeVisualStyle.ReadNumber(target, name, 1);
            return scale > 0 ? ThemeVisualStyle.ReadNumber(source, name, 1) / scale : 1;
        }
        void Rescale(string property, double ratio, double fallback = 0)
        {
            if (ratio != 1) item.SetAttributeValue(property,
                (ThemeVisualStyle.ReadNumber(item, property, fallback) * ratio).ToString("0.######", CultureInfo.InvariantCulture));
        }
        if (item.Name.LocalName is "caption" or "pathText") Rescale("font-size", Ratio("base-text-size"), 10);
        if (item.Name.LocalName != "line" || (string?)item.Attribute("scale") == "none") return;
        double width = Ratio("base-stroke-width");
        Rescale("stroke-width", width);
        if (item.Attribute("dy") is not null) Rescale("dy", width);
        if (width != 1 && (string?)item.Attribute("scale") == "all" && item.Attribute("stroke-dasharray") is { } dash)
        {
            var values = dash.Value.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (values.All(value => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
                dash.Value = string.Join(",", values.Select(value =>
                    (double.Parse(value, CultureInfo.InvariantCulture) * width).ToString("0.######", CultureInfo.InvariantCulture)));
        }
    }

    private void AfterFullPresetChange()
    {
        _shape.PartId = _name.PartId = null;
        _compare = false;
        LoadStyle();
        _status.Text = "已应用完整样式预设。";
        QueuePreview();
    }

    private static IEnumerable<XElement> EditableParts(XElement rule) => rule.Descendants()
        .Where(item => item.Name.LocalName is "area" or "line" or "symbol" or "circle" or "caption" or "pathText");

    private static XElement? ZoomContainer(XElement item) => item.Ancestors()
        .FirstOrDefault(element => element.Attribute("zoom-min") is not null);

    private ThemeVisualStyle ReadEditableStyle(XElement rule, StyleSection section)
    {
        if (rule.Attribute(ThemeFeatureCatalog.Compound) is null)
            return ThemeVisualStyle.FromRule(_feature, section.Channel, rule);
        var parts = EditableParts(rule).ToArray();
        var item = parts.FirstOrDefault(part => ThemeEditDocument.NodeId(part) == section.PartId) ?? parts.FirstOrDefault();
        section.PartId = item is null ? null : ThemeEditDocument.NodeId(item);
        if (item is null) return ThemeVisualStyle.Default(_feature, section.Channel) with { Visible = false };
        var limits = ZoomContainer(item) ?? rule;
        return VisualStyle(item, (int)ThemeVisualStyle.ReadNumber(limits, "zoom-min", 0),
            (int)ThemeVisualStyle.ReadNumber(limits, "zoom-max", 22), section.Channel)
            with { Visible = (string?)item.Attribute(ThemeEditDocument.Extension("enabled")) != "false" };
    }

    private void AddCompoundPartSelector(StyleSection section)
    {
        if (_document is null || ThemeFeatureCatalog.FindStyle(_document, _feature, section.Channel) is not { } rule ||
            rule.Attribute(ThemeFeatureCatalog.Compound) is null) return;
        var choices = EditableParts(rule).Select((item, index) =>
        {
            var zoom = ZoomContainer(item) ?? rule;
            string name = item.Name.LocalName switch
            {
                "area" => "填充", "line" => "线条", "symbol" => "图标", "circle" => "圆点",
                _ => "文字 " + ((string?)item.Attribute("k") ?? "")
            };
            return new StyleLayerChoice(ThemeEditDocument.NodeId(item),
                $"{index + 1}. {name} · Z{(string?)zoom.Attribute("zoom-min")}–{(string?)zoom.Attribute("zoom-max")}");
        }).ToArray();
        if (choices.Length == 0) return;
        var selector = new ComboBox { ItemsSource = choices, DisplayMemberPath = nameof(StyleLayerChoice.Label),
            SelectedItem = choices.FirstOrDefault(choice => choice.Id == section.PartId) };
        selector.SelectionChanged += (_, _) =>
        {
            if (selector.SelectedItem is StyleLayerChoice selected)
            {
                section.PartId = selected.Id;
                _observed.Remove((_feature.Id, section.Channel));
                LoadStyle();
            }
        };
        section.Fields.Children.Add(Row("编辑样式层", selector));
    }

    private bool TryEditCompoundPart(ThemeEditDocument document, StyleSection section, ThemeVisualStyle style)
    {
        if (section.PartId is null || ThemeFeatureCatalog.FindStyle(document, _feature, section.Channel) is not { } existing ||
            existing.Attribute(ThemeFeatureCatalog.Compound) is null) return false;
        var rule = new XElement(existing);
        var item = EditableParts(rule).FirstOrDefault(part => ThemeEditDocument.NodeId(part) == section.PartId);
        if (item is null) return false;
        var ns = item.Name.Namespace;
        var partFeature = _feature with { Geometry = item.Name.LocalName switch
        {
            "line" or "pathText" => "线", "area" => "面", _ => "点"
        } };
        var before = (section.Style with { Visible = true }).Instructions(partFeature, section.Channel, ns).Last();
        var replacements = (style with { Visible = true }).Instructions(partFeature, section.Channel, ns).ToArray();
        var next = replacements[^1];
        if (item.Name != next.Name && item.Name == before.Name)
        {
            foreach (var attribute in item.Attributes().Where(a => next.Attribute(a.Name) is null &&
                         before.Attribute(a.Name) is null).ToArray()) next.SetAttributeValue(attribute.Name, attribute.Value);
            item.ReplaceWith(next);
            item = next;
        }
        else
        {
            foreach (var key in before.Attributes().Concat(next.Attributes()).Select(a => a.Name).Distinct())
                if ((string?)before.Attribute(key) != (string?)next.Attribute(key))
                    item.SetAttributeValue(key, (string?)next.Attribute(key));
        }
        if (item.Name.LocalName == "line" && style.Border > 0 && section.Style.Border == 0 && replacements.Length == 2)
            item.AddBeforeSelf(replacements[0]);
        item.SetAttributeValue(ThemeEditDocument.Extension("enabled"), style.Visible ? null : "false");
        if (ZoomContainer(item) is { } zoom)
        {
            zoom.SetAttributeValue("zoom-min", style.Min);
            zoom.SetAttributeValue("zoom-max", style.Max);
        }
        document.ReplaceXml(ThemeEditDocument.NodeId(existing), rule.ToString(SaveOptions.DisableFormatting));
        return true;
    }

    private bool SaveCompoundPreset(string name)
    {
        if (_document is null) { _status.Text = "请先修改或应用地物样式。"; return false; }
        var assets = new Dictionary<string, byte[]>();
        var package = _registry.PersonalResources(_document.Source);
        string? Save(string channel)
        {
            var rule = ThemeFeatureCatalog.FindStyle(_document, _feature, channel);
            if (rule is null) return null;
            foreach (var path in rule.Descendants().Attributes("src").Select(item => item.Value).Distinct())
                assets[path] = package.Resolve(_document.Parse(), path).Bytes;
            return rule.ToString(SaveOptions.DisableFormatting);
        }
        var complete = new SavedCompletePreset(Save("shape"), Save("name"), assets);
        if (complete.Shape is null && complete.Names is null)
        {
            _status.Text = "请先修改或应用地物样式。";
            return false;
        }
        var match = _personalPresets.FirstOrDefault(p => p.Feature == _feature.Id && p.Channel == "complete" && p.Name == name);
        if (match is not null && MessageBox.Show(_window, $"覆盖个人样式「{name}」？", "保存个人样式",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return true;
        WritePersonalPresets(_personalPresets.Where(p => p != match)
            .Append(new(_feature.Id, "complete", name, _shape.Style with { Icon = null }, null, null, complete)).ToList());
        _status.Text = $"已保存完整个人预设「{name}」。";
        return true;
    }

    private void ApplySavedComplete(SavedCompletePreset complete)
    {
        var document = EnsureDocument();
        var assets = new Dictionary<string, string>();
        document.Transaction("应用完整个人预设", () =>
        {
            ApplyChannel("shape", complete.Shape);
            ApplyChannel("name", complete.Names);
        });
        AfterFullPresetChange();
        void ApplyChannel(string channel, string? xml)
        {
            if (xml is null) return;
            var rule = ReadPresetXml(xml);
            string prefix = document.Root.Name.NamespaceName;
            foreach (var item in rule.DescendantsAndSelf())
            {
                if (item.Name.NamespaceName != prefix) item.Name = document.Root.Name.Namespace + item.Name.LocalName;
                item.Attribute(ThemeEditDocument.Extension("id"))?.Remove();
                if (item.Attribute("src") is not { } src) continue;
                if (!assets.TryGetValue(src.Value, out var relative))
                {
                    using var input = new MemoryStream(complete.Assets[src.Value], false);
                    assets[src.Value] = relative = document.AddResource(Path.GetFileName(src.Value), input);
                }
                src.Value = relative;
            }
            ThemeFeatureCatalog.SetStyle(document, _feature, channel,
                (int)ThemeVisualStyle.ReadNumber(rule, "zoom-min", 0), (int)ThemeVisualStyle.ReadNumber(rule, "zoom-max", 22),
                ThemeFeatureCatalog.StyleBody(rule).Elements(), compound: rule.Attribute(ThemeFeatureCatalog.Compound) is not null);
        }
    }

    private static XElement ReadPresetXml(string xml)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml), false);
        return MapsforgeThemeParser.Read(input).Root!;
    }

    private static ThemePresetPass[] ReadRules(string? xml)
    {
        if (xml is null) return [];
        var nodes = ReadPresetXml(xml);
        return nodes.Descendants().Where(item => item.Name.LocalName != "rule").Select(item =>
        {
            var zoom = ZoomContainer(item) ?? nodes;
            return new ThemePresetPass((int)ThemeVisualStyle.ReadNumber(zoom, "zoom-min", 0),
                (int)ThemeVisualStyle.ReadNumber(zoom, "zoom-max", 22), [], [item]);
        }).ToArray();
    }

    internal async Task<object> VerifyPresetWorkspaceAsync(Dictionary<string, bool> checks, string folder)
    {
        VerifyPickedStyleFields(checks, folder);
        CopyTheme("样式预设验收");
        var samples = new Dictionary<string, object>();
        foreach (var (key, value) in new[] { ("highway", "path"), ("highway", "primary"),
                     ("tourism", "camp_site"), ("natural", "water") })
        {
            SelectFeature(_reference.Features.First(feature => feature.Key == key && feature.Value == value));
            var presets = ImportedPresets();
            samples[key + "=" + value] = presets.Select(preset => new
            {
                preset.Label, Modes = preset.Modes, Drawing = preset.Shape.Sum(pass => pass.Instructions.Length),
                Text = preset.Names.Sum(pass => pass.Instructions.Length)
            }).ToArray();
        }
        SelectFeature(_reference.Features.First(feature => feature.Key == "highway" && feature.Value == "path"));
        var pathFeature = _feature;
        var styles = ImportedPresets();
        checks["三个真实主题包提供按模式组合的样式"] = styles.Select(style => style.Theme.PackageHash).Distinct().Count() >= 3 &&
            styles.Any(style => style.Shape.Sum(pass => pass.Instructions.Length) > 3) &&
            styles.Select(style => style.Label).Distinct().Count() == styles.Count;
        var imported = styles.First(style => style.Theme.Name == "花间主题");
        var combo = FavoritesPanel.Descendants<ComboBox>(_fields)
            .First(control => control.Items.OfType<StyleChoice>().Any(choice => choice.ImportedId == imported.Id));
        var picked = combo.Items.OfType<StyleChoice>().First(choice => choice.ImportedId == imported.Id);
        checks["下拉行提供名称和缩略图"] = picked.Label.Contains("花间主题") && picked.Thumbnail is not null;
        combo.SelectedItem = picked;
        var doc = _document!;
        var rule = ThemeFeatureCatalog.FindStyle(doc, pathFeature, "shape")!;
        int expected = imported.Shape.Sum(pass => pass.Instructions.Length);
        int Instructions(XElement element) => element.Descendants().Count(item => item.Name.LocalName != "rule");
        checks["下拉框应用完整外观与文字"] = Instructions(rule) == expected &&
            Instructions(ThemeFeatureCatalog.FindStyle(doc, pathFeature, "name")!) == imported.Names.Sum(pass => pass.Instructions.Length);
        Apply(_shape, _shape.Style with { Color = "#803477" });
        checks["编辑一层保留完整预设"] = Instructions(ThemeFeatureCatalog.FindStyle(doc, pathFeature, "shape")!) == expected;
        doc.Undo();
        checks["撤销后保留所有绘制层"] = Instructions(ThemeFeatureCatalog.FindStyle(doc, pathFeature, "shape")!) == expected;

        SelectFeature(_reference.Features.First(feature => feature.Key == "tourism" && feature.Value == "camp_site"));
        var symbol = ImportedPresets().First(preset => preset.Shape.SelectMany(pass => pass.Instructions)
            .Any(item => item.Attribute("src") is not null));
        ApplyImportedStyle(symbol);
        string export = Path.Combine(folder, "预设验收.zip");
        doc.ExportZip(export, _registry.PersonalResources(doc.Source));
        var reopened = new ThemePackage(export, "验收重导入");
        var result = reopened.Themes.Single();
        string? resource = result.Original.Descendants().Where(item => item.Ancestors().Any(parent =>
            (string?)parent.Attribute(ThemeFeatureCatalog.Element) == _feature.Id))
            .Attributes("src").Select(attribute => attribute.Value).FirstOrDefault();
        checks["带图标完整预设可导出重导入"] = resource is not null && reopened.Resolve(result, resource).Bytes.Length > 0;
        SaveCompoundPreset("验收个人样式");
        var saved = JsonSerializer.Deserialize<List<PersonalPreset>>(File.ReadAllText(_presetFile))!
            .Single(preset => preset.Name == "验收个人样式");
        ApplyPersonalPreset(saved);
        checks["完整个人预设可持久保存和应用"] = saved.Complete?.Assets.Count > 0 &&
            ThemeFeatureCatalog.FindStyle(doc, _feature, "shape")?.Attribute(ThemeFeatureCatalog.Compound) is not null;

        string extra = Path.Combine(folder, "新导入预设.xml");
        File.WriteAllText(extra,
            "<rendertheme version='5'><rule e='way' k='highway' v='path'><line stroke='#123456' stroke-width='3'/></rule></rendertheme>");
        _registry.Import(extra, "新导入预设");
        SelectFeature(pathFeature);
        checks["新导入的主题进入已打开的样式库"] = ImportedPresets().Any(preset => preset.Theme.Name == "新导入预设");
        _presetTabs!.SelectedIndex = 1;
        await Task.Delay(250);
        RefreshPresetLibrary();
        var entry = _presetLibraryList!.Items.OfType<StyleChoice>().First(choice => choice.ImportedId == imported.Id);
        _presetLibraryList.SelectedItem = entry;
        TogglePresetVisibility();
        bool hidden = !GetStyleChoices().Any(choice => choice.ImportedId == imported.Id) && File.Exists(HiddenPresetsFile);
        _showHiddenPresets!.IsChecked = true;
        RefreshPresetLibrary();
        _presetLibraryList.SelectedItem = _presetLibraryList.Items.OfType<StyleChoice>().First(choice => choice.ImportedId == imported.Id);
        TogglePresetVisibility();
        _showHiddenPresets.IsChecked = false;
        RefreshPresetLibrary();
        checks["管理面板隐藏与恢复同时更新下拉库"] = hidden &&
            GetStyleChoices().Any(choice => choice.ImportedId == imported.Id);
        _registry.SavePersonal(doc);
        return samples;
    }

    private void VerifyPickedStyleFields(Dictionary<string, bool> checks, string folder)
    {
        var original = _theme;
        var previous = _compiled;
        var previousDocument = _document;
        var mode = _mode;
        string file = Path.Combine(folder, "selection-style.xml");
        File.WriteAllText(Path.Combine(folder, "selection-pattern.svg"),
            """<svg xmlns="http://www.w3.org/2000/svg" width="60" height="60"><rect width="4" height="4"/></svg>""");
        File.WriteAllText(file, """
            <rendertheme version="5">
              <rule e="way" k="landuse" v="forest" zoom-min="12">
                <area fill="#A9BF7A"/>
                <area src="file:selection-pattern.svg" symbol-height="60"/>
                <caption k="name" fill="#325414" font-size="14"/>
              </rule>
              <rule e="way" k="highway" v="path" zoom-min="11">
                <line stroke="#6A472C" stroke-width="3" stroke-dasharray="3,4"/>
                <pathText k="name" fill="#724120" font-size="13"/>
              </rule>
              <rule e="node" k="natural" v="peak" zoom-min="10">
                <circle fill="#AE1122" radius="5"/>
                <caption k="name" fill="#761812" font-size="15"/>
              </rule>
            </rendertheme>
            """);
        try
        {
            var package = new ThemePackage(file, "选中地物验收");
            _theme = package.Themes.Single();
            _mode = _theme.DefaultMode;
            _compiled = ThemeMapLibreCompiler.Compile(_theme, package, _mode);
            void Pick(string source, string geometry, string key, string value, bool difficult = false)
            {
                var tags = new Dictionary<string, string> { [key] = value, ["name"] = "样本" };
                if (difficult) tags["sac_scale"] = "demanding_mountain_hiking";
                OnFeature(JsonSerializer.SerializeToElement(new
                {
                    found = true, slot = Slot, sourceLayer = source, geometry, zoom = 14.5,
                    properties = tags,
                    layers = _compiled.Layers.Where(layer => layer.SourceLayer == source).Select(layer => new { id = layer.Id })
                }));
            }
            Pick("landuse", "Polygon", "landuse", "forest");
            checks["同一面板显示面填色、纹理和名称"] = _shape.Fields.Parent is GroupBox && _name.Fields.Parent is GroupBox &&
                _shape.Style.Color == "#A9BF7A" && _shape.Style.FillOpacity == 100 &&
                _shape.Style.Size == 60 && _shape.Style.Icon == "file:selection-pattern.svg" && _name.Style.Color == "#325414";
            Pick("roads", "LineString", "highway", "path");
            checks["点选线读取原样式的颜色和虚线段长"] = _shape.Style.Color == "#6A472C" && _shape.Style.Size == 3 &&
                _shape.Style.DashArray == "3,4" && _name.Style.Color == "#724120";
            Pick("pois", "Point", "natural", "peak");
            checks["点选点读取实际圆点大小和名称字号"] = _shape.Style.Color == "#AE1122" && _shape.Style.Size == 10 &&
                _name.Style.Size == 15 && _name.Style.Color == "#761812";
            Pick("roads", "LineString", "highway", "path", difficult: true);
            var scoped = _feature;
            string[] fields = ["线型", "线端", "转角", "字体", "字形"];
            string[] choices = ["点划线", "方头", "斜角", "衬线", "粗斜体"];
            Expander FindChoice(string field) => _shape.Fields.Children.OfType<Grid>()
                .Concat(_name.Fields.Children.OfType<Grid>()).SelectMany(row => row.Children.OfType<Expander>())
                .Single(control => System.Windows.Automation.AutomationProperties.GetName(control) == field);
            for (int i = 0; i < fields.Length; i++)
            {
                var dropdown = FindChoice(fields[i]);
                ((System.Windows.Automation.Provider.IExpandCollapseProvider)
                    new System.Windows.Automation.Peers.ExpanderAutomationPeer(dropdown)).Expand();
                var items = (StackPanel)((ScrollViewer)dropdown.Content).Content;
                var button = items.Children.OfType<Button>().Single(control =>
                    System.Windows.Automation.AutomationProperties.GetName(control) == choices[i]);
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                checks[$"{fields[i]}选中后保持展开"] = FindChoice(fields[i]).IsExpanded;
            }
            checks["展开其他选项时保留之前展开的选项"] = fields.All(field => FindChoice(field).IsExpanded);
            var linePattern = FindChoice("线型");
            ((System.Windows.Automation.Provider.IExpandCollapseProvider)
                new System.Windows.Automation.Peers.ExpanderAutomationPeer(linePattern)).Collapse();
            checks["手动收起仅影响当前选项"] = !linePattern.IsExpanded && FindChoice("线端").IsExpanded;
            checks["下拉选项写入对应的当前样式"] = _shape.Style.Pattern == "dash-dot" &&
                _shape.Style.LineCap == "square" && _shape.Style.LineJoin == "bevel" &&
                _name.Style.FontFamily == "serif" && _name.Style.FontStyle == "bold_italic";
            Apply(_shape, _shape.Style with { Color = "#873520" });
            checks["点选难度小径时只写入同标签覆盖"] = scoped.Tags.Count == 1 &&
                ThemeFeatureCatalog.FindStyle(_document!, scoped, "shape") is { } saved &&
                ThemeFeatureCatalog.StyleBody(saved).Attribute("k")?.Value == "sac_scale" &&
                ThemeFeatureCatalog.FindStyle(_document!, scoped with { Tags = [] }, "shape") is null;
            var icon = ThemeIconCatalog.ImportPersonal(Path.Combine(folder, "selection-pattern.svg"), PersonalIconDirectory);
            checks["个人图标导入后可以从本地图标库重新读取"] =
                ThemeIconCatalog.ReadPersonal(PersonalIconDirectory).Any(item => item.Asset.Id == icon.Asset.Id);
        }
        finally
        {
            _theme = original;
            _compiled = previous;
            _document = previousDocument;
            _mode = mode;
            _observed.Clear();
            _pickedTags = null;
            _refinements = [];
        }
    }

    internal void ClosePresetTestWorkspace()
    {
        _document = null;
        CloseForTest();
    }
}
