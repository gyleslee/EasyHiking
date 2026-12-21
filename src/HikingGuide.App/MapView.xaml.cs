using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using HikingGuide.Core.Models;
using HikingGuide.Application.Logging;
using HikingGuide.Application.Maps;
using HikingGuide.App.Services;
using HikingGuide.App.ViewModels;

namespace HikingGuide.App;

public partial class MapView : UserControl
{
    private readonly ILoggingService _log;
    private WebViewMapBridge? _bridge;
    internal WebViewMapBridge? BridgeForAutomation => _bridge;
    private long _trackMenuRequestVersion;
    internal ContextMenu? ActiveFavoriteMenu { get; private set; }
    internal ContextMenu? ActiveTrackMenuForAutomation { get; private set; }
    internal ContextMenu? ActiveMapMenuForAutomation {get;private set;}

    public MapView()
    {
        InitializeComponent();
        _log = ((App)System.Windows.Application.Current).LoggingService;
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await AttachAsync();
    private void OnOpenMapManager(object sender,RoutedEventArgs e)
    {if(Window.GetWindow(this) is MainWindow window)window.OpenMapManager();}

    private void OnOpenThemeManager(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.OpenMapManager(showThemes: true);
    }
    private async void OnToggleTerrain(object sender,RoutedEventArgs e)
    {try{if(DataContext is MapViewModel vm)await vm.ToggleTerrainAsync();}catch(Exception error){MessageBox.Show(Window.GetWindow(this),"无法切换3D地图："+error.Message,"3D地图");}}
    private async void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => await AttachAsync();

    private async Task AttachAsync()
    {
        if (!IsLoaded || DataContext is not MapViewModel viewModel || _bridge is not null) return;
        _bridge = new WebViewMapBridge(MapWebView, _log, Path.Combine(AppContext.BaseDirectory, "Map", "Web"));
        viewModel.RightClicked += OnRightClicked;
        await viewModel.AttachBridgeAsync(_bridge);
    }

    private void OnRightClicked(object? sender, MapEventMessage value)
    {
        ++_trackMenuRequestVersion;
        if (ActiveTrackMenuForAutomation is { } previousTrackMenu) previousTrackMenu.IsOpen = false;
        ActiveTrackMenuForAutomation = null;
        if (!value.Latitude.HasValue || !value.Longitude.HasValue) return;
        if (value.Type == "FavoriteRightClicked" && value.FavoriteId is Guid favoriteId && Window.GetWindow(this) is MainWindow favoritesWindow)
        {
            var favoritesMenu = new ContextMenu();
            ActiveFavoriteMenu = favoritesMenu;
            AddFavoriteAction(favoritesMenu, "编辑收藏点…", () => favoritesWindow.FavoritesContent.EditByIdAsync(favoriteId));
            AddFavoriteAction(favoritesMenu, "移动到收藏夹…", () => favoritesWindow.FavoritesContent.MoveIdsAsync([favoriteId]));
            AddFavoriteAction(favoritesMenu, "查看图片…", () => favoritesWindow.FavoritesContent.ViewImagesByIdAsync(favoriteId));
            AddFavoriteAction(favoritesMenu, "删除收藏点", () => favoritesWindow.FavoritesContent.DeleteIdsAsync([favoriteId]));
            AddWeather(favoritesMenu, value); OpenAtMapPosition(favoritesMenu, value); return;
        }
        if (value.Type == "MarkerRightClicked")
        {
            ShowMarkerMenu(value);
            return;
        }
        if (value.Type is "TrackContextMenuRequested" or "SplitSectionContextMenuRequested")
        {
            ShowTrackMenu(value);
            return;
        }
        var coordinate = CoordinateDisplay.Pair(value.Latitude.Value, value.Longitude.Value);
        var menu = new ContextMenu();
        AddFavoriteAt(menu, value);
        if (DataContext is MapViewModel viewModel)
        {
            var waypoint = new MenuItem { Header = "在此添加普通标注" };
            waypoint.Click += (_, _) => viewModel.RequestAddWaypoint(value.Latitude.Value, value.Longitude.Value);
            menu.Items.Add(waypoint);
            var guide = new MenuItem { Header = "在此添加攻略节点" };
            guide.Click += (_, _) => viewModel.RequestAddGuideNode(value.Latitude.Value, value.Longitude.Value);
            menu.Items.Add(guide);
            menu.Items.Add(new Separator());
        }
        var copy = new MenuItem { Header = "复制经纬度", ToolTip = coordinate };
        copy.Click += (_, _) => Clipboard.SetText(FormattableString.Invariant($"{value.Latitude.Value:F8}, {value.Longitude.Value:F8}"));
        menu.Items.Add(copy);
        AddWeather(menu, value);
        OpenAtMapPosition(menu, value);
    }

    private async void ShowTrackMenu(MapEventMessage value)
    {
        try { await ShowTrackMenuAsync(value, _trackMenuRequestVersion); }
        catch (Exception exception) { _log.Error(exception, "打开轨迹编辑菜单失败"); }
    }

    private async Task ShowTrackMenuAsync(MapEventMessage value, long requestVersion)
    {
        var main = Window.GetWindow(this)?.DataContext as MainViewModel;
        var project = main?.MapContextProject;
        var track = project?.Tracks.FirstOrDefault(item => item.Id == value.TrackId);
        if (main is null || project is null || track is null || project.Id != value.ProjectId) return;
        var prepared = await main.PrepareTrackMapContextAsync(value);
        if (requestVersion != _trackMenuRequestVersion || prepared is null || !ReferenceEquals(main.MapContextProject, project) ||
            DataContext is not MapViewModel map || !map.IsTrackMapContextCurrent(prepared)) return;
        value = prepared;
        if (ActiveTrackMenuForAutomation is { } previousMenu) previousMenu.IsOpen = false;
        var menu = new ContextMenu();
        ActiveTrackMenuForAutomation = menu;
        menu.Tag = value;
        AddFavoriteAt(menu, value);
        Add("在此添加普通标注", main.AddWaypointOnTrackCommand, value);
        Add("在此添加攻略节点", main.AddGuideOnTrackCommand, value);
        Add("继续规划路线", main.ContinueRoutePlanCommand, track);
        Add("隐藏轨迹", main.HideTrackContextCommand, value);
        menu.Items.Add(new Separator());
        Add("设置轨迹颜色", main.SetTrackColorCommand, track);
        if (Window.GetWindow(this) is MainWindow searchWindow)
        {
            var search = new MenuItem { Header = "搜索沿途地物" };
            search.Click += async (_, _) =>
            {
                if (ReferenceEquals(main.MapContextProject, project) && map.IsTrackMapContextCurrent(value))
                    await searchWindow.ShowTrackSearchAsync(track);
            };
            menu.Items.Add(search);
        }
        menu.Items.Add(new Separator());
        Add("删除轨迹", main.DeleteGeometryCommand);
        Add("复制轨迹", main.CopyTrackCommand, track);
        Add("反转轨迹", main.ReverseGeometryCommand);
        Add("合并轨迹", main.CreateMergedTrackCommand);
        Add("连接轨迹", main.CreateConnectedTrackCommand);
        menu.Items.Add(new Separator());
        Add("拆分多段轨迹",main.SplitPartsCommand,track);
        Add("搜索沿途地物作为标注点",main.SearchMarkersCommand,track);
        Add("添加轨迹点", main.AddTrackPointCommand);
        Add("删除轨迹点", main.DeleteTrackPointCommand);
        Add("拆分轨迹", main.SplitTrackSegmentCommand, value);
        Add("区间裁剪", main.CutJoinFromContextCommand, value);
        Add("删除此点前轨迹", main.TrimBeforeCommand, value);
        Add("删除此点后轨迹", main.TrimAfterCommand, value);
        if(new HikingGuide.Core.Services.TrackKilometerService().Assess(track).Eligible){menu.Items.Add(new Separator());menu.Items.Add(new MenuItem{Header="显示公里数标识",Command=new ScopedMapCommand(main.ShowKilometersCommand,()=>ReferenceEquals(main.MapContextProject,project)&&map.IsTrackMapContextCurrent(value)),CommandParameter=track});menu.Items.Add(new MenuItem{Header="隐藏公里数标识",Command=new ScopedMapCommand(main.HideKilometersCommand,()=>ReferenceEquals(main.MapContextProject,project)&&map.IsTrackMapContextCurrent(value)),CommandParameter=track});}
        AddWeather(menu, value);
        OpenAtMapPosition(menu, value);

        void Add(string header, ICommand command, object? parameter = null)
        {
            var item = new MenuItem
            {
            Header = header,
            ToolTip=map.TerrainCoordinateEditingBlocked&&header is not ("复制轨迹" or "设置轨迹颜色" or "隐藏轨迹" or "继续规划路线")?MapViewModel.TerrainEditingWarning:
                header=="在此添加攻略节点"&&project.MainGuideTrackId!=track.Id?"攻略节点仅属于主攻略轨迹，请先将该轨迹设为主攻略轨迹。":null,
            Command = new ScopedMapCommand(command, () => ReferenceEquals(main.MapContextProject, project) &&
                project.Tracks.Contains(track) && map.IsTrackMapContextCurrent(value)&&(!map.TerrainCoordinateEditingBlocked||header is "复制轨迹" or "设置轨迹颜色" or "进入轨迹编辑模式" or "退出轨迹编辑模式" or "隐藏轨迹" or "继续规划路线")),
            CommandParameter = parameter
            };
            ToolTipService.SetShowOnDisabled(item, true);
            menu.Items.Add(item);
        }
    }

    /// <summary>保留原命令可执行状态，同时阻止旧菜单对后来选中的其他轨迹执行。</summary>
    private sealed class ScopedMapCommand(ICommand command, Func<bool> isCurrent) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add => command.CanExecuteChanged += value;
            remove => command.CanExecuteChanged -= value;
        }
        public bool CanExecute(object? parameter) => isCurrent() && command.CanExecute(parameter);
        public void Execute(object? parameter)
        {
            if (CanExecute(parameter)) command.Execute(parameter);
        }
    }

    private void ShowMarkerMenu(MapEventMessage value)
    {
        var main = Window.GetWindow(this)?.DataContext as MainViewModel;
        var project = main?.MapContextProject;
        if (main is null || project is null || project.Id != value.ProjectId) return;
        MapMarkerBase? marker = value.GuideNodeId is Guid guideId
            ? project.GuideNodes.FirstOrDefault(node => node.Id == guideId)
            : value.WaypointId is Guid waypointId
                ? project.Waypoints.FirstOrDefault(point => point.Id == waypointId) : null;
        if (marker is null) return;
        if (CreateMarkerMenu(marker) is { } menu)
            OpenAtMapPosition(menu, value, true);
    }

    internal ContextMenu? CreateMarkerMenu(MapMarkerBase marker)
    {
        if (Window.GetWindow(this) is not MainWindow window || window.DataContext is not MainViewModel main ||
            main.MapContextProject is not { } project) return null;
        var center = marker switch
        {
            Waypoint w when project.Waypoints.Contains(w) => w.Coordinate,
            GuideNode g when project.GuideNodes.Contains(g) => g.SnappedCoordinate ?? g.OriginalCoordinate,
            _ => (HikingGuide.Core.Geometry.GeoCoordinate?)null
        };
        if (center is not { } position) return null;
        main.SelectMarkerFromMapContext(marker);
        var hasMain = project.MainGuideTrack is not null;
        var menu = new ContextMenu();
        Add("编辑标注或攻略节点",()=>main.BatchEditMarkersCommand.Execute(null),main.BatchEditMarkersCommand.CanExecute(null));
        Add("删除标注或攻略节点",()=>main.RemoveMarkersCommand.Execute(null),main.RemoveMarkersCommand.CanExecute(null));
        Add("选择吸附路段(重合/折返)", () => _ = main.SnapMapMarkerAsync(marker, marker is Waypoint, true), !main.IsBusy && (marker is Waypoint || hasMain));
        Add("吸附到攻略轨迹", () => _ = main.SnapMapMarkerAsync(marker, false), hasMain && !main.IsBusy);
        Add("吸附到最近轨迹", () => _ = main.SnapMapMarkerAsync(marker, true), marker is Waypoint && project.Tracks.Count > 0 && !main.IsBusy);
        Add("修改为攻略节点",()=>main.ConvertSelectedWaypointsCommand.Execute(null),main.ConvertSelectedWaypointsCommand.CanExecute(null));
        Add("修改为普通节点",()=>main.ConvertSelectedGuideNodesCommand.Execute(null),main.ConvertSelectedGuideNodesCommand.CanExecute(null));
        AddFavoriteAction(menu, "复制为收藏点", () => window.FavoritesContent.CopyMarkerAsync(project, marker));
        Add("探索周边地物",()=> _ = window.ShowNearbySearchAsync(position),true);
        AddWeatherLinks(menu, position.Latitude, position.Longitude);
        window.WeatherActions(menu,position);
        AddOptionalMapActions(menu,window,position);
        Arrange(menu,"编辑标注或攻略节点 删除标注或攻略节点 选择吸附路段(重合/折返) 吸附到攻略轨迹 吸附到最近轨迹 修改为攻略节点 修改为普通节点 复制为收藏点 探索周边地物 | 天气 windy天气 meteoblue天气 搜索附近轨迹");
        ApplyCompactStyle(menu);
        return menu;

        void Add(string title, Action action, bool enabled)
        {
            var item = new MenuItem { Header = title, IsEnabled = enabled };
            item.Click += (_, _) =>
            {
                if (!ReferenceEquals(main.MapContextProject, project) ||
                    marker is Waypoint point && !project.Waypoints.Contains(point) ||
                    marker is GuideNode node && !project.GuideNodes.Contains(node)) return;
                action();
            };
            menu.Items.Add(item);
        }
    }

    partial void AddOptionalMapActions(ContextMenu menu, MainWindow window, HikingGuide.Core.Geometry.GeoCoordinate center);

    private void OpenAtMapPosition(ContextMenu menu, MapEventMessage value, bool prepared = false)
    {
        if (!prepared && Window.GetWindow(this) is MainWindow window && value.Latitude is double latitude && value.Longitude is double longitude)
        {
            var center = new HikingGuide.Core.Geometry.GeoCoordinate(latitude, longitude);
            var explore = new MenuItem { Header = "探索周边地物" };
            explore.Click += async (_, _) => await window.ShowNearbySearchAsync(center);
            menu.Items.Insert(0, explore);
            AddOptionalMapActions(menu, window, center);
            window.WeatherActions(menu,center);
        }
        if (ReferenceEquals(menu,ActiveTrackMenuForAutomation))
        {
            var editing=(Window.GetWindow(this)?.DataContext as MainViewModel)?.IsTrackEditActive==true;
            Arrange(menu,(editing?"":"添加收藏点 ")+
                "在此添加普通标注 在此添加攻略节点 "+(editing?"":"探索周边地物 搜索沿途地物 ")+
                "隐藏轨迹 显示公里数标识 隐藏公里数标识 | "+(editing?"":"继续规划路线 | ")+
                "设置轨迹颜色 删除轨迹 复制轨迹 反转轨迹 连接轨迹 合并轨迹 拆分多段轨迹 | "+
                (editing?"拆分轨迹 区间裁剪 删除此点前轨迹 删除此点后轨迹 添加轨迹点 删除轨迹点 | ":"")+
                "搜索沿途地物作为标注点"+
                (editing?"":" | 天气 windy天气 meteoblue天气 搜索附近轨迹"));
        }
        else if(menu.Items.OfType<MenuItem>().Any(m=>m.Header is "复制经纬度"))
            Arrange(menu,"在此添加普通标注 在此添加攻略节点 添加收藏点 探索周边地物 | 天气 windy天气 meteoblue天气 | 复制经纬度 搜索附近轨迹");
        if (!prepared) ApplyCompactStyle(menu);
        ActiveMapMenuForAutomation=menu;
        menu.PlacementTarget = MapWebView;
        menu.Placement = PlacementMode.RelativePoint;
        menu.HorizontalOffset = value.ScreenX ?? 0;
        menu.VerticalOffset = value.ScreenY ?? 0;
        menu.IsOpen = true;
    }

    private void ApplyCompactStyle(ContextMenu menu)
    {
        if(Window.GetWindow(this)?.TryFindResource("CompactTrackAction") is Style compact)
            foreach(var action in menu.Items.OfType<MenuItem>().Where(m=>!m.IsCheckable && m.Icon==null))
            {
                action.Style=compact;
                if (action.Header is "天气")
                    foreach (var child in action.Items.OfType<MenuItem>()) child.Style=compact;
            }
    }

    private static void Arrange(ContextMenu menu,string layout)
    {
        var actions=menu.Items.OfType<MenuItem>().ToDictionary(m=>m.Header.ToString()!);
        menu.Items.Clear();
        bool separator=false;
        foreach(var key in layout.Split(' ',StringSplitOptions.RemoveEmptyEntries))
        {
            if(key=="|"){separator=true;continue;}
            if(!actions.TryGetValue(key,out var item))continue;
            if(separator && menu.Items.Count>0)menu.Items.Add(new Separator());
            separator=false;
            menu.Items.Add(item);
        }
    }

    private void AddFavoriteAt(ContextMenu menu, MapEventMessage value)
    {
        if (Window.GetWindow(this) is MainWindow window && value.Latitude is double latitude && value.Longitude is double longitude)
            AddFavoriteAction(menu, "添加收藏点", () => DataContext is MapViewModel vm&&!vm.AllowTerrainCoordinateEdit()?Task.CompletedTask:window.FavoritesContent.AddAsync(new(latitude, longitude)));
    }
    private void AddFavoriteAction(ContextMenu menu, string title, Func<Task> action)
    {
        var item = new MenuItem { Header = title };
        item.Click += async (_, _) => { try { await action(); } catch (Exception error) { MessageBox.Show(Window.GetWindow(this), error.Message, "收藏点操作失败", MessageBoxButton.OK, MessageBoxImage.Warning); } };
        menu.Items.Add(item);
    }

    private void AddWeather(ContextMenu menu, MapEventMessage value)
    {
        if (value.Latitude is not double latitude || value.Longitude is not double longitude) return;
        AddWeatherLinks(menu, latitude, longitude);
    }

    private void AddWeatherLinks(ContextMenu menu, double latitude, double longitude)
    {
        menu.Items.Add(new Separator());
        Add("windy天气", WeatherUrlService.Windy(latitude, longitude));
        Add("meteoblue天气", WeatherUrlService.Meteoblue(latitude, longitude));

        void Add(string title, string url)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) =>
            {
                try { DefaultBrowserUrlLauncher.OpenInDefaultBrowser(url); }
                catch (Exception error)
                {
                    _log.Error(error, $"打开天气网页失败：{title}");
                    MessageBox.Show("无法打开系统默认浏览器。", "天气查询", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            menu.Items.Add(item);
        }
    }
}
