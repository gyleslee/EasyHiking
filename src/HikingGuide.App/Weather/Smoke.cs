using System.IO;
using System.Windows;
using HikingGuide.App.ViewModels;
using HikingGuide.App.Weather;
using HikingGuide.Core.Models;
using HikingGuide.Application.Guides;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App;
public partial class App
{
    sealed class WeatherFaultHandler: System.Net.Http.HttpMessageHandler{
        public int Count;
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,CancellationToken ct){
            Count++;
            if(request.RequestUri?.Host=="timeout.invalid")throw new TaskCanceledException();
            var response=new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter=new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return Task.FromResult(response);
        }
    }
    async Task<bool> TestWeather(MainWindow window,MainViewModel main,string folder){
        if(!Path.GetFullPath(WeatherCache.Root).StartsWith(@"F:\Codex\Temp\",StringComparison.OrdinalIgnoreCase))return false;
        Directory.CreateDirectory(folder);
        var report=Path.Combine(folder,"check.txt");File.WriteAllText(report,"");
        void Log(string s)=>File.AppendAllText(report,s+"\n");
        try{
            window.WindowState=WindowState.Normal;window.Width=1366;window.Height=768;window.BottomPanelRow.Height=new GridLength(385);
            var panel=window.WeatherDesk;panel.CheckReload(Log);window.BottomTabs.SelectedItem=window.WeatherTab;
            async Task Shot(string name){await Task.Delay(500);window.UpdateLayout();await CaptureT10ClientAsync(window,Path.Combine(folder,name+".png"));}
            var ct=CancellationToken.None;
            if(Environment.GetEnvironmentVariable("HG_WEATHER_LAYOUT_TEST")=="1"){
                await panel.CheckPanelLayout(folder,Log);Log("PASS");return true;
            }
            bool datesOnly=Environment.GetEnvironmentVariable("HG_GUIDE_DATES_TEST")=="1";
            if(!datesOnly){
            var gz=new Site("广州",23.13,113.26);
            var f=await Providers.Fetch(gz,"Best Match",false,false,ct);
            Log($"广州 {f.Hours.Count} {f.Zone.Id} rain=0:{f.Hours.Count(h=>h["precipitation"]==0)}");
            await Task.Delay(2600);panel.Render(f);panel.CheckBaseline(f);await Shot("weather");
            var cached=await Providers.Fetch(gz,"Best Match",false,true,ct);
            if(cached.Source.Body!=f.Source.Body||new Hour(default,new(){{"x",0}})["x"]!=0||new Hour(default,new())["x"]!=null||WeatherPanel.Closest(f,DateTime.Today.AddYears(1))!=null)throw new IOException("缓存、缺失值或范围检查失败");
            Log(cached.Source.State+" · 零值与缺失 · 范围检查 OK");
            await panel.Compare(ct);await Shot("models");await panel.CheckWorkspace(folder,Log);
            foreach(var (site,model) in new[]{(gz,"MET Norway"),(gz with{Height=800},"Best Match"),(new Site("广东山地",24.95,113.02,1500),"Best Match"),(new Site("哈巴雪山",27.33,100.11,5396),"Best Match"),(new Site("香港",22.3,114.17),"Best Match"),(new Site("伦敦",51.5,-.12),"Best Match"),(gz,"集合 GFS"),(gz,"空气质量"),(gz,"历史再分析")}){
                try{
                    var hist=model=="历史再分析";
                    var probe=await Providers.Fetch(site,model,false,false,ct,"gyleslee@gmail.com",hist?DateTime.Today.AddYears(-1):null,hist?DateTime.Today.AddYears(-1).AddDays(2):null);
                    Log($"{site.Name} {model} {probe.Hours.Count} {probe.Zone.Id} {probe.Elevation} {probe.Hours[0]["temperature_2m"]} fields={probe.Hours[0].Values.Count}");
                }catch(Exception e){Log(model+" "+e.Message);}
            }
            try{await panel.TestHistory(folder,Log);}catch(Exception e){Log("history "+e.Message);}
            }
            var track=new Track{Name="EBC 多日节点测试",Segments=[new(){Points=[
                new(){Latitude=27.805,Longitude=86.714,SourceElevation=3440},
                new(){Latitude=27.836,Longitude=86.764,SourceElevation=3860},
                new(){Latitude=27.891,Longitude=86.831,SourceElevation=4410},
                new(){Latitude=28.002,Longitude=86.852,SourceElevation=5364}]}]};
            track.RecalculateDistances();var project=new HikingProject{Name="EBC 天气验收"};project.AddTrack(track);project.MainGuideTrackId=track.Id;
            var structure=new GuideStructureService();
            foreach(var pt in track.Segments[0].Points){
                var n=new GuideNode{Name=new[]{"南池","天波切","丁波切","EBC"}[project.GuideNodes.Count],TrackId=track.Id,OriginalCoordinate=new(pt.Latitude,pt.Longitude),SourceElevation=pt.SourceElevation};
                structure.SnapNode(n,track);project.GuideNodes.Add(n);
            }
            GuideStructureService.ReplaceSegments(project,structure.RebuildSegments(project));
            foreach(var plan in project.GuideData.Plans)foreach(var n in project.GuideNodes.Take(3)){plan.DailyStartNodeIds.Add(n.Id);plan.DepartureTimes[n.Id]=new(8,0);}
            if(datesOnly && project.GuideData.Plans.Count > 1)
                project.GuideData.Plans[1].DailyStartNodeIds.Remove(project.GuideNodes[1].Id);
            var path=Path.Combine(folder,"EBC-"+Guid.NewGuid().ToString("N")+".hikeproj");await new ProjectFileService().SaveAsync(project,path,true);await main.OpenForAutomationAsync(path);
            window.GuideWorkbench.SelectProject(main.MapContextProject);await Task.Delay(600);
            if(datesOnly){
                window.BottomTabs.SelectedIndex=0;
                await Task.Delay(500);
                if(Environment.GetEnvironmentVariable("HG_LAYOUT_RESTART")=="1"){
                    window.GuideWorkbench.AssertLayoutRestored();
                    Log("PASS restarted weather and column visibility");
                    return true;
                }
                window.GuideWorkbench.CheckForecastDates(panel);
                window.GuideWorkbench.CheckCompactHeaders();
                await Shot("guide");
                var export=window.GuideWorkbench.WithWeather(Core.Guides.GuideExportSnapshotBuilder.Build(main.MapContextProject!));
                var keys=export.Columns.Select(x=>x.Key).ToArray();
                if(export.WeatherRows.Length!=21||!keys.Contains("Weather1")||!keys.Contains("Weather3")||!export.HiddenKeys.Contains("Weather3")||!keys.Contains("Weather9"))throw new IOException("天气列筛选失败");
                await new Infrastructure.Guides.ExcelGuideExporter().ExportAsync(Path.Combine(AppContext.BaseDirectory,"Templates","攻略数据模板.xlsx"),Path.Combine(folder,"dates.xlsx"),export,true);
                await window.GuideWorkbench.FlushColumnWidthsAsync();
                Log("PASS date switching, missing hours, Excel columns");
                return true;
            }
            await panel.Route(ct);await Shot("route");await panel.CheckWorkspace(folder,Log,true);
            window.BottomTabs.SelectedIndex=0;await Task.Delay(300);window.GuideWorkbench.WeatherScroll();await Shot("guide");
            window.BottomTabs.SelectedItem=window.WeatherTab;
            panel.CheckExport(folder,Log);
            var combined=window.GuideWorkbench.WithWeather(Core.Guides.GuideExportSnapshotBuilder.Build(main.MapContextProject!));
            if(combined.Columns.All(c=>c.Key!="Weather1"))throw new IOException("缺少天气列");
            await new Infrastructure.Guides.ExcelGuideExporter().ExportAsync(Path.Combine(AppContext.BaseDirectory,"Templates","攻略数据模板.xlsx"),Path.Combine(folder,"攻略含天气.xlsx"),combined,true);
            Log("攻略模板导出 OK");
            Log("map pick "+await window.WeatherMap.WeatherScript("pick"));
            var hit=await window.WeatherMap.TestWeatherPointAsync();
            if(hit=="null")throw new IOException("地图选点未命中");Log("WebView map click "+hit);
            var faults=new WeatherFaultHandler();using var http=new System.Net.Http.HttpClient(faults);
            foreach(var key in new[]{"timeout","rate","rate"})try{await WeatherCache.Get($"https://{key}.invalid/",true,false,ct,transport:http);throw new Exception("错误未处理");}
            catch(Exception ex)when(ex is IOException or TaskCanceledException){Log("故障注入 "+ex.Message);}
            if(faults.Count!=2)throw new Exception("未遵守 Retry-After");
            if(folder.Contains("animate")){
                window.Width=1070;window.Height=760;
                panel.Layers();
                await Task.Delay(450);
                var layers=Windows.OfType<Window>().First(w=>w.Title=="气象图层与动画");
                await CaptureT10ClientAsync(layers,Path.Combine(folder,"layers.png"));
                layers.Close();
                panel.Layers();
                Windows.OfType<Window>().First(w=>w.Title=="气象图层与动画").Close();
                await panel.TestFrames(folder,Log);
            }
            Log("PASS");return true;
        }catch(Exception e){Log(e.ToString());return false;}
    }
}
public sealed partial class GuideWorkbenchControl
{
    internal void AssertLayoutRestored(){
        if(weatherVisible.IsChecked!=true || _table.Columns.Single(c=>c.SortMemberPath=="ActualArrival").Visibility==Visibility.Visible ||
            _table.Columns.Single(c=>c.SortMemberPath=="Weather3").Visibility==Visibility.Visible ||
            _table.Columns.Single(c=>c.SortMemberPath=="Weather6").Visibility!=Visibility.Visible)
            throw new IOException("重启未恢复列设置");
    }
    internal void CheckCompactHeaders(){
        var column=_table.Columns.First(c=>c.SortMemberPath.StartsWith("Arrival:"));
        if(_table.FrozenColumnCount!=3 || column.Header.ToString()!.Contains('\n'))throw new IOException("冻结或折行失败");
        _table.ScrollIntoView(_table.Items[0],column);
        _table.UpdateLayout();
        var weather=_table.Columns.First(c=>c.SortMemberPath=="Weather6");
        var normal=_table.Columns.First(c=>c.SortMemberPath=="ActualArrival");
        ChangeGuideColumn(normal,false);
        ChangeGuideColumn(weather,false);
        column.Width=210;
        column.DisplayIndex=8;
        ResetGuideLayout();
        if(column.ActualWidth==210 && column.Width.Value==210 || weather.Visibility==Visibility.Visible ||
           normal.Visibility==Visibility.Visible || weather.DisplayIndex>=_table.Columns.Single(c=>c.SortMemberPath=="Weather1").DisplayIndex)
            throw new IOException("恢复布局或隐藏失败");
        ShowColumnPicker();
        if(_columnOptions.Children.Count!=_table.Columns.Count)throw new IOException("列选择失败");
        _columnPicker!.Close();
        ChangeGuideColumn(weather,true);
        _table.UpdateLayout();
        var original=column.ActualWidth;
        double HeaderHeight(double width){
            column.Width=width;
            FitGuideHeaders();
            _table.UpdateLayout();
            if(Math.Abs(column.ActualWidth-width)>1)throw new IOException("手动列宽未保留");
            var header=FavoritesPanel.Descendants<System.Windows.Controls.Primitives.DataGridColumnHeader>(_table).First(h=>h.Column==column);
            return FavoritesPanel.Descendants<System.Windows.Controls.TextBlock>(header).First(t=>t.Text==column.Header.ToString()).ActualHeight;
        }
        if(HeaderHeight(44)<=HeaderHeight(180))throw new IOException("表头没有随宽度自然折行");
        column.Width=original;
        foreach(var target in new[]{column,_table.Columns.Last(c=>c.Visibility==Visibility.Visible),column}){
            _table.ScrollIntoView(_table.Items[0],target);
            _table.UpdateLayout();
            foreach(var header in FavoritesPanel.Descendants<System.Windows.Controls.Primitives.DataGridColumnHeader>(_table)){
                if(header.Column==null||!header.IsVisible)continue;
                var x=header.TranslatePoint(new Point(),_table).X;
                foreach(var cell in FavoritesPanel.Descendants<System.Windows.Controls.DataGridCell>(_table).Where(c=>c.Column==header.Column && c.IsVisible))
                    if(Math.Abs(cell.TranslatePoint(new Point(),_table).X-x)>1.5)throw new IOException($"错位 {header.Content}");
            }
        }
    }
    internal void CheckForecastDates(WeatherPanel panel){
        var first=new DateTimeOffset(2026,12,20,0,0,0,TimeSpan.FromMinutes(345));
        var hours=Enumerable.Range(0,120).Select(i=>new Hour(first.AddHours(i).ToUniversalTime(),new(){{"temperature_2m",i},{"weather_code",1}})).ToList();
        var forecast=new Forecast(new Site("EBC",28,86),"测试",TimeZoneInfo.CreateCustomTimeZone("Nepal",first.Offset,"Nepal","Nepal"),null,"",new("",first,first,null,null),hours);
        weatherProject=_project!.Id;
        if(weatherVisible.IsChecked!=true || fields.Count!=dayHeaders.Length)throw new IOException("天气默认选择失败");
        double[] Sizes()=>_table.Columns.Where(c=>c.SortMemberPath.StartsWith("Weather") && c.Visibility==Visibility.Visible).Select(c=>c.Width.Value).ToArray();
        var before=Sizes();
        if(before.Length!=dayHeaders.Length)throw new IOException("天气列未全部显示");
        loadedStart=first.Date;
        forecastDays=Enumerable.Range(0,5).Select(i=>{
            if(panel.DayCells(forecast,first.Date.AddDays(6),"测试","测试")[1]!="—")throw new IOException("缺测");
            return _project.GuideNodes.ToDictionary(n=>n.Id,n=>panel.DayCells(forecast,first.Date.AddDays(i),"测试","测试"));
        }).ToArray();
        forecastDate.ItemsSource=new[]{"12-20","12-21","12-22","12-23","12-24"};forecastDate.Visibility=Visibility.Visible;
        foreach(int i in new[]{0,4,1}){
            forecastDate.SelectedIndex=i;
            if(!before.SequenceEqual(Sizes()))throw new IOException("天气列宽发生变化");
            var row=_table.Items.OfType<Row>().First();
            if(row.Values["Weather1"]?.ToString()!=$"{i*24}～{23+24*i}")throw new IOException("日期切换失败");
        }
        fields.Remove(3);
        RefreshWeatherCells();
        WeatherScroll();
    }
    internal void WeatherScroll(){if(_table.Items.Count>0)_table.ScrollIntoView(_table.Items[0],_table.Columns.Last(c=>c.Visibility==Visibility.Visible));}
}
