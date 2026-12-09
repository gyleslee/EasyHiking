using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using HikingGuide.Infrastructure.Maps.Mapsforge;

namespace HikingGuide.App;

public sealed class MapsforgeCombinationWindow : Window
{
    private readonly TextBox name = new() { MinWidth = 200 };
    private readonly ComboBox overlap = new() { MinWidth = 180 };
    private readonly CheckBox contours = new() { Content = "显示 MAP 自带等高线" };
    private readonly TextBox categories = new() { MinWidth = 220 };
    private readonly DataGrid grid;
    private readonly MemberRow[] rows;
    private readonly MapsforgeCombination? existing;
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    public MapsforgeCombination? Result { get; private set; }

    public MapsforgeCombinationWindow(MapsforgeFile[] files, MapsforgeCombination? item, bool copy)
    {
        existing = copy ? null : item;
        Title = item is null ? "新建 MAP 组合" : copy ? "复制 MAP 组合" : "编辑 MAP 组合";
        Width = 820;
        Height = 510;
        MinWidth = 700;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        name.Text = item is null ? "" : item.Name + (copy ? "（副本）" : "");
        overlap.ItemsSource = Enum.GetValues<MapsforgeOverlap>().Select(policy => new Choice(policy, OverlapLabel(policy))).ToArray();
        overlap.DisplayMemberPath = nameof(Choice.Label);
        overlap.SelectedValuePath = nameof(Choice.Value);
        overlap.SelectedValue = item?.Overlap ?? MapsforgeOverlap.PrioritySupplement;
        contours.IsChecked = item?.ShowContours ?? false;
        categories.Text = string.Join(", ", item?.CategoryFilter ?? []);
        var byId = item?.Members.ToDictionary(member => member.FileId) ?? [];
        rows = files.Select(file => new MemberRow(file, byId.GetValueOrDefault(file.Id))).ToArray();
        grid = new DataGrid { AutoGenerateColumns = false, CanUserAddRows = false, ItemsSource = rows };
        grid.Columns.Add(new DataGridCheckBoxColumn { Header = "加入", Binding = new Binding(nameof(MemberRow.Include)), Width = 48 });
        grid.Columns.Add(new DataGridCheckBoxColumn { Header = "启用", Binding = new Binding(nameof(MemberRow.Enabled)), Width = 48 });
        grid.Columns.Add(new DataGridTextColumn { Header = "成员名称", Binding = new Binding(nameof(MemberRow.Name)), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "优先级", Binding = new Binding(nameof(MemberRow.Priority)), Width = 65 });
        grid.Columns.Add(new DataGridComboBoxColumn
        {
            Header = "用途", ItemsSource = new[] { "基础地图", "区域补充地图", "专题叠加地图" },
            SelectedItemBinding = new Binding(nameof(MemberRow.Purpose)), Width = 110
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "要素类别（逗号分隔）", Binding = new Binding(nameof(MemberRow.Categories)),
            Width = new DataGridLength(2, DataGridLengthUnitType.Star)
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "文件头覆盖范围", Binding = new Binding(nameof(MemberRow.Coverage)), IsReadOnly = true,
            Width = new DataGridLength(2, DataGridLengthUnitType.Star)
        });
        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        top.Children.Add(new TextBlock { Text = "名称", Margin = new Thickness(2, 4, 8, 0) });
        top.Children.Add(name);
        top.Children.Add(new TextBlock { Text = "重叠策略", Margin = new Thickness(16, 4, 8, 0) });
        top.Children.Add(overlap);
        var save = new Button { Content = "保存", IsDefault = true, MinWidth = 82, Margin = new Thickness(6) };
        save.Click += OnSave;
        var bottom = new StackPanel();
        var options = new WrapPanel { Margin = new Thickness(0, 6, 0, 6) };
        options.Children.Add(contours);
        options.Children.Add(new TextBlock { Text = "组合类别（! 排除）", Margin = new Thickness(16, 0, 6, 0) });
        options.Children.Add(categories);
        bottom.Children.Add(options);
        bottom.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(save);
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, MinWidth = 82, Margin = new Thickness(6) });
        bottom.Children.Add(buttons);
        var layout = new DockPanel { Margin = new Thickness(12), LastChildFill = true };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(top);
        layout.Children.Add(bottom);
        layout.Children.Add(grid);
        Content = layout;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!grid.CommitEdit(DataGridEditingUnit.Cell, true) || !grid.CommitEdit(DataGridEditingUnit.Row, true)) return;
        if (string.IsNullOrWhiteSpace(name.Text)) { status.Text = "请输入组合名称。"; return; }
        var members = rows.Where(row => row.Include).Select(row => row.ToMember()).OrderByDescending(member => member.Priority).ToArray();
        if (members.Length == 0) { status.Text = "至少加入一个 MAP 文件。"; return; }
        var policy = overlap.SelectedValue is MapsforgeOverlap selected ? selected : MapsforgeOverlap.PrioritySupplement;
        if (contours.IsChecked == true && existing?.ShowContours != true &&
            MessageBox.Show(this, "同时显示 MAP 自带等高线和动态等高线时，两者可能重叠。启用 MAP 等高线？",
                "MAP 自带等高线", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Result = new(existing?.Id ?? Guid.NewGuid(), name.Text.Trim(), policy, members)
            { ShowContours = contours.IsChecked == true, CategoryFilter = SplitCategories(categories.Text) };
        DialogResult = true;
    }

    internal static string OverlapLabel(MapsforgeOverlap policy) => policy switch
    {
        MapsforgeOverlap.PriorityOverride => "优先级覆盖",
        MapsforgeOverlap.StackAll => "全部叠加",
        MapsforgeOverlap.SelectedCategories => "指定类别叠加",
        _ => "优先级补充"
    };

    private sealed record Choice(MapsforgeOverlap Value, string Label);

    private static string[] SplitCategories(string value) =>
        value.Split([',', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public sealed class MemberRow(MapsforgeFile file, MapsforgeMember? member)
    {
        public bool Include { get; set; } = member is not null;
        public bool Enabled { get; set; } = member?.Enabled ?? true;
        public string Name { get; set; } = member?.Name ?? file.Name;
        public int Priority { get; set; } = member?.Priority ?? 0;
        public string Purpose { get; set; } = member?.Purpose switch
        {
            MapsforgePurpose.RegionalSupplement => "区域补充地图",
            MapsforgePurpose.ThematicOverlay => "专题叠加地图",
            _ => "基础地图"
        };
        public string Categories { get; set; } = string.Join(", ", member?.Categories ?? []);
        public string Coverage => file.Header.Coverage.ToString();

        internal MapsforgeMember ToMember() => new(file.Id, string.IsNullOrWhiteSpace(Name) ? file.Name : Name.Trim(),
            Enabled, Priority, Purpose switch
            {
                "区域补充地图" => MapsforgePurpose.RegionalSupplement,
                "专题叠加地图" => MapsforgePurpose.ThematicOverlay,
                _ => MapsforgePurpose.BaseMap
            }, SplitCategories(Categories));
    }
}
