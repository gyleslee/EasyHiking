using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.Infrastructure.Maps.GeoDesk;

namespace HikingGuide.App;

internal sealed record TrackPoiExportOptions(double Radius, SpatialSearchCategory[] Categories, bool IncludeUnnamed);

internal sealed class TrackPoiExportPanel : StackPanel
{
    private readonly CheckBox _include = new() { Content = "同时导出沿途地物（GOL）" };
    private readonly ComboBox _radius = new() { IsEditable = true, Text = "200",
        ItemsSource = new[] { "50", "100", "200", "500", "1000" }, MinWidth = 90 };
    private readonly CheckBox _unnamed = new() { Content = "包含未命名地物", Margin = new(0, 4, 0, 0) };
    private readonly CheckBox[] _categories = GolSpatialSearch.Categories.Select(category => new CheckBox
    {
        Content = category.Name, Tag = category, IsChecked = category.SelectedByDefault, Margin = new(0, 3, 10, 3)
    }).ToArray();
    private readonly TextBlock _error = new() { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap };

    public void DirectSearch(){ _include.IsChecked=true; _include.Visibility=Visibility.Collapsed; }
    public TrackPoiExportPanel()
    {
        Children.Add(_include);
        var details = new StackPanel { Margin = new(17, 6, 0, 2), Visibility = Visibility.Collapsed };
        Children.Add(details);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = "轨迹两侧距离（米）", VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) });
        row.Children.Add(_radius);
        details.Children.Add(row);
        var categories = new WrapPanel { Margin = new(0, 5, 0, 0) };
        foreach (var category in _categories) categories.Children.Add(category);
        details.Children.Add(categories);
        details.Children.Add(_unnamed);
        Children.Add(_error);
        _include.Checked += (_, _) => details.Visibility = Visibility.Visible;
        _include.Unchecked += (_, _) => { details.Visibility = Visibility.Collapsed; _error.Text = ""; };
    }

    public bool TryRead(bool containsTrack, out TrackPoiExportOptions? options)
    {
        options = null;
        _error.Text = "";
        if (_include.IsChecked != true) return true;
        if (!containsTrack) { _error.Text = "请先选择有可搜索线段的轨迹。"; return false; }
        if (!double.TryParse(_radius.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double radius) ||
            !double.IsFinite(radius) || radius < 1 || radius > SpatialSearchExtent.MaximumRadiusMeters)
        { _error.Text = "请输入 1 至 20,000 米之间的距离。"; return false; }
        var selected = _categories.Where(option => option.IsChecked == true).Select(option => (SpatialSearchCategory)option.Tag).ToArray();
        if (selected.Length == 0) { _error.Text = "请选择至少一种地物类别。"; return false; }
        options = new(radius, selected, _unnamed.IsChecked == true);
        return true;
    }
}
