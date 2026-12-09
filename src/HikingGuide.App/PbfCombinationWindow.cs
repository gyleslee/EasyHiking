using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using HikingGuide.Application.Maps;

namespace HikingGuide.App;

internal sealed class PbfCombinationWindow : Window
{
    public VectorMapConfiguration? Result { get; private set; }

    public PbfCombinationWindow(IEnumerable<PbfMapSource> sources, VectorMapConfiguration? current)
    {
        Title = current is null ? "新建地图组合" : "编辑地图组合";
        Width = 590;
        Height = 450;
        MinWidth = 500;
        MinHeight = 360;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var rows = sources.Select((source, index) => new MemberRow(source,
            current?.Members.FirstOrDefault(member => member.SourceId == source.Id), index + 1)).ToArray();
        var root = new DockPanel { Margin = new Thickness(12) };
        var header = new StackPanel();
        var name = new TextBox { Text = current?.Name ?? "", Margin = new Thickness(0, 4, 0, 8) };
        header.Children.Add(new TextBlock { Text = "组合名称" });
        header.Children.Add(name);
        header.Children.Add(new TextBlock { Text = "勾选纳入组合的 GOL。优先级数字越小越优先。", Margin = new Thickness(0, 0, 0, 8) });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0) };
        var save = new Button { Content = "保存组合", IsDefault = true, MinWidth = 85 };
        footer.Children.Add(save);
        footer.Children.Add(new Button { Content = "取消", IsCancel = true, MinWidth = 70, Margin = new Thickness(8, 0, 0, 0) });
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var grid = new DataGrid { ItemsSource = rows, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false };
        grid.Columns.Add(new DataGridCheckBoxColumn { Header = "加入", Binding = new Binding(nameof(MemberRow.Included)), Width = 56 });
        grid.Columns.Add(new DataGridTextColumn { Header = "数据源", Binding = new Binding(nameof(MemberRow.Name)), IsReadOnly = true, Width = new(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "优先级", Binding = new Binding(nameof(MemberRow.Priority)), Width = 72 });
        grid.Columns.Add(new DataGridCheckBoxColumn { Header = "启用", Binding = new Binding(nameof(MemberRow.Enabled)), Width = 56 });
        root.Children.Add(grid);
        Content = root;
        save.Click += (_, _) =>
        {
            if (!grid.CommitEdit(DataGridEditingUnit.Cell, true) || !grid.CommitEdit(DataGridEditingUnit.Row, true)) return;
            var members = rows.Where(row => row.Included).OrderBy(row => row.Priority).Select(row =>
                new VectorMapMember(row.SourceId, row.Priority, row.Enabled)).ToArray();
            var label = name.Text.Trim();
            if (label.Length == 0 || members.Length == 0 || members.Any(member => member.Priority < 1))
            {
                MessageBox.Show(this, "请填写名称，至少加入一个 GOL，并填写大于零的优先级。", Title);
                return;
            }
            Result = (current ?? new(Guid.NewGuid(), label, members)) with { Name = label, Members = members };
            DialogResult = true;
        };
    }

    private sealed class MemberRow(PbfMapSource source, VectorMapMember? member, int defaultPriority)
    {
        public Guid SourceId => source.Id;
        public string Name => source.DisplayName;
        public bool Included { get; set; } = member is not null;
        public int Priority { get; set; } = member?.Priority ?? defaultPriority;
        public bool Enabled { get; set; } = member?.Enabled ?? true;
    }
}
