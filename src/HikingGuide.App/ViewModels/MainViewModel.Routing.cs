using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using HikingGuide.Application.Maps;
using HikingGuide.Application.Routing;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;

namespace HikingGuide.App.ViewModels;

public sealed record RoutePlanningPointRow(int Order, string Type, string Coordinate, string NextLegMode,
    string Distance, string Ascent, string Descent);

public sealed partial class MainViewModel
{
    private IRoutingProvider _routingProvider = new UnavailableProvider();
    private IRoutingProvider _golRoutingProvider = new UnavailableProvider("GOL 规划服务未就绪。");
    private RoutePlanService? _routePlan;
    private string? _plannedTrackColor;
    private bool _routePlanningBusy;
    private readonly CancellationTokenSource _routeLifetime = new();
    private CancellationTokenSource? _routeRequest;
    private Task? _routeAddition;
    private int _routeAdditionBaseCount;
    private bool _routeMapUndoBusy;
    private RelayCommand _startBRouterPlanCommand = null!;
    private RelayCommand _startGolPlanCommand = null!;
    private RelayCommand _startVisibleTracksPlanCommand = null!;
    public ICommand StartVisibleTracksPlanCommand => _startVisibleTracksPlanCommand;
    private RelayCommand _startManualPlanCommand = null!;
    private RelayCommand _startMixedPlanCommand = null!;
    private RelayCommand _nextBRouterLegCommand = null!;
    private RelayCommand _nextVisibleTracksLegCommand = null!;
    public ICommand NextVisibleTracksLegCommand => _nextVisibleTracksLegCommand;
    private RelayCommand _nextGolLegCommand = null!;
    private RelayCommand _nextManualLegCommand = null!;
    private RelayCommand _undoPlanningPointCommand = null!;
    private RelayCommand _redoPlanningPointCommand = null!;
    private RelayCommand _clearPlanningCommand = null!;
    private AsyncRelayCommand _completePlanningCommand = null!;
    private RelayCommand _cancelPlanningCommand = null!;
    private string _routePlanningStatus = "未开始规划";

    public ObservableCollection<RoutePlanningPointRow> RoutePlanningPoints { get; } = [];
    public bool IsRoutePlanningActive => _routePlan is not null;
    internal RoutePlan? RoutePlanForAutomation => _routePlan?.Plan;
    public string RoutePlanningStatus
    {
        get => _routePlanningStatus;
        private set => SetField(ref _routePlanningStatus, value);
    }
    public string CurrentRouteLegModeLabel => _routePlan?.Plan.CurrentLegMode switch
    {
        RouteLegMode.VisibleTracks => "下一段：轨迹路由",
        RouteLegMode.Manual => "下一段：手绘直线",
        RouteLegMode.Gol => "下一段：GOL 离线徒步",
        _ => "下一段：BRouter 徒步最短"
    };
    public string RoutePlanningModeLabel => _routePlan?.Plan.PlanningMode switch
    {
        RoutePlanningMode.BRouter => "BRouter规划模式",
        RoutePlanningMode.Gol => "GOL规划模式",
        RoutePlanningMode.VisibleTracks => "轨迹路由规划模式",
        RoutePlanningMode.Manual => "手绘规划",
        RoutePlanningMode.Mixed => "混合规划",
        _ => "未开始规划"
    };
    public bool IsMixedRoutePlanning => _routePlan?.Plan.PlanningMode == RoutePlanningMode.Mixed;
    public ICommand StartBRouterPlanCommand => _startBRouterPlanCommand;
    public ICommand StartGolPlanCommand => _startGolPlanCommand;
    public ICommand StartManualPlanCommand => _startManualPlanCommand;
    public ICommand StartMixedPlanCommand => _startMixedPlanCommand;
    public ICommand NextBRouterLegCommand => _nextBRouterLegCommand;
    public ICommand NextGolLegCommand => _nextGolLegCommand;
    public ICommand NextManualLegCommand => _nextManualLegCommand;
    public ICommand UndoPlanningPointCommand => _undoPlanningPointCommand;
    public ICommand RedoPlanningPointCommand => _redoPlanningPointCommand;
    public ICommand ClearPlanningCommand => _clearPlanningCommand;
    public ICommand CompletePlanningCommand => _completePlanningCommand;
    public ICommand CancelPlanningCommand => _cancelPlanningCommand;
    public event EventHandler? RoutePlanningStarted;
    public event EventHandler? OpenBRouterDataRequested;

    public void ConfigureRouting(IRoutingProvider provider, IRoutingProvider? golProvider = null)
    {
        _routingProvider = provider ?? throw new ArgumentNullException(nameof(provider));
        if (golProvider is not null) _golRoutingProvider = golProvider;
    }

    private void InitializeRoutingCommands()
    {
        _startBRouterPlanCommand = new RelayCommand(() => _ = StartRoutePlanAsync(RoutePlanningMode.BRouter),
            () => !IsBusy && CurrentProject is not null && !IsTrackEditActive);
        _startGolPlanCommand = new RelayCommand(() => _ = StartRoutePlanAsync(RoutePlanningMode.Gol),
            () => !IsBusy && CurrentProject is not null && !IsTrackEditActive);
        _startVisibleTracksPlanCommand = new RelayCommand(() => _ = StartRoutePlanAsync(RoutePlanningMode.VisibleTracks),
            () => !IsBusy && CurrentProject is not null && !IsTrackEditActive);
        _startManualPlanCommand = new RelayCommand(() => _ = StartRoutePlanAsync(RoutePlanningMode.Manual),
            () => !IsBusy && CurrentProject is not null && !IsTrackEditActive);
        _startMixedPlanCommand = new RelayCommand(() => _ = StartRoutePlanAsync(RoutePlanningMode.Mixed),
            () => !IsBusy && CurrentProject is not null && !IsTrackEditActive);
        _nextBRouterLegCommand = new RelayCommand(() => SwitchNextLeg(RouteLegMode.BRouter),
            () => IsMixedRoutePlanning && !_routePlanningBusy);
        _nextVisibleTracksLegCommand = new RelayCommand(() => SwitchNextLeg(RouteLegMode.VisibleTracks),
            () => IsMixedRoutePlanning && !_routePlanningBusy);
        _nextGolLegCommand = new RelayCommand(() => SwitchNextLeg(RouteLegMode.Gol),
            () => IsMixedRoutePlanning && !_routePlanningBusy);
        _nextManualLegCommand = new RelayCommand(() => SwitchNextLeg(RouteLegMode.Manual),
            () => IsMixedRoutePlanning && !_routePlanningBusy);
        _undoPlanningPointCommand = new RelayCommand(() => ChangeLastPoint(false),
            () => _routePlan?.Plan.ControlPoints.Count > (_continuationTrack is null ? 0 : 1) && !_routePlanningBusy);
        _redoPlanningPointCommand = new RelayCommand(() => ChangeLastPoint(true),
            () => _routePlan?.CanRedo == true && !_routePlanningBusy);
        _clearPlanningCommand = new RelayCommand(ClearRoutePlan,
            () => _routePlan?.Plan.ControlPoints.Count > 0 && !_routePlanningBusy);
        _completePlanningCommand = new AsyncRelayCommand(CompleteRoutePlanAsync,
            () => _routePlan?.Plan.Legs.Count > 0 && !_routePlanningBusy && !IsBusy);
        _cancelPlanningCommand = new RelayCommand(() => CancelRoutePlan(true),
            () => _routePlan is not null && !_routePlanningBusy);
    }

    private async Task StartRoutePlanAsync(RoutePlanningMode mode, Track? continuation = null)
    {
        if (CurrentProject is not { } project || IsTrackEditActive) return;
        if (_routePlan?.Plan.ControlPoints.Count > 0 && !ConfirmDiscardRoutePlan()) return;
        _routeRequest?.Cancel();
        _continuationTrack = continuation;
        _continuationRevision = continuation?.GeometryRevision ?? 0;
        _plannedTrackColor = continuation is null ? TrackDisplayColor.NextUnique(project.Tracks) : null;
        IRoutingProvider? tracks = mode is RoutePlanningMode.VisibleTracks or RoutePlanningMode.Mixed
            ? new VisibleTrackRouter(() => project.Tracks.Where(t => MapLayerVisibility.IsTrackVisible(project.Settings.Map,t.Id) || Map.IsRevealed(t.Id))
                .Concat(Map.VisibleLibraryTracks).ToArray(), segment => MapLayerVisibility.IsSplitSectionVisible(project.Settings.Map,segment.SplitSectionId ?? segment.Id)) : null;
        var service = new RoutePlanService(project.Id, mode, _routingProvider, golProvider: _golRoutingProvider, trackProvider: tracks);
        _routePlan = service;
        RoutePlanningStatus = mode == RoutePlanningMode.VisibleTracks ? "请在已显示的项目或轨迹管理轨迹附近依次点击途经点。" : "请在地图上点击第一个规划点。";
        RefreshRoutePlanningDisplay();
        await Map.BeginRoutePlanningAsync();
        if (!ReferenceEquals(_routePlan, service)) return;
        await UpdateRoutePreviewAsync(service.Plan);
        RoutePlanningStarted?.Invoke(this, EventArgs.Empty);
    }

    internal Task RefreshPlanningPointsAsync() =>
        _routePlan is null ? Task.CompletedTask : UpdateRoutePreviewAsync(_routePlan.Plan);

    private Task UpdateRoutePreviewAsync(RoutePlan plan) =>
        Map.SetRoutePreviewAsync(plan, _continuationTrack is { } original ? original.DisplayColor : _plannedTrackColor);

    private void OnRoutePlanningPointPicked(object? sender, HikingGuide.Application.Maps.MapEventMessage value)
    {
        if (_routePlan is null || CurrentProject?.Id != _routePlan.Plan.ProjectId ||
            value.ProjectId != _routePlan.Plan.ProjectId ||
            value.Latitude is not double latitude || value.Longitude is not double longitude ||
            _routePlanningBusy) return;
        _routeAdditionBaseCount=_routePlan.Plan.ControlPoints.Count;
        _routeAddition = AddRoutePointAsync(_routePlan, new GeoCoordinate(latitude, longitude));
    }

    private async Task UndoRoutePointFromMapAsync(Guid? projectId)
    {
        var service=_routePlan;
        if(service is null||projectId!=service.Plan.ProjectId||CurrentProject?.Id!=projectId||_routeMapUndoBusy)return;
        _routeMapUndoBusy=true;
        try{
            if(_routePlanningBusy&&_routeAddition is{} pending){
                var before=_routeAdditionBaseCount;_routeRequest?.Cancel();await pending;
                if(!ReferenceEquals(service,_routePlan)||CurrentProject?.Id!=projectId)return;
                if(service.Plan.ControlPoints.Count>before)ChangeLastPoint(false);
                else RoutePlanningStatus="已取消正在添加的规划点，之前的规划保持不变。";
            }else if(UndoPlanningPointCommand.CanExecute(null))UndoPlanningPointCommand.Execute(null);
        }finally{_routeMapUndoBusy=false;}
    }

    private async Task AddRoutePointAsync(RoutePlanService service, GeoCoordinate coordinate)
    {
        _routePlanningBusy = true;
        _routeRequest = CancellationTokenSource.CreateLinkedTokenSource(_routeLifetime.Token);
        RoutePlanningStatus = service.Plan.ControlPoints.Count == 0
            ? "正在设置起点……" : "正在后台计算新增分段……";
        RaiseRoutingCommandStates();
        try
        {
            var addedLeg = await service.AddPointAsync(coordinate, _routeRequest.Token);
            if (!ReferenceEquals(_routePlan, service) || CurrentProject?.Id != service.Plan.ProjectId) return;
            RoutePlanningStatus = $"已选择 {service.Plan.ControlPoints.Count} 个规划点、{service.Plan.Legs.Count} 段。";
            if (addedLeg?.Mode == RouteLegMode.VisibleTracks)
                RoutePlanningStatus += " " + addedLeg.BRouterRequestMetadata?.Profile;
            if (addedLeg is not null && service.Plan.Legs.Count > 1)
            {
                var previousLeg = service.Plan.Legs[^2];
                if (addedLeg.Mode != RouteLegMode.Manual && previousLeg.Mode == RouteLegMode.Manual)
                    RoutePlanningStatus += addedLeg.Mode == RouteLegMode.VisibleTracks ? " 已将手绘交接点吸附到可见轨迹。" : $" 已将手绘交接点吸附到{(addedLeg.Mode == RouteLegMode.Gol ? " GOL " : " BRouter ")}路网。";
                else if (previousLeg.Geometry[^1] != (addedLeg.AlignedStartCoordinate ?? addedLeg.Geometry[0]))
                    RoutePlanningStatus += " 两段路网的吸附点不同，轨迹将在交接处保留断点。";
            }
            RefreshRoutePlanningDisplay();
            await UpdateRoutePreviewAsync(service.Plan);
        }
        catch (OperationCanceledException)
        {
            RoutePlanningStatus = "路线计算已取消，原有规划保持不变。";
        }
        catch (Exception exception)
        {
            _log.Error(exception, "[RoutePlan] 新分段计算失败");
            RoutePlanningStatus = "新增分段失败，原有规划保持不变。";
            if (exception.Message.Contains("缺少BRouter路由数据", StringComparison.Ordinal))
            {
                if (MessageBox.Show($"{exception.Message}\n\n是否打开BRouter路由数据管理？",
                        "当前区域缺少路由数据", MessageBoxButton.YesNo,
                        MessageBoxImage.Information) == MessageBoxResult.Yes)
                    OpenBRouterDataRequested?.Invoke(this, EventArgs.Empty);
            }
            else _dialogs.ShowError("路线规划失败", exception.Message);
        }
        finally
        {
            _routeRequest?.Dispose();
            _routeRequest = null;
            _routePlanningBusy = false;
            RaiseRoutingCommandStates();
        }
    }

    private void SwitchNextLeg(RouteLegMode mode)
    {
        if (_routePlan?.Plan.PlanningMode != RoutePlanningMode.Mixed) return;
        _routePlan.SetNextLegMode(mode);
        RoutePlanningStatus = CurrentRouteLegModeLabel;
        RefreshRoutePlanningDisplay();
    }

    private void ChangeLastPoint(bool redo)
    {
        if (_routePlan is null) return;
        if (!redo && _continuationTrack is not null && _routePlan.Plan.ControlPoints.Count <= 1) return;
        if (redo ? !_routePlan.RedoLastPoint() : !_routePlan.UndoLastPoint()) return;
        RoutePlanningStatus = redo ? "已恢复原规划分段。" : "已撤销最后一个规划点。";
        RefreshRoutePlanningDisplay();
        _ = UpdateRoutePreviewAsync(_routePlan.Plan);
    }

    private void ClearRoutePlan()
    {
        if (_routePlan is null || !ConfirmDiscardRoutePlan()) return;
        _routePlan.Clear();
        if (_continuationTrack?.EndPoint is {} end) { _ = AddRoutePointAsync(_routePlan,end.Coordinate); return; }
        RoutePlanningStatus = "规划已清空，请点击地图重新选点。";
        RefreshRoutePlanningDisplay();
        _ = UpdateRoutePreviewAsync(_routePlan.Plan);
    }

    private async Task CompleteRoutePlanAsync()
    {
        if (_routePlanningBusy) return;
        _routePlanningBusy = true;
        RefreshRoutePlanningDisplay();
        try { await CompleteRoutePlanCoreAsync(); }
        catch (OperationCanceledException) when (_routeLifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _log.Error(exception, "[RoutePlan] 完成规划失败");
            _dialogs.ShowError("完成规划失败", exception.Message);
        }
        finally
        {
            _routePlanningBusy = false;
            RefreshRoutePlanningDisplay();
        }
    }
    private async Task CompleteRoutePlanCoreAsync()
    {
        if (_routePlan is not { } service || CurrentProject is not { } project || project.Id != service.Plan.ProjectId) return;
        if (_continuationTrack is {} original)
        {
            if (!CurrentProject.Tracks.Contains(original)||original.GeometryRevision!=_continuationRevision)
            { _dialogs.ShowWarning("无法追加规划", "原轨迹在规划期间已经变化，请取消本次规划后重新开始。"); return; }
            var extension=service.BuildTrack(original.Name??"继续规划路线",null);
            var elevationStatus = await FillPlannedGpsElevationAsync(extension);
            if (!ReferenceEquals(_routePlan, service) || !ReferenceEquals(CurrentProject, project) || original.GeometryRevision != _continuationRevision) return;
            var plan=await Task.Run(()=>_trackEdits.PrepareAppend(project,original,extension));
            var warning=string.Join("\n",plan.Warnings);
            if (!AutoConfirmTrackEditForAutomation && MessageBox.Show($"将新增 {extension.GetTotalLength()/1000:F2} km 到“{original.Name}”末尾。\n{warning}\n是否追加？",
                "完成继续规划",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            if(!ReferenceEquals(CurrentProject,project)||original.GeometryRevision!=_continuationRevision)return;
            _history.Execute("继续规划路线",plan.Apply,plan.Undo);
            _routePlan=null;_continuationTrack=null;
            await Map.EndRoutePlanningAsync();RefreshRoutePlanningDisplay();RefreshProjectView();
            RoutePlanningStatus="已追加到原轨迹，名称、颜色和已有标注保持不变，可撤销。" + elevationStatus;
            return;
        }
        var window = new RouteTrackInfoWindow(service.Plan.Name)
            { Owner = System.Windows.Application.Current.MainWindow };
        if (!AutoConfirmTrackEditForAutomation && window.ShowDialog() != true) return;
        try
        {
            var track = service.BuildTrack(window.TrackName, window.TrackDescription);
            var elevationStatus = await FillPlannedGpsElevationAsync(track);
            if (!ReferenceEquals(_routePlan, service) || !ReferenceEquals(CurrentProject, project)) return;
            if (_plannedTrackColor is null || project.Tracks.Any(existing =>
                    string.Equals(existing.DisplayColor, _plannedTrackColor, StringComparison.OrdinalIgnoreCase)))
                _plannedTrackColor = TrackDisplayColor.NextUnique(project.Tracks);
            track.DisplayColor = _plannedTrackColor;
            _history.Execute("完成路线规划", () => project.AddTrack(track, false),
                () => project.RemoveTrack(track.Id));
            _routePlan = null;
            _plannedTrackColor = null;
            await Map.EndRoutePlanningAsync();
            RefreshRoutePlanningDisplay();
            RefreshProjectView();
            RoutePlanningStatus = $"已生成普通轨迹：{track.Name}；未自动设为主攻略轨迹。" + elevationStatus;
        }
        catch (Exception exception)
        {
            _dialogs.ShowError("完成规划失败", exception.Message);
        }
    }

    private async Task<string> FillPlannedGpsElevationAsync(Track track)
    {
        if (System.Windows.Application.Current is not App app || app.DemProvider is not { } provider ||
            app.GlobalSettingsService.Current.Terrain3D?.TerrainDemDatabaseId is not { } databaseId ||
            !app.DemCatalog.Sources.Any(database => database.Id == databaseId))
            return " 未选择地形 DEM，GPS 高程留空。";

        RoutePlanningStatus = "正在读取 DEM 并写入 GPS 高程…";
        var token = _routeLifetime.Token;
        var sampled = await Task.Run(async () =>
        {
            var count = 0;
            foreach (var point in track.Segments.SelectMany(segment => segment.Points))
            {
                token.ThrowIfCancellationRequested();
                if (await provider.SampleAsync(databaseId, point.Coordinate, token) is { } elevation &&
                    double.IsFinite(elevation))
                {
                    point.SourceElevation = elevation;
                    point.SourceElevationFromDem = true;
                    count++;
                }
            }
            return count;
        }, token);
        var total = track.GetPointCount();
        return sampled == total ? $" 已写入 {sampled} 个 GPS 点的高程。"
            : $" 已写入 {sampled}/{total} 个 GPS 点的高程，其余留空。";
    }

    private bool ConfirmDiscardRoutePlan() => MessageBox.Show(
        "当前有未完成路线规划。放弃本次规划吗？", "未完成路线规划",
        MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private void CancelRoutePlan(bool confirm)
    {
        if (_routePlan is null) return;
        if (confirm && _routePlan.Plan.ControlPoints.Count > 0 && !ConfirmDiscardRoutePlan()) return;
        _routeRequest?.Cancel();
        _routePlan = null;
        _continuationTrack = null;
        _plannedTrackColor = null;
        RoutePlanningStatus = "已取消规划，项目轨迹未改变。";
        RefreshRoutePlanningDisplay();
        _ = Map.EndRoutePlanningAsync();
    }

    private void CheckRoutePlanProjectSwitch()
    {
        if (_routePlan is null || CurrentProject?.Id == _routePlan.Plan.ProjectId) return;
        if (_routePlan.Plan.ControlPoints.Count > 0 && !ConfirmDiscardRoutePlan())
        {
            var owner = _projects.OpenProjects.FirstOrDefault(item =>
                item.Project.Id == _routePlan.Plan.ProjectId);
            if (owner is not null)
            {
                _projects.Activate(owner.ContextId);
                return;
            }
        }
        CancelRoutePlan(false);
    }

    private void RefreshRoutePlanningDisplay()
    {
        RefreshRouteMetrics();
        RenderRoutePlanningPoints();
        OnPropertyChanged(nameof(IsRoutePlanningActive));
        OnPropertyChanged(nameof(IsMixedRoutePlanning));
        OnPropertyChanged(nameof(CurrentRouteLegModeLabel));
        OnPropertyChanged(nameof(RoutePlanningModeLabel));
        RaiseRoutingCommandStates();
    }

    private void RaiseRoutingCommandStates()
    {
        _continueRoute?.RaiseCanExecuteChanged();
        _startBRouterPlanCommand?.RaiseCanExecuteChanged();
        _startGolPlanCommand?.RaiseCanExecuteChanged();
        _startVisibleTracksPlanCommand?.RaiseCanExecuteChanged();
        _startManualPlanCommand?.RaiseCanExecuteChanged();
        _startMixedPlanCommand?.RaiseCanExecuteChanged();
        _nextBRouterLegCommand?.RaiseCanExecuteChanged();
        _nextVisibleTracksLegCommand?.RaiseCanExecuteChanged();
        _nextGolLegCommand?.RaiseCanExecuteChanged();
        _nextManualLegCommand?.RaiseCanExecuteChanged();
        _undoPlanningPointCommand?.RaiseCanExecuteChanged();
        _redoPlanningPointCommand?.RaiseCanExecuteChanged();
        _clearPlanningCommand?.RaiseCanExecuteChanged();
        _completePlanningCommand?.RaiseCanExecuteChanged();
        _cancelPlanningCommand?.RaiseCanExecuteChanged();
    }

    private sealed class UnavailableProvider(string message = "尚未准备BRouter本地引擎或路由数据。请先打开BRouter设置。") : IRoutingProvider
    {
        public Task<RoutingResult> RouteFootShortestAsync(GeoCoordinate start, GeoCoordinate end,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(message);
    }
}
