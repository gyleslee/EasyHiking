using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using HikingGuide.Application.Maps;
using HikingGuide.Application.TrackFiles;
using HikingGuide.App.ViewModels;

namespace HikingGuide.App.LocalTracks;

internal sealed partial class LocalTrackPanel
{
    private readonly HashSet<string> _remembered = new(LocalTrackIndex.Paths);
    private readonly HashSet<string> _reportedMissing = new(LocalTrackIndex.Paths);
    private readonly Dictionary<string, TrackIndexRow> _visibleTracks = new(LocalTrackIndex.Paths);
    private readonly Dictionary<string, (long Bytes, long Stamp, TrackImportResult Track)> _previewCache = new(LocalTrackIndex.Paths);
    private TrackIndexRow[] _transientTracks = [];
    private DataGrid? _previewGrid;
    private string? _pickedPath;
    private Dictionary<Guid, TrackIndexRow> _mapRows = [];
    private ContextMenu? _localMapMenu;

    private DataGrid? _rangeGrid;
    private int _rangeAnchor;
    private Point _rowPressPoint;
    private TrackIndexRow[] _rangeBase = [];
    private bool _rowSelectionUpdating;
    private bool _rangeDragging;
    private bool _fileDrag;
    private readonly DispatcherTimer _rowDragTimer = new() { Interval = TimeSpan.FromMilliseconds(70) };

    private void UpdateRowDrag()
    {
        if (_rangeGrid is not { } grid || !_rangeDragging) return;
        var point = Mouse.GetPosition(grid);
        var body = FavoritesPanel.Descendants<ScrollContentPresenter>(grid).FirstOrDefault();
        if (body is null) return;
        var bounds = body.TransformToAncestor(grid).TransformBounds(new Rect(body.RenderSize));
        if (bounds.Width < 1 || bounds.Height < 1) return;
        if (point.Y < bounds.Top || point.Y > bounds.Bottom)
        {
            var scroller = FavoritesPanel.Descendants<ScrollViewer>(grid).FirstOrDefault();
            if (point.Y < bounds.Top) scroller?.LineUp();
            else scroller?.LineDown();
        }
        var hit = grid.InputHitTest(new Point(Math.Clamp(point.X, bounds.Left + .5, bounds.Right - .5),
            Math.Clamp(point.Y, bounds.Top + .5, bounds.Bottom - .5))) as DependencyObject;
        if (Ancestor<DataGridRow>(hit)?.Item is TrackIndexRow row)
            SelectRowRange(grid, _rangeAnchor, grid.Items.IndexOf(row), _rangeBase);
        else if (point.Y >= bounds.Bottom && grid.Items.Count > 0)
            SelectRowRange(grid, _rangeAnchor, grid.Items.Count - 1, _rangeBase);
    }

    private void SelectRowRange(DataGrid grid, int start, int end, TrackIndexRow[] prior)
    {
        if (start < 0 || end < 0) return;
        var wanted = prior.Concat(grid.Items.OfType<TrackIndexRow>().Skip(Math.Min(start, end))
            .Take(Math.Abs(end - start) + 1)).ToHashSet();
        _rowSelectionUpdating = true;
        try
        {
            foreach (var selected in Selection(grid))
                if (!wanted.Remove(selected)) grid.SelectedItems.Remove(selected);
            foreach (var row in wanted) grid.SelectedItems.Add(row);
        }
        finally { _rowSelectionUpdating = false; }
    }

    private void EndRowDrag()
    {
        var grid = _rangeGrid;
        _rangeGrid = null;
        _rangeDragging = false;
        _fileDrag = false;
        _rowDragTimer.Stop();
        if (grid is not null && Mouse.Captured == grid) Mouse.Capture(null);
    }

    private async Task SetTrackVisibilityAsync(TrackIndexRow[] rows, bool shown, bool fit)
    {
        var changed = false;
        foreach (var row in rows)
        {
            changed |= shown ? _remembered.Add(row.Path) : _remembered.Remove(row.Path);
            if (shown) changed |= _visibleTracks.TryAdd(row.Path, row);
            else changed |= _visibleTracks.Remove(row.Path);
            row.ShownOnMap = _visibleTracks.ContainsKey(row.Path);
        }
        if (!shown)
        {
            var paths = rows.Select(row => row.Path).ToHashSet(LocalTrackIndex.Paths);
            if (_transientTracks.Any(row => paths.Contains(row.Path)))
            {
                _transientTracks = _transientTracks.Where(row => !paths.Contains(row.Path)).ToArray();
                changed = true;
            }
            if (_pickedPath is { } selected && paths.Contains(selected)) _pickedPath = null;
        }
        if (changed) SaveState();
        if (shown && rows.Length > 0) await _main.Map.PrioritizeTrackLayerAsync("local");
        if (changed || fit) await RefreshMapTracksAsync(fit ? rows.Select(row => row.Path).ToArray() : []);
    }

    private async Task RefreshMountedTrackRowsAsync()
    {
        if (_remembered.Count == 0 && _visibleTracks.Count == 0 && _transientTracks.Length == 0) return;
        _remembered.RemoveWhere(path => !_state.Roots.Any(root => LocalTrackIndex.Contains(root, path)));
        var old = _visibleTracks.Values.ToDictionary(row => row.Path, LocalTrackIndex.Paths);
        var oldPreview = _transientTracks.Select(row => (row.Path, row.Bytes, row.Stamp)).ToHashSet();
        var transient = _transientTracks.Select(row => row.Path).ToHashSet(LocalTrackIndex.Paths);
        _visibleTracks.Clear();
        foreach (var row in _snapshot.Files)
        {
            row.ShownOnMap = _remembered.Contains(row.Path) && row.Error is null;
            if (row.ShownOnMap) _visibleTracks[row.Path] = row;
        }
        _transientTracks = _snapshot.Files.Where(row => transient.Contains(row.Path)).ToArray();
        if (!old.Values.Select(row => (row.Path, row.Bytes, row.Stamp)).ToHashSet()
            .SetEquals(_visibleTracks.Values.Select(row => (row.Path, row.Bytes, row.Stamp))) ||
            !oldPreview.SetEquals(_transientTracks.Select(row => (row.Path, row.Bytes, row.Stamp))))
            await RefreshMapTracksAsync([]);
        if (_disposed) return;
        _reportedMissing.IntersectWith(_remembered);
        _reportedMissing.ExceptWith(_visibleTracks.Keys);
        var missing = _remembered.Where(path => !_visibleTracks.ContainsKey(path) && _reportedMissing.Add(path)).ToList();
        if (missing.Count > 0)
            ShowBatch($"有 {missing.Count} 条已勾选轨迹在原位置找不到或无法读取。恢复文件后可重新扫描。", missing);
    }

    internal MainWindow? Host { get; init; }

    private void ShowTrackInfo(TrackIndexRow? row, int count = 1)
    {
        if (row is null) { _main.SetLocalTrackProperties(null); return; }
        var stats = row.Stats;
        static string Measure(double? value, string unit) => value.HasValue ? $"{value:0.##} {unit}" : "—";
        _main.SetLocalTrackProperties([
            new("轨迹名称", row.Name),
            new("来源", count > 1 ? $"轨迹管理（选中 {count} 条，显示当前条）" : "轨迹管理"),
            new("记录日期", stats?.Date?.ToString("yyyy-MM-dd") ?? "—"),
            new("距离", Measure(stats?.Distance, "km")),
            new("GPS 爬升", Measure(stats?.Ascent, "m")),
            new("GPS 下降", Measure(stats?.Descent, "m")),
            new("最高海拔", Measure(stats?.Maximum, "m")),
            new("最低海拔", Measure(stats?.Minimum, "m")),
            new("全程用时", stats?.Elapsed?.ToString(@"d\.hh\:mm\:ss") ?? "—"),
            new("全程均速", Measure(stats?.Average, "km/h")),
            new("运动均速", Measure(stats?.MovingAverage, "km/h")),
            new("轨迹点", stats?.Points.ToString() ?? "—"),
            new("标注数", stats?.Markers.ToString() ?? "—"),
            new("文件格式", row.Format),
            new("所在文件夹", row.Folder)
        ]);
    }

    private void LocateRightRow(TrackIndexRow row)
    {
        var folder = _snapshot.Folders.FirstOrDefault(f => LocalTrackIndex.Paths.Equals(f.Path, row.Folder));
        if (folder == null) return;
        _updating = true;
        try
        {
            _state.Right = folder.Path;
            _destination.SelectedItem = folder;
            if (!FilterTracks(_rightSearch, folder.Path).Contains(row))
                _rightSearch.Input.Clear();
            _rightSearch.Stop();
            SetItems(_b, FilterTracks(_rightSearch, folder.Path));
            _b.UnselectAll();
            _b.SelectedItem = row;
            _b.ScrollIntoView(row);
            _previewGrid = _b;
        }
        finally { _updating = false; }
        SaveState();
    }

    private async Task PreviewAsync(TrackIndexRow[] rows, DataGrid? source = null, bool fit = true)
    {
        _previewGrid = source;
        _transientTracks = rows;
        ShowTrackInfo(source?.CurrentItem is TrackIndexRow focus && rows.Contains(focus) ? focus : rows.FirstOrDefault(), rows.Length);
        if (rows.Length > 0 && source != null && Host != null)
            await Host.ShowObjectPropertiesAsync(CancellationToken.None);
        _pickedPath = null;
        if (rows.Length > 0) await _main.Map.PrioritizeTrackLayerAsync("local");
        await RefreshMapTracksAsync(fit ? rows.Select(row => row.Path).ToArray() : [], debounce: true);
    }

    private Task ClearPreviewAsync() => PreviewAsync([], fit: false);

    private async Task RefreshMapTracksAsync(string[] focus, bool debounce = false)
    {
        _preview?.Cancel();
        if (_disposed || !_main.Map.IsReady) return;
        using var request = new CancellationTokenSource();
        _preview = request;
        var token = request.Token;
        try
        {
            if (debounce) await Task.Delay(100, token);
            var rows = _visibleTracks.Values.Concat(_transientTracks).DistinctBy(row => row.Path, LocalTrackIndex.Paths).ToArray();
            var keep = rows.Select(row => row.Path).ToHashSet(LocalTrackIndex.Paths);
            foreach (var stale in _previewCache.Keys.Where(path => !keep.Contains(path)).ToArray()) _previewCache.Remove(stale);
            var results = new List<TrackImportResult>();
            var mapRows = new Dictionary<Guid, TrackIndexRow>();
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (!_previewCache.TryGetValue(row.Path, out var entry) || entry.Bytes != row.Bytes || entry.Stamp != row.Stamp)
                {
                    var parsed = await Task.Run(() => _main.LocalTrackFiles.ImportAsync(row.Path, cancellationToken: token), token);
                    token.ThrowIfCancellationRequested();
                    if (!parsed.IsSuccess) continue;
                    parsed.SourceFile = row.Path;
                    entry = (row.Bytes, row.Stamp, parsed);
                    _previewCache[row.Path] = entry;
                }
                mapRows[MapViewModel.LocalTrackMapId(row.Path)] = row;
                results.Add(entry.Track);
            }
            _mapRows = mapRows;
            var selected = _pickedPath is { } current ? [MapViewModel.LocalTrackMapId(current)] :
                _transientTracks.Select(row => MapViewModel.LocalTrackMapId(row.Path)).ToArray();
            await _main.Map.SetLocalTrackPreviewAsync(results, fit: false, selected: selected,
                focus: focus.Select(MapViewModel.LocalTrackMapId).ToArray());
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { SetStatus($"地图预览失败。{error.Message}"); }
        finally { if (ReferenceEquals(_preview, request)) _preview = null; }
    }

    private async void OnLocalMapPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MapViewModel.IsReady) && _main.Map.IsReady)
            await RefreshMapTracksAsync([]);
    }

    private async void OnLocalTrackPicked(object? sender, MapEventMessage message)
    {
        if (_disposed) return;
        if (message.Type == "LocalTrackSelectionCleared")
        {
            await ClearPreviewAsync();
            return;
        }
        if (message.TrackId is not { } id || !_mapRows.TryGetValue(id, out var row)) return;
        if (message.Type == "LocalTrackClicked")
        {
            if (Host != null) await Host.RevealLocalTracksAsync();
            LocateRightRow(row);
            if (Host != null) await Host.ShowObjectPropertiesAsync(CancellationToken.None);
        }
        ShowTrackInfo(row);
        _pickedPath = row.Path;
        await _main.Map.SetLocalTrackSelectionAsync([id]);
        if (message.Type != "LocalTrackContextMenuRequested" || _job is not null) return;
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint, PlacementTarget = Owner };
        _localMapMenu = menu;
        menu.Closed += (_, _) => { if (ReferenceEquals(_localMapMenu, menu)) _localMapMenu = null; };
        AddProjectImports(menu, [row]);
        menu.Items.Add(new Separator());
        AddItem(menu, "删除轨迹（移动到回收站）", () => DeleteRowsAsync([row]));
        menu.IsOpen = true;
    }
}
