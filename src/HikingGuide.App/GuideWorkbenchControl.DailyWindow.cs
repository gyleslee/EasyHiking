using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace HikingGuide.App;

public sealed partial class GuideWorkbenchControl
{
    private readonly DockPanel _dailyContent = new() { Margin = new Thickness(8) };
    private Window? _dailyWindow;

    private void ConfigureGuideGrid(DataGrid grid)
    {
        ObserveAutoFit(grid);
        if(grid==_table) grid.PreviewMouseRightButtonUp+=OpenGuideHeaderMenu;
        grid.CanUserReorderColumns = grid.CanUserResizeColumns = true;
        grid.MinColumnWidth = 32;
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding());
        text.SetBinding(ToolTipProperty, new Binding());
        text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        if (grid != _table) text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        text.SetValue(TextBlock.LineHeightProperty, grid==_table?16d:18d);
        text.SetValue(TextBlock.LineStackingStrategyProperty, LineStackingStrategy.BlockLineHeight);
        if (grid != _table) text.SetValue(MaxHeightProperty, 36d);
        text.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        var headerStyle = new Style(typeof(DataGridColumnHeader))
        {
            Setters =
            {
                new Setter(VerticalContentAlignmentProperty, VerticalAlignment.Center),
                new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                new Setter(ContentControl.ContentTemplateProperty, new DataTemplate { VisualTree = text })
            }
        };
        if (grid == _table)
            headerStyle.Setters.Add(new Setter(PaddingProperty, new Thickness(3, 1, 3, 1)));
        grid.ColumnHeaderStyle = headerStyle;
        grid.ColumnReordered += (_, _) => { SaveOrder(grid); if(grid==_table) RefreshPicker(); };
    }

    private void SaveOrder(DataGrid grid)
    {
        var settings = Host.GlobalSettingsService.Current;
        var order = grid.Columns.OrderBy(c => c.DisplayIndex).Select(c => _columnWidthKeys[c]).ToArray();
        if (grid == _days) settings.GuideDailyOrder = order;
        else
        {
            // Keep slots for optional plan and location columns absent in this project.
            var visible = order.ToHashSet();
            var queue = new Queue<string>(order);
            var merged = new List<string>();
            foreach (var key in settings.GuideNodeOrder ?? [])
                if (!visible.Contains(key)) merged.Add(key);
                else if (queue.TryDequeue(out var next)) merged.Add(next);
            settings.GuideNodeOrder = [..merged, ..queue];
        }
        _columnWidthsDirty = true;
        _columnWidthSaveTimer.Stop();
        _columnWidthSaveTimer.Start();
    }

    private static readonly string[] DefaultGuideOrder=["Guide:Index", "Guide:GuideNodeName", "Guide:Elevation", "Guide:Plan:10天行程", "Guide:Arrival:10天行程计划抵达时间", "Guide:Plan:12天行程", "Guide:Arrival:12天行程计划抵达时间", "Guide:Plan:11天行程", "Guide:Arrival:11天行程计划抵达时间", "Guide:ActualArrival", "Guide:PlannedDuration", "Guide:AverageSpeedDuration", "Guide:NaismithDuration", "Guide:DistanceFromStart", "Guide:SegmentDistance", "Guide:CumulativeAscent", "Guide:SegmentAscent", "Guide:UphillDistance", "Guide:CumulativeDescent", "Guide:SegmentDescent", "Guide:DownhillDistance", "Guide:FlatDistance", "Guide:RoadCondition", "Guide:Location:住宿", "Guide:Location:营地", "Guide:Location:下撤", "Guide:Location:补给", "Guide:Location:补生水", "Guide:Location:X电", "NodeWeather:0", "NodeWeather:6", "NodeWeather:1", "NodeWeather:7", "NodeWeather:3", "NodeWeather:9", "NodeWeather:2", "NodeWeather:8", "NodeWeather:10", "NodeWeather:4", "NodeWeather:5"];
    private static readonly Dictionary<string,double> DefaultGuideWidths=new(){
        ["Guide:Index"]=34,
        ["Guide:RoadCondition"]=205.2,
        ["Guide:GuideNodeName"]=138,
        ["Guide:Elevation"]=43.4,
        ["Balanced:Guide:Plan:11天行程"]=67.2,
        ["Balanced:NodeWeather:0"]=76.8,
        ["Balanced:NodeWeather:1"]=81.6,
        ["Balanced:NodeWeather:2"]=58,
        ["Balanced:NodeWeather:3"]=44.4,
        ["Balanced:NodeWeather:4"]=132.4,
        ["Balanced:NodeWeather:5"]=98,
        ["Balanced:NodeWeather:6"]=106,
        ["Balanced:NodeWeather:8"]=58,
        ["Balanced:NodeWeather:9"]=62,
        ["Balanced:NodeWeather:10"]=45.2,
        ["Balanced:NodeWeather:7"]=79.8,
    };
    private Window? _columnPicker;
    private readonly StackPanel _columnOptions=new();
    private string[] GuideOrder(string[]? saved)
    {
        var available=_table.Columns.Select(c=>_columnWidthKeys[c]).ToArray();
        var defaults=DefaultGuideOrder.Concat(available).Distinct().ToList();
        foreach(var key in available.Except(DefaultGuideOrder))
        {
            var before=key.StartsWith("Guide:Plan:")||key.StartsWith("Guide:Arrival:")?"Guide:ActualArrival":"NodeWeather:0";
            defaults.Remove(key);
            defaults.Insert(defaults.IndexOf(before),key);
        }
        return (saved is {Length:>0}?saved.Concat(defaults):defaults).Distinct().ToArray();
    }

    private void OpenGuideHeaderMenu(object sender,System.Windows.Input.MouseButtonEventArgs e)
    {
        var header=FindAncestor<DataGridColumnHeader>(e.OriginalSource as DependencyObject);
        if(header?.Column is not {} column)return;
        e.Handled=true;
        var menu=new ContextMenu{PlacementTarget=header};
        void Add(string title,Action action){
            var item=new MenuItem{Header=title};
            item.Click+=(_,_)=>action();
            menu.Items.Add(item);
        }
        Add("恢复默认布局",ResetGuideLayout);
        Add("隐藏列",()=>ChangeGuideColumn(column,false));
        Add("选择显示",ShowColumnPicker);
        menu.IsOpen=true;
    }

    private void SaveGuideVisibility()
    {
        var settings=Host.GlobalSettingsService.Current;
        settings.GuideWeatherVisible=weatherVisible.IsChecked==true;
        settings.GuideWeatherFields=fields.Order().ToArray();
        _columnWidthsDirty=true;
        _ = FlushColumnWidthsAsync();
    }

    private void ApplyGuideVisibility()
    {
        var hidden=(Host.GlobalSettingsService.Current.GuideHiddenColumns??[]).ToHashSet();
        foreach(var c in _table.Columns.Where(c=>!c.SortMemberPath.StartsWith("Weather")))
            c.Visibility=hidden.Contains(_columnWidthKeys[c])?Visibility.Collapsed:Visibility.Visible;
        if(_table.Columns.Count>0 && !_table.Columns.Any(c=>c.Visibility==Visibility.Visible))
            _table.Columns[0].Visibility=Visibility.Visible;
    }

    private void ChangeGuideColumn(DataGridColumn c,bool visible)
    {
        if(!_table.Columns.Contains(c))return;
        if(!visible&&_table.Columns.Count(x=>x.Visibility==Visibility.Visible)<=1){
            RefreshPicker();return;
        }
        if(c.SortMemberPath.StartsWith("Weather")){
            int index=int.Parse(c.SortMemberPath[7..]);
            if(visible){fields.Add(index);weatherVisible.IsChecked=true;}
            else fields.Remove(index);
        }
        else{
            var settings=Host.GlobalSettingsService.Current;
            var hidden=(settings.GuideHiddenColumns??[]).ToHashSet();
            if(visible)hidden.Remove(_columnWidthKeys[c]);else hidden.Add(_columnWidthKeys[c]);
            settings.GuideHiddenColumns=hidden.ToArray();
        }
        SaveGuideVisibility();
        RefreshWeatherCells();
    }

    private void ShowColumnPicker()
    {
        if(_columnPicker!=null){_columnPicker.WindowState=WindowState.Normal;_columnPicker.Activate();return;}
        var panel=new Window{Title="攻略数据 · 选择显示",Owner=Window.GetWindow(this),
            Width=290,Height=Math.Min(600,SystemParameters.WorkArea.Height),MinWidth=200,MinHeight=160,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false,
            Content=new ScrollViewer{Content=_columnOptions,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}};
        _columnPicker=panel;
        panel.Closed+=(_,_)=>{_columnPicker=null;_columnOptions.Children.Clear();};
        RefreshPicker();panel.Show();
    }

    private void RefreshPicker()
    {
        if(_columnPicker==null)return;
        _columnOptions.Children.Clear();
        foreach(var c in _table.Columns.OrderBy(c=>c.DisplayIndex)){
            var box=new CheckBox{Content=c.Header,IsChecked=c.Visibility==Visibility.Visible,Margin=new Thickness(12,4,6,4)};
            box.Click+=(_,_)=>ChangeGuideColumn(c,box.IsChecked==true);
            _columnOptions.Children.Add(box);
        }
    }

    private void ResetGuideLayout()
    {
        var settings=Host.GlobalSettingsService.Current;
        var widths=settings.GuideTableColumnWidths.Where(p=>p.Key.StartsWith("Daily:")).ToDictionary();
        foreach(var pair in DefaultGuideWidths)widths[pair.Key]=pair.Value;
        settings.GuideTableColumnWidths=widths;
        settings.GuideNodeOrder=GuideOrder(null);
        _autoFitPending.RemoveWhere(c=>_table.Columns.Contains(c));
        _table.FrozenColumnCount=0;
        RestoreOrder(_table);
        _table.FrozenColumnCount=3;
        RestoreRegisteredColumnWidths();
        FitGuideHeaders();
        SaveGuideVisibility();
        RefreshPicker();
    }
    private void RestoreOrder(DataGrid grid)
    {
        var settings = Host.GlobalSettingsService.Current;
        var keys = grid == _days ? settings.GuideDailyOrder : settings.GuideNodeOrder;
        if(grid==_table) keys=GuideOrder(keys);
        if (keys is not { Length: > 0 }) return;
        var pending = grid.Columns.ToList();
        int index = 0;
        foreach (var key in keys)
        {
            var column = pending.FirstOrDefault(c => _columnWidthKeys[c] == key);
            if (column == null) continue;
            pending.Remove(column);
            column.DisplayIndex = index++;
        }
    }

    private void RememberDailyBounds()
    {
        if (_dailyWindow is not { IsLoaded:true } w) return;
        var rect = w.WindowState == WindowState.Normal ? new Rect(w.Left,w.Top,w.ActualWidth,w.ActualHeight) : w.RestoreBounds;
        if (rect.IsEmpty || !double.IsFinite(rect.X + rect.Y + rect.Width + rect.Height)) return;
        Host.GlobalSettingsService.Current.GuideDailyBounds = [rect.X, rect.Y, rect.Width, rect.Height];
        _columnWidthsDirty = true;
    }

    internal void ShowDaily()
    {
        if (_dailyWindow is { } current)
        {
            if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
            current.Activate();
            return;
        }
        SelectProject(Main?.MapContextProject);
        var area = SystemParameters.WorkArea;
        var window = new Window
        {
            Title = "每日行程方案", Owner = Window.GetWindow(this) ?? Host.MainWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            MinWidth = 380, MinHeight = 180, Width = Math.Min(990, area.Width), Height = Math.Min(380, area.Height),
            Content = _dailyContent, DataContext = DataContext, ShowInTaskbar = false
        };
        if (Host.GlobalSettingsService.Current.GuideDailyBounds is [var x,var y,var width,var height] &&
            double.IsFinite(x+y+width+height) && width >= window.MinWidth && height >= window.MinHeight)
        {
            window.Width = Math.Min(width, SystemParameters.VirtualScreenWidth);
            window.Height = Math.Min(height, SystemParameters.VirtualScreenHeight);
            if (x >= SystemParameters.VirtualScreenLeft && y >= SystemParameters.VirtualScreenTop &&
                x+120 <= SystemParameters.VirtualScreenLeft+SystemParameters.VirtualScreenWidth &&
                y+50 <= SystemParameters.VirtualScreenTop+SystemParameters.VirtualScreenHeight)
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = x; window.Top = y;
            }
        }
        window.Closing += (_, e) =>
        {
            if (!_closeSuspended && !CommitEdits()) { e.Cancel = true; return; }
            RememberDailyBounds();
        };
        window.Closed += async (_, _) =>
        {
            window.Content = null;
            _dailyWindow = null;
            if (!IsLoaded) { _monitor.Stop(); _calculation?.Cancel(); }
            await FlushColumnWidthsAsync();
        };
        _dailyWindow = window;
        _monitor.Start();
        window.Show();
    }
}
