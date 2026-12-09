using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.Infrastructure.Maps.GeoDesk;

namespace HikingGuide.App;

internal sealed class OsmHikingRouteExportOptions : Window
{
    public string[] Roles { get; private set; } = [];
    public SpatialSearchCategory[] Categories { get; private set; } = [];
    public double Radius { get; private set; } = 200;
    public bool IncludeUnnamed { get; private set; }
    public bool IncludeMembers { get; private set; }
    public bool UseDem { get; private set; }

    public OsmHikingRouteExportOptions(HikingRouteSummary route, HikingRouteGeometry geometry, bool waypoints)
    {
        Title = waypoints ? "导出 GPX 及沿途地物" : "导出 GPX";
        Width = 460;
        MaxHeight = 640;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        var stack = new StackPanel { Margin = new(14) };
        Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        stack.Children.Add(new TextBlock { Text = route.Name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock { Text = route.State, TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 8) });
        var roles = geometry.Parts.Select(part => new CheckBox
        {
            Content = $"{HikingRouteGeometryBuilder.RoleName(part.Role)} · {part.Length / 1000:F2} km · {part.Segments.Length} 段",
            IsChecked = true, Tag = part.Role, Margin = new(0, 2, 0, 3)
        }).ToArray();
        foreach (var role in roles) stack.Children.Add(role);
        var dem = new CheckBox { Content = "用已选地形 DEM 补充轨迹高程", Margin = new(0, 5, 0, 8),
            IsEnabled = System.Windows.Application.Current is App app && app.DemProvider is not null &&
                        app.GlobalSettingsService.Current.Terrain3D?.TerrainDemDatabaseId is not null };
        stack.Children.Add(dem);
        var radius = new ComboBox { IsEditable = true, Text = "200", ItemsSource = new[] { "50", "100", "200", "500", "1000" } };
        var unnamed = new CheckBox { Content = "包含未命名地物", Margin = new(0, 2, 0, 3) };
        var members = new CheckBox { Content = "包含路线关系节点", Margin = new(0, 2, 0, 3), IsEnabled = geometry.Nodes.Length > 0 };
        var categories = GolSpatialSearch.Categories.Select(category => new CheckBox
        { Content = category.Name, IsChecked = category.SelectedByDefault, Tag = category, Margin = new(0, 3, 8, 3) }).ToArray();
        if (waypoints)
        {
            stack.Children.Add(new TextBlock { Text = "沿途距离（米）", Margin = new(0, 0, 0, 4) });
            stack.Children.Add(radius);
            var categoriesPanel = new WrapPanel { Margin = new(0, 5, 0, 4) };
            foreach (var category in categories) categoriesPanel.Children.Add(category);
            stack.Children.Add(categoriesPanel);
            stack.Children.Add(unnamed);
            stack.Children.Add(members);
        }
        var status = new TextBlock { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 8, 0, 0) };
        stack.Children.Add(buttons);
        var next = new Button { Content = "预览导出", IsDefault = true, Padding = new(12, 4, 12, 4), Margin = new(0, 0, 6, 0) };
        buttons.Children.Add(next);
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, Padding = new(12, 4, 12, 4) });
        next.Click += (_, _) =>
        {
            Roles = roles.Where(option => option.IsChecked == true).Select(option => (string)option.Tag).ToArray();
            if (Roles.Length == 0) { status.Text = "请选择要导出的主线或支线。"; return; }
            if (waypoints)
            {
                if (!double.TryParse(radius.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double distance) ||
                    !double.IsFinite(distance) || distance < 1 || distance > SpatialSearchExtent.MaximumRadiusMeters)
                { status.Text = "请输入 1 至 20,000 米之间的距离。"; return; }
                Categories = categories.Where(option => option.IsChecked == true).Select(option => (SpatialSearchCategory)option.Tag).ToArray();
                if (Categories.Length == 0 && members.IsChecked != true) { status.Text = "请选择地物类别或路线关系节点。"; return; }
                Radius = distance;
                IncludeUnnamed = unnamed.IsChecked == true;
                IncludeMembers = members.IsChecked == true;
            }
            UseDem = dem.IsChecked == true;
            DialogResult = true;
        };
    }
}
