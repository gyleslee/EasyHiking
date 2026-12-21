using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using HikingGuide.App.ViewModels;
using HikingGuide.Application.TrackEditing;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Web.WebView2.Wpf;
using Track = HikingGuide.Core.Models.Track;

namespace HikingGuide.App;
public partial class App
{
    private async Task<bool> RunUnifiedTrackEditSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks=new Dictionary<string,bool>();string? error=null;var folder=Path.GetDirectoryName(output)!;
        try
        {
            async Task Wait(Func<bool> condition,string message)
            { for(var i=0;i<160;i++){if(condition()&&!main.IsBusy)return;await Task.Delay(100);}throw new TimeoutException(message+"；"+main.StatusText); }
            await Wait(()=>main.Map.IsReady,"地图未就绪");
            var mapView=FavoritesPanel.Descendants<MapView>(window).First();
            using var bitmap=new SkiaSharp.SKBitmap(256,256);using(var canvas=new SkiaSharp.SKCanvas(bitmap))canvas.Clear(SkiaSharp.SKColors.Beige);
            using var image=SkiaSharp.SKImage.FromBitmap(bitmap);using var png=image.Encode(SkiaSharp.SKEncodedImageFormat.Png,90);var bytes=png.ToArray();
            mapView.BridgeForAutomation!.TileFetchForTest=(_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(bytes)});
            GlobalSettingsService.Current.MapSources=[new(){Name="编辑操作演示底图",UrlTemplate="https://edit.invalid/{z}/{x}/{y}.png"}];
            GlobalSettingsService.Current.MapLayerStack=new(){BaseSourceId=GlobalSettingsService.Current.MapSources[0].Id};
            GlobalSettingsService.Current.OfflineTerrain=GlobalSettingsService.Current.OfflineTerrain with{ContoursVisible=false,HillshadeVisible=false};
            GlobalSettingsService.Current.OsmRoads.Enabled=false;GlobalSettingsService.Current.Terrain3D=new(){Enabled=false};
            Track Make(string name,double lat)=>new(){Name=name,Segments=Enumerable.Range(0,3).Select(s=>new TrackSegment
            {SplitSectionId=Guid.NewGuid(),SplitSectionName=$"{name}（{s+1}）",Points=Enumerable.Range(0,6).Select(i=>new TrackPoint{Latitude=lat,Longitude=113+s*.007+i*.001,SourceElevation=100+i*5}).ToList()}).ToList()};
            var project=new HikingProject{Name="轨迹编辑操作示例"};var a=Make("山脊线路",23);var b=Make("备选线路",23.002);a.RecalculateDistances();b.RecalculateDistances();project.AddTrack(a,false);project.AddTrack(b,false);
            var marker=new Waypoint{Name="示例标注",AssociatedTrackId=a.Id,Latitude=23,Longitude=113.003};project.Waypoints.Add(marker);
            project.Settings.Map.Center=new(23.0005,113.0025);project.Settings.Map.Zoom=17;
            var second=new Waypoint{Name="第三段标注",Latitude=23,Longitude=113.017,AssociatedTrackId=a.Id};
            project.Waypoints.Add(second);
            foreach(bool remove in new[]{true,false})
            {
                var plan=MultipartTracks.Prepare(project,a,remove);
                plan.Apply();
                var parts=project.Tracks.Where(t=>t!=a&&t!=b).ToArray();
                checks["拆分、颜色及标注归属 "+remove]=parts.Length==3&&parts.All(t=>t.Segments.Count==1)&&parts.Select(t=>t.DisplayColor).Distinct().Count()==3&&
                    project.Tracks.Contains(a)!=remove&&project.Waypoints.Count==(remove?2:4)&&project.Waypoints.Any(p=>p.Name==second.Name&&p.AssociatedTrackId==parts[2].Id);
                plan.Undo();plan.Apply();plan.Undo();
                checks["撤销重做 "+remove]=project.Tracks.SequenceEqual(new[]{a,b})&&project.Waypoints.Count==2&&second.AssociatedTrackId==a.Id;
            }
            var imported=new HikingGuide.Application.TrackFiles.TrackImportResult();
            var orig=Make("测试",23);imported.Tracks.Add(orig);
            imported.Waypoints.Add(new Waypoint{Latitude=23,Longitude=113.017,AssociatedTrackId=orig.Id});
            MultipartTracks.SplitImport(imported,orig,project);
            checks["拆分导入"]=imported.Tracks.Count==3&&imported.Waypoints[0].AssociatedTrackId==imported.Tracks[2].Id;
            var batch=new BatchMarkerEditorWindow([marker,second],project){Owner=window};
            batch.Loaded+=async (_,_)=>{
                await T10ManualLayoutAsync(batch);
            batch.DescriptionBox.Text="批量修改";batch.TrackCombo.SelectedValue=b.Id;
            await CaptureT10ClientAsync(batch,Path.Combine(folder,"batch-markers.png"));
            checks["批量直接编辑"]=batch.NameBox.IsEnabled&&batch.DescriptionBox.IsEnabled&&batch.TrackCombo.IsEnabled&&batch.TypeCombo.IsEnabled;
                batch.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            checks["批量提交只改描述和归属"]=batch.ShowDialog()==true && batch.Result is {ApplyName:false,ApplyType:false,ApplyDescription:true,ApplyTrack:true} patch && patch.TrackId==b.Id;
            var batchPlan=new HikingGuide.Application.Guides.BatchMarkerEdit().Prepare(project,[marker,second],batch.Result!);
            batchPlan.Apply();
            checks["两点改归属保留原名"]=marker.Name=="示例标注"&&second.Name=="第三段标注"&&second.AssociatedTrackId==b.Id&&marker.AssociatedTrackId==b.Id;
            batchPlan.Undo();
            project.Waypoints.Remove(second);
            MultipartTracks.KeepTogether(a);
            MultipartTracks.KeepTogether(b);
            if(Environment.GetEnvironmentVariable("HIKINGGUIDE_MENU_TEST")=="1")
            {
                var fixture=Path.Combine(folder,"original-points.");
                await File.WriteAllTextAsync(fixture+"gpx","<gpx version=\"1.1\" creator=\"test\" xmlns=\"http://www.topografix.com/GPX/1/1\"><trk><trkseg><trkpt lat=\"23\" lon=\"113\"/><trkpt lat=\"23\" lon=\"113.001\"/><trkpt lat=\"23\" lon=\"113.002\"/></trkseg></trk></gpx>");
                await File.WriteAllTextAsync(fixture+"kml","<kml xmlns=\"http://www.opengis.net/kml/2.2\"><Document><Placemark><LineString><coordinates>113,23 113.001,23 113.002,23</coordinates></LineString></Placemark><Placemark><name>起点</name><Point><coordinates>113,23</coordinates></Point></Placemark><Placemark><name>途中</name><Point><coordinates>113.001,23</coordinates></Point></Placemark><Placemark><name>终点</name><Point><coordinates>113.002,23</coordinates></Point></Placemark></Document></kml>");
                using(var stream=File.Create(fixture+"kmz"))
                using(var zip=new System.IO.Compression.ZipArchive(stream,System.IO.Compression.ZipArchiveMode.Create))
                using(var entry=zip.CreateEntry("doc.kml").Open())
                    await entry.WriteAsync(await File.ReadAllBytesAsync(fixture+"kml"));
                foreach(var ext in new[]{"gpx","kml","kmz"})
                {
                    var samplePath=Path.Combine(folder,"original-points."+ext);
                    var doc=new HikingProject{Name="原始标注"};
                    var parsed=await new HikingGuide.Application.Guides.ProjectImportBatch(main.LocalTrackFiles).ReadAsync([samplePath],doc,deferSplit:true);
                    var import=new HikingGuide.Application.Guides.ProjectImportService();
                    var selection=HikingGuide.Application.Guides.ProjectImportSession.Create(parsed,samplePath,doc);
                    import.Apply(import.Prepare(selection,doc),doc,true);
                    var store=new ProjectFileService();
                    await store.SaveAsync(doc,samplePath+".hikeproj",false);
                    var loaded=await store.LoadAsync(samplePath+".hikeproj");
                    var fixtureTrack=loaded.Tracks.Single();
                    var symbols=JsonSerializer.SerializeToElement(HikingGuide.Application.Maps.TrackEndpointGeoJsonBuilder.Build(loaded,new HashSet<Guid>{fixtureTrack.Id}));
                    checks[ext+"导入重开仅原始标注"]=fixtureTrack.GetPointCount()==3 && loaded.GuideNodes.Count==0 &&
                        loaded.Waypoints.Select(w=>w.Name).SequenceEqual(ext=="gpx"?Array.Empty<string>():new[]{"起点","途中","终点"}) &&
                        symbols.GetProperty("features").GetArrayLength()==0;
                }
            }
            if(Environment.GetEnvironmentVariable("HIKINGGUIDE_MULTIPART_SAMPLE") is {Length:>0} sample)
            {
                var data=await new HikingGuide.Application.Guides.ProjectImportBatch(main.LocalTrackFiles).ReadAsync([sample],project,deferSplit:true);
                var source=data.Tracks.Single();
                MultipartTracks.KeepTogether(source);
                var count=source.GetPointCount();
                var media=data.MediaAttachments.Count;
                var stats=$"{source.Segments.Count}段 {count}点 {data.Waypoints.Count}标注 {media}图片";
                var scratch=new HikingProject{Name="多段导入验证"};
                scratch.AddTrack(source);
                foreach(var p in data.Waypoints)scratch.Waypoints.Add(p);
                foreach(var blob in data.MediaBlobs)scratch.MediaBlobs.Add(blob);
                foreach(var link in data.MediaAttachments)scratch.MediaAttachments.Add(link);
                foreach(var link in data.ExternalMediaReferences)scratch.ExternalMediaReferences.Add(link);
                var split=MultipartTracks.Prepare(scratch,source,true);
                split.Apply();
                checks["真实文件拆分 "+stats]=scratch.Tracks.Count==source.Segments.Count&&scratch.Tracks.Sum(t=>t.GetPointCount())==count
                    &&scratch.Waypoints.Count==data.Waypoints.Count&&scratch.Waypoints.All(p=>scratch.Tracks.Any(t=>t.Id==p.AssociatedTrackId))
                    &&scratch.MediaAttachments.Count==media&&scratch.MediaAttachments.All(m=>scratch.Waypoints.Any(p=>p.Id==m.OwnerId));
                split.Undo();
                MultipartTracks.SplitImport(data,source,project);
                checks["真实文件拆分导入"]=data.Tracks.Count==source.Segments.Count&&data.Tracks.Sum(t=>t.GetPointCount())==count&&data.Waypoints.All(p=>data.Tracks.Any(t=>t.Id==p.AssociatedTrackId));
            }
            if(Environment.GetEnvironmentVariable("HIKINGGUIDE_MENU_TEST")=="1")
                project.Waypoints.Add(new Waypoint{Name="另一标注",AssociatedTrackId=b.Id,Latitude=23,Longitude=113.004});
            var path=Path.Combine(folder,"编辑操作示例.hikeproj");await new ProjectFileService().SaveAsync(project,path,false);await main.OpenForAutomationAsync(path);
            project=main.MapContextProject!;a=project.Tracks[0];b=project.Tracks[1];marker=project.Waypoints.First();
            checks["整条导入保存重开"]=project.Tracks.Count==2&&a.Segments.Count==3;
            await main.WaitForMapRefreshForAutomationAsync();await main.Map.ApplyGlobalMapLayersAsync(true);await main.Map.UpdateFavoritesAsync([],false);await Task.Delay(500);
            main.AutoConfirmTrackEditForAutomation=true;
            var web=FavoritesPanel.Descendants<WebView2>(window).First(w=>w.Source?.Host=="hikingguide.local");
            async Task<JsonElement> Script(string code)=>JsonSerializer.Deserialize<JsonElement>(await web.CoreWebView2.ExecuteScriptAsync(code));
            Task Input(string type,double x,double y,int mods=0,string button="left",int buttons=0)=>web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",JsonSerializer.Serialize(new{type,x,y,button,buttons,modifiers=mods,clickCount=type=="mouseMoved"?0:1}));
            async Task Click(TrackPoint point,bool ctrl=false,bool right=false)
            {
                var loc=await Script(FormattableString.Invariant($"window.hikingGuide3DTest.surface({point.Longitude:R},{point.Latitude:R})"));
                var x=loc.GetProperty("x").GetDouble();var y=loc.GetProperty("y").GetDouble();
                await Input("mouseMoved",x,y,ctrl?2:0,button:"none");await Input("mousePressed",x,y,ctrl?2:0,right?"right":"left",right?2:1);await Input("mouseReleased",x,y,ctrl?2:0,right?"right":"left");await Task.Delay(350);
            }
            NavigationNode Node(object model)=>T10ManualNodes(main.NavigationNodes).Single(n=>ReferenceEquals(n.Model,model)||model is SplitSection s&&n.Model is SplitSection candidate&&candidate.Id==s.Id);
            async Task Select(object model,bool ctrl=false)
            {main.UpdateProjectItemSelection(Node(model),ctrl?ModifierKeys.Control:ModifierKeys.None,focusOnMap:false);await window.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ContextIdle);await main.WaitForTrackEditTargetForAutomationAsync();}
            async Task Undo(){main.UndoCommand.Execute(null);await main.WaitForMapRefreshForAutomationAsync();await Task.Delay(300);}
            var editMenu=FavoritesPanel.Descendants<Menu>(window).Single().Items.OfType<MenuItem>().Single(m=>m.Header?.ToString()=="轨迹编辑");
            var headers=editMenu.Items.OfType<MenuItem>().Select(m=>m.Header?.ToString()).ToArray();
            checks["菜单栏统一编辑入口"]=new[]{"拆分轨迹","删除轨迹","反转轨迹","区间裁剪","删除此点前轨迹","删除此点后轨迹"}.All(headers.Contains)&&!headers.Any(h=>h is "删除轨迹段" or "反转轨迹段" or "反转整条轨迹");
            if(Environment.GetEnvironmentVariable("HIKINGGUIDE_MENU_TEST")=="1")
            {
                var events=new List<string>();
                main.Map.SelectionRequested+=(_,s)=>events.Add($"{s.Kind}/{s.CtrlKey}/{main.SelectedProjectItemCount}");
                await Task.Delay(700);
                await Click(a.Segments[0].Points[3]);await Click(a.Segments[0].Points[4],true);
                File.WriteAllLines(Path.Combine(folder,"selection.txt"),events);
                checks["地图Ctrl多选标注"]=main.SelectedProjectItemCount==2 && main.RemoveMarkersCommand.CanExecute(null);
                await Click(a.Segments[0].Points[4],false,true);
                var markers=mapView.ActiveMapMenuForAutomation!;
                checks["右击保留多选"]=markers.IsOpen && main.SelectedProjectItemCount==2;
                var actions=markers.Items.OfType<MenuItem>().ToArray();
                checks["标注菜单顺序"]=actions.Select(m=>m.Header?.ToString()).SequenceEqual("编辑标注或攻略节点 删除标注或攻略节点 选择吸附路段(重合/折返) 吸附到攻略轨迹 吸附到最近轨迹 修改为攻略节点 修改为普通节点 复制为收藏点 探索周边地物 天气 windy天气 meteoblue天气 搜索附近轨迹".Split(' '));
                await CaptureT10ElementAsync(markers,Brushes.White,Path.Combine(folder,"markers.png"));
                actions[9].IsSubmenuOpen=true; await Task.Delay(250);
                checks["天气子菜单"]=actions[9].IsSubmenuOpen && ((MenuItem)actions[9].Items[0]).IsVisible;
                var weatherChild=(MenuItem)actions[9].Items[0];
                checks["天气子菜单黑字"]=actions[9].Items.OfType<MenuItem>().All(m=>m.Foreground is SolidColorBrush brush && brush.Color==Colors.Black);
                await CaptureT10ElementAsync((FrameworkElement)PresentationSource.FromVisual(weatherChild)!.RootVisual,Brushes.White,Path.Combine(folder,"weather-submenu.png"));
                markers.IsOpen=false;await Task.Delay(200);
                await Click(a.Segments[0].Points[4],true);
                checks["地图Ctrl取消标注"]=main.SelectedProjectItemCount==1;
                await Click(a.Segments[0].Points[4],true);
                if(main.SelectedProjectItemCount!=2)throw new InvalidOperationException("地图未选中两条标注");
                await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent","{\"type\":\"keyDown\",\"key\":\"Delete\",\"code\":\"Delete\",\"windowsVirtualKeyCode\":46}");
                await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent","{\"type\":\"keyUp\",\"key\":\"Delete\",\"code\":\"Delete\",\"windowsVirtualKeyCode\":46}");
                await Wait(()=>project.Waypoints.Count==0,"地图批量删除未完成");await Undo();
                checks["地图标注Delete与撤销"]=project.Waypoints.Count==2&&project.Tracks.Count==2;
                await Select(project.Waypoints[0]);await Select(project.Waypoints[1],true);
                checks["树标注批量删除"]=main.DeleteSelectionFromKeyboard(true)&&project.Waypoints.Count==0;
                await Undo();
                await Input("mousePressed",140,100,0,"right",2);await Input("mouseReleased",140,100,0,"right");
                await Wait(()=>mapView.ActiveMapMenuForAutomation?.IsOpen==true,"空白地图菜单未打开");
                var empty=mapView.ActiveMapMenuForAutomation!;
                checks["空白地图菜单"]=empty.Items.OfType<MenuItem>().Select(m=>m.Header?.ToString()).Take(8).SequenceEqual(
                    new[]{"在此添加普通标注","在此添加攻略节点","添加收藏点","探索周边地物","天气","windy天气","meteoblue天气","复制经纬度"});
                await CaptureT10ElementAsync(empty,Brushes.White,Path.Combine(folder,"empty.png"));empty.IsOpen=false;
                await Select(a);
                var gPanel=new TrackPoiExportPanel();gPanel.DirectSearch();
                if(Environment.GetEnvironmentVariable("HIKINGGUIDE_TEST_GOL")=="1" && gPanel.TryRead(true,out var opt))
                {
                    var found=await main.ReadTrackExportPoiAsync(opt! with {Radius=1500,IncludeUnnamed=true},main.GetTrackExportGolSources(),[a],new Progress<HikingGuide.Application.TrackFiles.TrackOperationProgress>(),default);
                    checks[$"GOL沿途地物 {found?.Waypoints.Length}"]=found?.Waypoints.Length>0;
                    if(found is {Waypoints.Length:>0})
                    {
                        main.AddFoundMarkers(project,a,found.Waypoints);
                        checks["GOL标注归属"]=found.Waypoints.All(p=>project.Waypoints.Contains(p)&&p.AssociatedTrackId==a.Id);
                        await Undo();
                        checks["GOL一次撤销"]=project.Waypoints.Count==2;
                    }
                }
            }
            await Select(a);await Select(b,true);var aStart=a.Segments[0].Points[0].Id;var bStart=b.Segments[0].Points[0].Id;
            main.ReverseGeometryCommand.Execute(null);await Wait(()=>a.GeometryRevision==1&&b.GeometryRevision==1,"批量反转失败");
            checks["整轨批量反转及一次撤销"]=a.Segments[^1].Points[^1].Id==aStart&&b.Segments[^1].Points[^1].Id==bStart;
            await Undo();checks["批量反转撤销恢复两条轨迹"]=a.Segments[0].Points[0].Id==aStart&&b.Segments[0].Points[0].Id==bStart;
            await Select(a);
            await Click(a.Segments[0].Points[2],right:true);
            await Wait(()=>mapView.ActiveTrackMenuForAutomation?.IsOpen==true,"普通菜单未打开");
            var normal=mapView.ActiveTrackMenuForAutomation!;
            var labels=normal.Items.OfType<MenuItem>().Select(m=>m.Header?.ToString()).ToArray();
            checks["普通轨迹菜单"]=labels.SequenceEqual("添加收藏点 在此添加普通标注 在此添加攻略节点 探索周边地物 搜索沿途地物 隐藏轨迹 显示公里数标识 隐藏公里数标识 继续规划路线 设置轨迹颜色 删除轨迹 复制轨迹 反转轨迹 连接轨迹 合并轨迹 拆分多段轨迹 搜索沿途地物作为标注点 天气 windy天气 meteoblue天气 搜索附近轨迹".Split(' '));
            await CaptureT10ElementAsync(normal,Brushes.White,Path.Combine(folder,"map-normal.png"));normal.IsOpen=false;
            await Select(a);main.EnterTrackEditCommand.Execute(null);await Wait(()=>main.IsTrackEditActive,"编辑模式未进入");await Task.Delay(500);
            await Click(a.Segments[0].Points[1]);await Wait(()=>main.SelectedTrackEditPointId==a.Segments[0].Points[1].Id,"GPS点未选中");
            await Click(a.Segments[0].Points[2],true);
            var selected=T10ManualField<Dictionary<Guid,TrackEditHandle>>(main,"_selectedEditPoints");await Wait(()=>selected.Count==2,"Ctrl圆点多选失败");checks["真实鼠标Ctrl多选GPS点"]=selected.Count==2;
            await Click(a.Segments[0].Points[2],true);await Wait(()=>selected.Count==1,"Ctrl取消选点失败");
            checks["Ctrl取消圆点后主选仍属于已选点"]=main.SelectedTrackEditPointId==a.Segments[0].Points[1].Id;
            await Click(a.Segments[0].Points[2],true);await Wait(()=>selected.Count==2,"重新加选GPS点失败");
            var camera=(await Script("window.hikingGuideT10Test.inspect().camera")).GetRawText();
            await CaptureT10ClientAsync(window,Path.Combine(folder,"gps-point-multiselect.png"));
            await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent","{\"type\":\"keyDown\",\"key\":\"Delete\",\"code\":\"Delete\",\"windowsVirtualKeyCode\":46}");
            await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent","{\"type\":\"keyUp\",\"key\":\"Delete\",\"code\":\"Delete\",\"windowsVirtualKeyCode\":46}");
            await Wait(()=>a.Segments[0].Points.Count==4,"Delete批量删除GPS点失败");
            checks["地图Delete删除选中GPS点并保持视野"]=camera==(await Script("window.hikingGuideT10Test.inspect().camera")).GetRawText();await Undo();
            if(Environment.GetEnvironmentVariable("HIKINGGUIDE_MENU_TEST")!="1")
            {
                await Select(a.GetSplitSections()[0]);main.CutJoinRangeCommand.Execute(null);await Click(a.Segments[0].Points[1]);await Click(a.Segments[0].Points[4]);
                await Wait(()=>a.Segments[0].Points.Count==4,"两点区间裁剪未执行");checks["实际两点裁剪直连并保留其他分段"]=a.Segments.Count==3&&a.Segments[1].Points.Count==6;await Undo();
                await Click(a.Segments[0].Points[2]);await Wait(()=>main.SelectedTrackEditPointId==a.Segments[0].Points[2].Id,"裁剪基准GPS点未选中");
                main.TrimBeforeCommand.Execute(null);await Wait(()=>a.Segments[0].Points.Count==4,"删除此点前失败");checks["删除此点前仅处理当前分段"]=a.Segments.Count==3&&a.Segments[1].Points.Count==6;await Undo();
                await Click(a.Segments[0].Points[2]);await Wait(()=>main.SelectedTrackEditPointId==a.Segments[0].Points[2].Id,"后裁剪基准未选中");
                main.TrimAfterCommand.Execute(null);await Wait(()=>a.Segments[0].Points.Count==3,"删除此点后失败");checks["删除此点后仅处理当前分段"]=a.Segments.Count==3&&a.Segments[1].Points.Count==6;await Undo();
                await Select(a.GetSplitSections()[1]);await Select(b.GetSplitSections()[1],true);main.DeleteGeometryCommand.Execute(null);await Wait(()=>a.Segments.Count==2&&b.Segments.Count==2,"跨轨迹分段批量删除失败");checks["不同轨迹分段可批量删除"]=true;await Undo();
                await Select(a);main.DeleteRelatedMarkersForAutomation=false;main.DeleteGeometryCommand.Execute(null);await Wait(()=>!project.Tracks.Contains(a),"整轨删除失败");checks["保留标注选择不删除标注"]=project.Waypoints.Contains(marker)&&marker.AssociatedTrackId is null;await Undo();
                await Select(a);main.DeleteRelatedMarkersForAutomation=true;main.DeleteGeometryCommand.Execute(null);await Wait(()=>!project.Tracks.Contains(a),"同时删除标注失败");checks["删除相关标注选择生效"]=!project.Waypoints.Contains(marker);await Undo();checks["一次撤销恢复轨迹标注和归属"]=project.Tracks.Contains(a)&&project.Waypoints.Contains(marker)&&marker.AssociatedTrackId==a.Id;main.DeleteRelatedMarkersForAutomation=false;
            }
            await Select(a);
            editMenu.IsSubmenuOpen=true;await T10ManualLayoutAsync(window);
            checks["主菜单复制目标"]=editMenu.Items.OfType<MenuItem>().Any(m=>m.Header?.ToString()=="复制轨迹" && m.Command==main.CopyTrackCommand && ReferenceEquals(m.CommandParameter,a) && m.IsEnabled);
            await CaptureT10ClientAsync(window,Path.Combine(folder,"main-menu.png"));editMenu.IsSubmenuOpen=false;
            await Select(a);await Click(a.Segments[0].Points[2],right:true);await Wait(()=>mapView.ActiveTrackMenuForAutomation?.IsOpen==true,"地图菜单未打开");
            var menu=mapView.ActiveTrackMenuForAutomation!;var mapHeaders=menu.Items.OfType<MenuItem>().Select(m=>m.Header?.ToString()).ToArray();
            checks["多段拆分入口可用"]=menu.Items.OfType<MenuItem>().Any(m=>m.Header is "拆分多段轨迹" && m.IsEnabled);
            checks["地图复制目标"]=menu.Items.OfType<MenuItem>().Any(m=>m.Header?.ToString()=="复制轨迹" && ReferenceEquals(m.CommandParameter,a) && m.IsEnabled);
            checks["地图右键统一编辑菜单"]=new[]{"拆分轨迹","删除轨迹","反转轨迹","区间裁剪","删除此点前轨迹","删除此点后轨迹"}.All(mapHeaders.Contains)&&!mapHeaders.Any(h=>h is "删除轨迹段" or "反转轨迹段" or "反转整条轨迹");
            await CaptureT10ElementAsync(menu,Brushes.White,Path.Combine(folder,"map-edit-context.png"));menu.IsOpen=false;
            Node(a).IsExpanded=true;main.NavigationNodes[0].IsExpanded=true;await T10ManualLayoutAsync(window);
            var text=FavoritesPanel.Descendants<TextBlock>(window.ProjectTree).First(t=>t.DataContext is NavigationNode n&&ReferenceEquals(n.Model,a)&&t.ContextMenu is not null);
            var treeMenu=text.ContextMenu!;treeMenu.PlacementTarget=text;treeMenu.Placement=PlacementMode.Right;treeMenu.IsOpen=true;await T10ManualLayoutAsync(window);
            var treeHeaders=treeMenu.Items.OfType<MenuItem>().Select(m=>m.Header?.ToString()).ToArray();
            checks["轨迹编辑分组"]=headers.Length==19 && headers[6]=="拆分多段轨迹" && headers[13]=="编辑标注或攻略节点" &&
                !treeHeaders.Contains("设为当前工作轨迹") && treeHeaders.Contains("搜索沿途地物作为标注点") && mapHeaders.SequenceEqual("在此添加普通标注 在此添加攻略节点 隐藏轨迹 显示公里数标识 隐藏公里数标识".Split(' ').Concat(headers.Take(13)).Append("搜索沿途地物作为标注点"));
            checks["项目复制命令目标"]=treeMenu.Items.OfType<MenuItem>().Any(m=>m.Header?.ToString()=="复制轨迹" &&
                m.Command==main.CopyTrackCommand && ReferenceEquals(m.CommandParameter,a) && m.IsEnabled);
            await CaptureT10ElementAsync(treeMenu,Brushes.White,Path.Combine(folder,"24-context-track.png"));treeMenu.IsOpen=false;
            if(Environment.GetEnvironmentVariable("HIKINGGUIDE_CONTEXT_ACTION_TEST")=="1")await VerifyTrackContextActionsAsync(window,main,folder,checks);
            if(Environment.GetEnvironmentVariable("HIKINGGUIDE_MENU_TEST")=="1")
            {
                var cameraBefore=await Script("window.hikingGuideT10Test.inspect().camera");
                await main.Map.LocatePlaceAsync(new(23.001,113.005),null,"测试地物");
                await Task.Delay(650);
                var cameraAfter=await Script("window.hikingGuideT10Test.inspect().camera");
                File.WriteAllText(Path.Combine(folder,"camera.txt"),cameraBefore.GetRawText()+"\n"+cameraAfter.GetRawText());
                var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(150)};
                timer.Tick+=(_,_)=>{
                    if(Current.Windows.OfType<MarkerEditorWindow>().FirstOrDefault() is not {} editor)return;
                    timer.Stop();
                    checks["复制地物预填名称且需所属轨迹"]=editor.NameBox.Text=="测试地物"&&editor.RequireTrack;
                    editor.TrackCombo.SelectedValue=b.Id;
                    FavoritesPanel.Descendants<Button>(editor).Single(button=>button.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                };
                timer.Start();main.CopyPlace("测试地物",new(23.001,113.005));timer.Stop();
                checks["复制地物归属"]=project.Waypoints.Any(p=>p.Name=="测试地物"&&p.AssociatedTrackId==b.Id);
            }
            if(Environment.GetEnvironmentVariable("HIKINGGUIDE_MENU_TEST")=="1")
            {
                foreach(var n in T10ManualNodes(main.NavigationNodes).ToArray()) n.IsExpanded=true;
                await T10ManualLayoutAsync(window);
                async Task<bool> Move(NavigationNode from,NavigationNode to,Key key)
                {
                    from.IsSelected=true;
                    await T10ManualLayoutAsync(window);
                    window.ProjectTree.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window),Environment.TickCount,key){RoutedEvent=Keyboard.PreviewKeyDownEvent});
                    await T10ManualLayoutAsync(window);
                    return window.ProjectTree.SelectedItem is NavigationNode target && ReferenceEquals(target.Model,to.Model);
                }
                await Select(a);
                checks["向下切换轨迹"]=await Move(Node(a),Node(b),Key.Down);
                await Task.Delay(350);
                var downIds=await Script("window.hikingGuideT10Test.inspect().selectedTrackIds");
                checks["向下高亮目标"]=downIds.GetArrayLength()==1 && downIds[0].GetGuid()==b.Id;
                checks["上下键跨过标注切换轨迹"]=await Move(Node(a),Node(b),Key.Down)&&await Move(Node(b),Node(a),Key.Up);
                await Task.Delay(350);
                var ids=await Script("window.hikingGuideT10Test.inspect().selectedTrackIds");
                checks["键盘切换同步地图高亮"]=ids.GetArrayLength()==1 && ids[0].GetGuid()==a.Id;
                var points=main.VisibleSelectableNodes().Where(n=>n.IsMarker).ToList();
                foreach(var group in T10ManualNodes(Node(b).Children))group.IsExpanded=false;
                Node(b).IsExpanded=false;
                await T10ManualLayoutAsync(window);
                checks["跨折叠轨迹展开标注"]=await Move(points[0],points[1],Key.Down)&&Node(b).IsExpanded&&main.VisibleSelectableNodes().Contains(points[1]);
                checks["上下键切换标注"]=points.Count>=2&&await Move(points[0],points[1],Key.Down)&&await Move(points[1],points[0],Key.Up);
            }
            var about=new AboutWindow{Owner=window};about.Show();await T10ManualLayoutAsync(about);await CaptureT10ClientAsync(about,Path.Combine(folder,"29-about.png"));about.Close();
        }
        catch(Exception e){error=e.ToString();}
        var passed=error is null&&checks.Values.All(x=>x);await File.WriteAllTextAsync(output,JsonSerializer.Serialize(new{Passed=passed,Checks=checks,Error=error},new JsonSerializerOptions{WriteIndented=true}));return passed;
    }
}
