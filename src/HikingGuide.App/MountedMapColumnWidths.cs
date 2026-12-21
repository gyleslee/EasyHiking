using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HikingGuide.Application.Maps;

namespace HikingGuide.App;

internal static class MountedMapColumnWidths
{
    internal static void Attach(DataGrid grid, IGlobalSettingsService settings, string panel, TextBlock status) =>
        Attach(grid, settings, panel, message => status.Text = message);

    internal static void Attach(DataGrid grid, IGlobalSettingsService settings, string panel, Action<string> report)
    {
        string Key(DataGridColumn column) => $"{panel}:{((column as DataGridBoundColumn)?.Binding is Binding binding ? binding.Path.Path + (binding.ConverterParameter is string suffix && panel == "Online" ? ":" + suffix : "") : column.Header)}";
        foreach (var column in grid.Columns)
            if (settings.Current.MountedMapColumnWidths?.TryGetValue(Key(column), out var width) == true &&
                double.IsFinite(width) && width is >= 20 and <= 4000)
                column.Width = width;

        var savedOrder = settings.Current.MountedMapColumnOrder;
        var ordered = grid.Columns.OrderBy(column => savedOrder?.GetValueOrDefault(Key(column), int.MaxValue)
            ?? int.MaxValue).ToArray();
        for (int index = 0; index < ordered.Length; index++)
            ordered[index].DisplayIndex = index;
        grid.CanUserReorderColumns = true;

        grid.ColumnReordered += async (_, _) =>
        {
            var current = settings.Current;
            var order = new Dictionary<string, int>(current.MountedMapColumnOrder ?? []);
            foreach (var column in grid.Columns) order[Key(column)] = column.DisplayIndex;
            current.MountedMapColumnOrder = order;
            try { await settings.SaveAsync(); }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
            { report("地图列表列顺序未能保存：" + error.Message); }
        };

        async void Save()
        {
            grid.UpdateLayout();
            var current = settings.Current;
            var widths = new Dictionary<string, double>(current.MountedMapColumnWidths ?? []);
            bool changed = false;
            foreach (var column in grid.Columns)
            {
                double width = column.ActualWidth;
                if (!double.IsFinite(width) || width is < 20 or > 4000) continue;
                var key = Key(column);
                if (widths.TryGetValue(key, out var old) && Math.Abs(old - width) < .1) continue;
                widths[key] = width;
                changed = true;
            }
            if (!changed) return;
            current.MountedMapColumnWidths = widths;
            try { await settings.SaveAsync(); }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
            { report("地图列表列宽未能保存：" + error.Message); }
        }

        grid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, e) =>
        {
            if (!e.Canceled && IsHeaderGripper(e.OriginalSource)) Save();
        }), true);
        grid.AddHandler(Control.MouseDoubleClickEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (IsHeaderGripper(e.OriginalSource)) grid.Dispatcher.BeginInvoke((Action)Save, DispatcherPriority.ContextIdle);
        }), true);
    }

    private static bool IsHeaderGripper(object source)
    {
        for (var element = source as Visual; element is not null; element = VisualTreeHelper.GetParent(element) as Visual)
            if (element is Thumb thumb) return thumb.Name is "PART_LeftHeaderGripper" or "PART_RightHeaderGripper";
        return false;
    }
}

public sealed class MountedMapThemeNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Guid id ? PbfMapPanel.ThemeName(id) : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
