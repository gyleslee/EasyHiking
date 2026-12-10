using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HikingGuide.Application.TrackFiles;

namespace HikingGuide.App.LocalTracks;

internal sealed partial class LocalTrackPanel
{
    private const string DragType = "EasyHiking.LocalTrackRows";
    private static readonly (string Header, string Property, string? Format, string? Unit, double Width)[] Fields =
    [
        ("轨迹名称", "Name", null, null, 155), ("轨迹记录日期", "Stats.Date", "yyyy-MM-dd", null, 86),
        ("距离", "Stats.Distance", "0.0", "km", 63.6), ("累积爬升", "Stats.Ascent", "0", "m", 56.8),
        ("累积下降", "Stats.Descent", "0", "m", 58.4), ("全程均速", "Stats.Average", "0.0", "km/h", 58),
        ("运动均速", "Stats.MovingAverage", "0.0", "km/h", 58), ("全程用时", "Stats.Elapsed", null, null, 59.6),
        ("运动用时", "Stats.Moving", null, null, 59.6), ("休息时间", "Stats.Rest", null, null, 58.8),
        ("最高海拔", "Stats.Maximum", "0", "m", 59.6), ("最低海拔", "Stats.Minimum", "0", "m", 61.2),
        ("标注数", "Stats.Markers", "0", null, 47.8), ("文件大小", "Size", "0.00", "MB", 60),
        ("GPS点数", "Stats.Points", "0", null, 59.6), ("文件格式", "Format", null, null, 58.4),
        ("图片链接数", "Stats.Images", "0", null, 69.6)
    ];
    private static readonly DependencyPropertyDescriptor[] SharedColumnProperties =
    [
        DependencyPropertyDescriptor.FromProperty(DataGridColumn.WidthProperty, typeof(DataGridColumn)),
        DependencyPropertyDescriptor.FromProperty(DataGridColumn.VisibilityProperty, typeof(DataGridColumn))
    ];
    private readonly DispatcherTimer _columnSave = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly List<(DataGridColumn Column, EventHandler Handler)> _columnHandlers = [];
    private DispatcherOperation? _columnSync;
    private DataGrid? _columnSource;
    private bool _syncingColumns;

    private static DataGrid CreateGrid()
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, SelectionMode = DataGridSelectionMode.Extended,
            SelectionUnit = DataGridSelectionUnit.FullRow, CanUserAddRows = false, CanUserDeleteRows = false,
            CanUserResizeRows = false, EnableColumnVirtualization = true, EnableRowVirtualization = true,
            FrozenColumnCount = 1, AllowDrop = true, MinWidth = 0
        };
        VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
        ScrollViewer.SetHorizontalScrollBarVisibility(grid, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(grid, ScrollBarVisibility.Visible);
        var rows = new Style(typeof(DataGridRow));
        rows.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(nameof(TrackIndexRow.Path))));
        grid.RowStyle = rows;
        foreach (var (header, property, format, unit, width) in Fields)
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = header, SortMemberPath = property, Width = new DataGridLength(width),
                Binding = new Binding(property) { Converter = CellFormat.Instance, ConverterParameter = (format, unit),
                    FallbackValue = "—", TargetNullValue = "—" }
            });
        return grid;
    }

    private sealed class CellFormat : IValueConverter
    {
        internal static readonly CellFormat Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
        {
            null => "—",
            DateTimeOffset date => date.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeSpan time => $"{(long)time.TotalHours:00}:{time.Minutes:00}",
            IFormattable number when parameter is ValueTuple<string?, string?> { Item1: { } format, Item2: var unit } =>
                number.ToString(format, CultureInfo.InvariantCulture) + (unit is null ? "" : " " + unit),
            _ => value.ToString() ?? "—"
        };
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }

    private static ColumnState[] Columns(DataGrid grid) => grid.Columns.Select(column => new ColumnState(
        column.Header.ToString()!, column.DisplayIndex, column.Width.Value,
        column.Visibility == Visibility.Visible, column.SortDirection)).ToArray();

    private static void RestoreColumns(DataGrid grid, ColumnState[] states)
    {
        foreach (var entry in states.OrderBy(column => column.Index))
        {
            var header = entry.Header.Split('(')[0];
            if (grid.Columns.FirstOrDefault(column => Equals(column.Header, header)) is not { } column) continue;
            column.DisplayIndex = Math.Clamp(entry.Index, 0, grid.Columns.Count - 1);
            if (double.IsFinite(entry.Width)) column.Width = new DataGridLength(Math.Clamp(entry.Width, 30, 1500));
            column.Visibility = entry.Visible ? Visibility.Visible : Visibility.Collapsed;
            column.SortDirection = entry.Sort;
        }
    }

    private static void CopyColumnLayout(DataGrid source, DataGrid target)
    {
        foreach (var from in source.Columns.OrderBy(column => column.DisplayIndex))
        {
            var to = target.Columns.First(column => Equals(column.Header, from.Header));
            if (to.DisplayIndex != from.DisplayIndex) to.DisplayIndex = from.DisplayIndex;
            if (to.Width.Value != from.Width.Value || to.Width.UnitType != from.Width.UnitType)
                to.Width = new DataGridLength(from.Width.Value, from.Width.UnitType);
            if (to.Visibility != from.Visibility) to.Visibility = from.Visibility;
        }
    }

    private void ScheduleColumnSynchronization(DataGrid source)
    {
        if (_disposed || _syncingColumns) return;
        _columnSource = source;
        _columnSync ??= Dispatcher.InvokeAsync(SynchronizeColumns, DispatcherPriority.DataBind);
    }

    private void SynchronizeColumns()
    {
        _columnSync = null;
        if (_columnSource is not { } source) return;
        _columnSource = null;
        _syncingColumns = true;
        try { CopyColumnLayout(source, source == _a ? _b : _a); }
        finally { _syncingColumns = false; }
        if (_disposed) return;
        _columnSave.Stop();
        _columnSave.Start();
    }

    private void FinishColumnSynchronization()
    {
        _columnSync?.Abort();
        SynchronizeColumns();
        _columnSave.Stop();
        foreach (var (column, handler) in _columnHandlers)
            foreach (var property in SharedColumnProperties) property.RemoveValueChanged(column, handler);
        _columnHandlers.Clear();
    }

    private static void ApplySort(DataGrid grid, DataGridColumn column, ListSortDirection direction)
    {
        foreach (var other in grid.Columns) other.SortDirection = other == column ? direction : null;
        if (grid.ItemsSource is null) return;
        var view = CollectionViewSource.GetDefaultView(grid.ItemsSource);
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(new SortDescription(column.SortMemberPath, direction));
        }
    }

    private static TrackIndexRow[] Selection(DataGrid grid) => grid.SelectedItems.OfType<TrackIndexRow>().ToArray();

    private void BindGrid(DataGrid grid)
    {
        grid.Sorting += (_, e) =>
        {
            e.Handled = true;
            ApplySort(grid, e.Column, e.Column.SortDirection == ListSortDirection.Ascending
                ? ListSortDirection.Descending : ListSortDirection.Ascending);
            SaveState();
        };
        grid.ColumnDisplayIndexChanged += (_, _) => ScheduleColumnSynchronization(grid);
        foreach (var column in grid.Columns)
        {
            EventHandler changed = (_, _) => ScheduleColumnSynchronization(grid);
            foreach (var property in SharedColumnProperties) property.AddValueChanged(column, changed);
            _columnHandlers.Add((column, changed));
        }
        grid.PreviewMouseLeftButtonUp += (_, _) => { _canDrag = false; _dragRows = []; };
        grid.SelectionChanged += async (_, _) =>
        {
            if (!_updating && IsVisible && (grid.SelectedItems.Count > 0 || _previewList == grid))
                await PreviewAsync(Selection(grid), grid);
        };
        grid.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (Ancestor<DataGridColumnHeader>(e.OriginalSource as DependencyObject) is { } column)
            {
                column.ToolTip = column.Content;
                grid.ContextMenu = ColumnMenu(grid);
            }
            else
            {
                if (Ancestor<DataGridRow>(e.OriginalSource as DependencyObject) is { Item: TrackIndexRow row } && !grid.SelectedItems.Contains(row))
                    grid.SelectedItem = row;
                grid.ContextMenu = RowMenu(grid);
            }
        };
        grid.PreviewMouseLeftButtonDown += async (_, e) =>
        {
            _dragOrigin = e.GetPosition(grid);
            var row = Ancestor<DataGridRow>(e.OriginalSource as DependencyObject)?.Item as TrackIndexRow;
            _canDrag = row is not null;
            _dragRows = row is not null && grid.SelectedItems.Contains(row) ? Selection(grid) : [];
            if (_dragRows.Length != 0)
            {
                if (_previewList == grid) await _main.Map.PrioritizeTrackLayerAsync("local");
                else await PreviewAsync(_dragRows, grid);
            }
        };
        grid.MouseMove += (_, e) =>
        {
            if (!_canDrag || e.LeftButton != MouseButtonState.Pressed) return;
            var delta = e.GetPosition(grid) - _dragOrigin;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            var rows = _dragRows.Length > 0 ? _dragRows : Selection(grid);
            if (rows.Length == 0) return;
            _canDrag = false;
            DragDrop.DoDragDrop(grid, new DataObject(DragType, rows), DragDropEffects.Move | DragDropEffects.Copy);
        };
        grid.DragOver += (_, e) => UpdateDragEffect(e, GridFolder(grid));
        grid.Drop += async (_, e) => await DropAsync(e, GridFolder(grid));
    }

    private static T? Ancestor<T>(DependencyObject? node) where T : DependencyObject
    {
        for (; node is not null; node = node is Visual or System.Windows.Media.Media3D.Visual3D
                 ? System.Windows.Media.VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is T value) return value;
        return null;
    }

    private string? GridFolder(DataGrid grid) => ReferenceEquals(grid, _a) ? _state.Left : _state.Right;
    private static string? FolderAt(DragEventArgs e) =>
        (Ancestor<TreeViewItem>(e.OriginalSource as DependencyObject)?.Tag as TrackFolder)?.Path;

    private static void UpdateDragEffect(DragEventArgs e, string? folder)
    {
        e.Handled = true;
        e.Effects = folder is null || !e.Data.GetDataPresent(DragType) ? DragDropEffects.None
            : e.KeyStates.HasFlag(DragDropKeyStates.ControlKey) ? DragDropEffects.Copy : DragDropEffects.Move;
    }

    private async Task DropAsync(DragEventArgs e, string? folder)
    {
        if (folder is null || e.Data.GetData(DragType) is not TrackIndexRow[] rows) return;
        e.Handled = true;
        await TransferAsync(rows, folder, e.KeyStates.HasFlag(DragDropKeyStates.ControlKey));
    }

    private ContextMenu ColumnMenu(DataGrid grid)
    {
        var menu = new ContextMenu();
        foreach (var column in grid.Columns)
        {
            var item = new MenuItem { Header = column.Header, IsCheckable = true, IsChecked = column.Visibility == Visibility.Visible };
            item.Click += (_, _) =>
            {
                column.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
            };
            menu.Items.Add(item);
        }
        AddItem(menu, "恢复默认列设置", () =>
        {
            for (var i = 0; i < Fields.Length; i++)
            {
                var column = grid.Columns[i];
                column.DisplayIndex = i; column.Width = new DataGridLength(Fields[i].Width);
                column.Visibility = Visibility.Visible; column.SortDirection = null;
            }
            SetItems(grid, grid.ItemsSource?.OfType<TrackIndexRow>() ?? []);
            return Task.CompletedTask;
        });
        return menu;
    }

    private static void AddItem(ItemsControl menu, string label, Func<Task> action, bool enabled = true)
    {
        var item = new MenuItem { Header = label, IsEnabled = enabled };
        item.Click += async (_, _) => await action();
        menu.Items.Add(item);
    }

    private async Task PreviewAsync(TrackIndexRow[] rows, DataGrid? source = null, bool fit = true)
    {
        _preview?.Cancel();
        if (rows.Length == 0) { await ClearPreviewAsync(); return; }
        _previewList = source;
        using var preview = new CancellationTokenSource();
        _preview = preview;
        var token = preview.Token;
        try
        {
            await _main.Map.PrioritizeTrackLayerAsync("local");
            await Task.Delay(150, token);
            var tracks = await Task.Run(async () =>
            {
                var results = new List<TrackImportResult>();
                foreach (var row in rows.Take(8))
                {
                    token.ThrowIfCancellationRequested();
                    var result = await _main.LocalTrackFiles.ImportAsync(row.Path, cancellationToken: token);
                    if (result.IsSuccess) results.Add(result);
                }
                return results;
            }, token);
            token.ThrowIfCancellationRequested();
            await _main.Map.SetLocalTrackPreviewAsync(tracks, fit);
            if (_job is null) SetStatus(tracks.Count == 0 ? "所选文件无法预览。" :
                $"已选择 {rows.Length} 个文件 · 地图预览 {tracks.Count} 个文件");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { SetStatus($"预览失败。{error.Message}"); }
        finally { if (ReferenceEquals(_preview, preview)) _preview = null; }
    }

    private Task ClearPreviewAsync()
    {
        _previewList = null;
        _preview?.Cancel();
        return _main.Map.SetLocalTrackPreviewAsync([], false);
    }
}
