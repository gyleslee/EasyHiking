using System.Windows;
using System.Windows.Input;
using HikingGuide.Application.TrackEditing;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;

namespace HikingGuide.App.ViewModels;

public sealed partial class MainViewModel
{
    private RelayCommand<Track>? _splitParts, _searchMarkers;
    private RelayCommand? _removeMarkers;
    public ICommand SplitPartsCommand => _splitParts ??= new(SplitParts,
        t=>!IsBusy && !Map.TerrainCoordinateEditingBlocked && t!=null && CurrentProject?.Tracks.Contains(t)==true && MultipartTracks.CanSplit(t));
    public ICommand SearchMarkersCommand => _searchMarkers ??= new(SearchMarkers,
        t=>!IsBusy && t!=null && CurrentProject?.Tracks.Contains(t)==true && CanSearchExportTracks([t]));
    public ICommand RemoveMarkersCommand => _removeMarkers ??= new(()=>DeleteSelectedProjectItems(true),
        ()=>!IsBusy && _selectedProjectItems.OfType<MapMarkerBase>().Any());

    private static async Task AskSplitImport(TrackImportResult result,HikingProject project,CancellationToken token)
    {
        foreach(var t in result.Tracks.Where(MultipartTracks.CanSplit).ToArray())
        {
            var choice=MessageBox.Show(System.Windows.Application.Current.MainWindow,
                $"“{t.Name}”含 {t.Segments.Count(s=>s.Points.Count>0)} 个非空段。是否拆分导入？\n选择“否”作为一条轨迹导入，之后仍可拆分。",
                "多段轨迹导入",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No);
            if(choice==MessageBoxResult.Yes) await Task.Run(()=>MultipartTracks.SplitImport(result,t,project),token);
            else MultipartTracks.KeepTogether(t);
        }
    }

    private async void SplitParts(Track? t)
    {
        if(t==null || CurrentProject is not {} project || !SplitPartsCommand.CanExecute(t) || GuideEditsCommit?.Invoke()==false)return;
        var warning=project.MainGuideTrackId==t.Id?"\n删除主攻略轨迹将取消主攻略设置，原攻略节点会作为普通标注附在各段。":"";
        var answer=MessageBox.Show(System.Windows.Application.Current.MainWindow,
            $"将“{t.Name}”拆为 {t.Segments.Count(s=>s.Points.Count>0)} 条轨迹，标注按所属段复制。是否删除项目中的原轨迹及原标注？{warning}\n“否”保留原轨迹，“取消”放弃拆分。源文件不变。",
            "拆分多段轨迹",MessageBoxButton.YesNoCancel,MessageBoxImage.Question,MessageBoxResult.Yes);
        if(answer==MessageBoxResult.Cancel)return;
        if(IsEditingTrack(t)) await ExitTrackEditAsync();
        if(!ReferenceEquals(project,CurrentProject)||!SplitPartsCommand.CanExecute(t))return;
        await RunOperationAsync("正在拆分多段轨迹……",async token=>{
            var plan=await Task.Run(()=>MultipartTracks.Prepare(project,t,answer==MessageBoxResult.Yes),token);
            token.ThrowIfCancellationRequested();
            if(!ReferenceEquals(project,CurrentProject)||!project.Tracks.Contains(t))return;
            _history.Execute("拆分多段轨迹",plan.Apply,plan.Undo);
            Map.InvalidateTrack(t.Id);
            RefreshProjectView();
            var n=VisibleSelectableNodes().FirstOrDefault(n=>ReferenceEquals(n.Model,plan.First));
            if(n!=null)UpdateProjectItemSelection(n,ModifierKeys.None,focusOnMap:false);
            StatusText="已拆分多段轨迹，可一次撤销。";
        });
    }

    private async void SearchMarkers(Track? t)
    {
        if(t==null || CurrentProject is not {} project || !SearchMarkersCommand.CanExecute(t))return;
        var sources=GetTrackExportGolSources();
        if(sources.Length==0){_dialogs.ShowWarning("搜索沿途地物","请先在地图管理中挂载 GOL。");return;}
        if(!ChooseTrackPoiOptions(TrackFileFormat.Unknown,t.Name??"未命名轨迹",true,out var options)||options==null)return;
        await RunTrackOperationAsync("搜索沿途地物作为标注点",async (progress,token)=>{
            var poi=await ReadTrackExportPoiAsync(options,sources,[t],progress,token);
            token.ThrowIfCancellationRequested();
            if(poi==null||!ReferenceEquals(CurrentProject,project)||!project.Tracks.Contains(t))return;
            var seen=project.Waypoints.Where(p=>p.AssociatedTrackId==t.Id).Select(p=>(p.Name,p.Latitude,p.Longitude)).ToHashSet();
            var points=poi.Waypoints.Where(p=>seen.Add((p.Name,p.Latitude,p.Longitude))).ToArray();
            if(poi.Notes.Length>0)_dialogs.ShowWarning("地物查询提示",string.Join("\n",poi.Notes));
            if(points.Length==0){StatusText="没有找到新的沿途地物。";return;}
            if(MessageBox.Show(System.Windows.Application.Current.MainWindow,$"向“{t.Name}”添加 {points.Length} 个普通标注？已跳过同名同坐标标注。","搜索沿途地物作为标注点",MessageBoxButton.OKCancel)!=MessageBoxResult.OK)return;
            AddFoundMarkers(project,t,points);
        });
    }

    internal void AddFoundMarkers(HikingProject project,Track t,Waypoint[] points)
    {
            if(!ReferenceEquals(project,CurrentProject)||!project.Tracks.Contains(t)||points.Length==0)return;
            foreach(var p in points){p.AssociatedTrackId=t.Id;p.Id=Guid.NewGuid();}
            _history.Execute("添加沿途地物",()=>project.ExecuteAtomicUpdate(x=>{foreach(var p in points)x.Waypoints.Add(p);}),
                ()=>project.ExecuteAtomicUpdate(x=>{foreach(var p in points)x.Waypoints.Remove(p);}));
            RefreshProjectView();
            StatusText=$"已添加 {points.Length} 个标注，可一次撤销。";
    }

    internal void CopyPlace(string name,GeoCoordinate coordinate)
    {
        if(IsBusy || !Map.AllowTerrainCoordinateEdit())return;
        if(CurrentProject is not {} project || project.Tracks.Count==0){_dialogs.ShowWarning("复制为标注点","请先打开含轨迹的项目。");return;}
        var p=new Waypoint{Name=name,Latitude=coordinate.Latitude,Longitude=coordinate.Longitude};
        var editor=new MarkerEditorWindow(p,project,false){Owner=System.Windows.Application.Current.MainWindow,RequireTrack=true};
        if(editor.ShowDialog()!=true || editor.Result is not {TrackId:Guid id} choice || !ReferenceEquals(CurrentProject,project) || !project.Tracks.Any(t=>t.Id==id))return;
        SetMarkerFields(p,choice);
        p.AssociatedTrackId=id;
        _history.Execute("复制为标注点",()=>project.Waypoints.Add(p),()=>project.Waypoints.Remove(p));
        RefreshProjectView();
    }
}
