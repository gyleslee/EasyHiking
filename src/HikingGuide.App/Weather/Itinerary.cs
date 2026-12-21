using System.Data;
using System.IO;
using HikingGuide.Core.Models;

namespace HikingGuide.App.Weather;

internal sealed partial class WeatherPanel
{
    internal record StopAt(Site Place,double Km,int Day,DateTime Arrival,bool Estimated,bool Night);
    internal static Hour? Closest(Forecast f,DateTime local){
        var wall=DateTime.SpecifyKind(local,DateTimeKind.Unspecified);
        if(f.Zone.IsInvalidTime(wall)||f.Zone.IsAmbiguousTime(wall))return null;
        var utc=TimeZoneInfo.ConvertTimeToUtc(wall,f.Zone);
        var h=f.Hours.MinBy(h=>Math.Abs((h.Utc-utc).TotalMinutes));
        return h!=null&&Math.Abs((h.Utc-utc).TotalMinutes)<=30?h:null;
    }
    List<StopAt> Stops(HikingProject project){
        var guide=host.GuideWorkbench;
        guide.SelectProject(project);
        var plan=guide.WeatherTiming;
        if(plan?.NeedsReview==true)throw new InvalidOperationException("请先在攻略数据中确认每日边界");
        if(!TimeOnly.TryParse(depart.Text,out var start)||trip.SelectedDate is not {} date)throw new ArgumentException("请填写出发日期及时间");
        double pace=Number(speed,.1,100),step=Number(interval,.5,200);
        var track=project.Tracks.FirstOrDefault(t=>t.Id==project.MainGuideTrackId)??project.Tracks.FirstOrDefault();
        var nodes=project.GuideNodes.ToDictionary(n=>n.Id);
        var loc=new List<(Site P,double Km)>();
        foreach(var id in guide.WeatherOrder)if(nodes.TryGetValue(id,out var node))loc.Add((Marker(node)!,node.DistanceFromStart.GetValueOrDefault()/1000));
        if(loc.Count==0)foreach(var node in nodes.Values.OrderBy(n=>n.DistanceFromStart))loc.Add((Marker(node)!,node.DistanceFromStart.GetValueOrDefault()/1000));
        var points=track?.Segments.SelectMany(seg=>seg.Points).ToList()??[];
        static double? Z(TrackPoint pt)=>pt.SourceElevation??pt.DemElevation;
        if(points.Count>0&&(sample.IsChecked==true||loc.Count==0)){
            double last=-step;double? z=null;
            var high=points.MaxBy(pt=>Z(pt)??double.MinValue);
            foreach(var pt in points){
                var km=pt.DistanceFromStart/1000;
                if(pt!=points[0]&&pt!=points[^1]&&pt!=high&&km-last<step&&Math.Abs((Z(pt)-z)??0)<500)continue;
                last=km;z=Z(pt);
                if(loc.Any(x=>Math.Abs(x.Km-km)<.05))continue;
                loc.Add((new(pt==points[0]?"起点":pt==points[^1]?"终点":pt==high?"最高点":$"沿途 {km:F1} km",pt.Latitude,pt.Longitude,z,z==null?"服务默认":"轨迹"),km));
                if(loc.Count>120)throw new InvalidOperationException("采样过多，请增大间隔或分段查询");
            }
        }
        if(waypoints.IsChecked==true&&project.Waypoints.Count>120)throw new ArgumentException("标注超过120个，请分段查询或取消含标注");
        if(waypoints.IsChecked==true&&points.Count>0)foreach(var w in project.Waypoints.Where(w=>w.AssociatedTrackId==null||w.AssociatedTrackId==track?.Id).Take(120)){
            var near=points.MinBy(pt=>Math.Pow(pt.Latitude-w.Latitude,2)+Math.Pow(pt.Longitude-w.Longitude,2))!;
            loc.Add((Marker(w)!,near.DistanceFromStart/1000));
        }
        List<StopAt> result=[];
        foreach(var (p,km) in loc.OrderBy(x=>x.Km)){
            var id=p.Id??Guid.Empty;
            var at=plan?.Arrivals.GetValueOrDefault(id);
            var day=plan?.Days.FirstOrDefault(d=>d.DayNumber==at?.PlanDayNumber)??plan?.Days.FirstOrDefault(d=>d.EndNodeId==id)??plan?.Days.LastOrDefault(d=>nodes[d.StartNodeId].DistanceFromStart.GetValueOrDefault()/1000<=km);
            var d=day?.DayNumber??1;
            var baseKm=day==null?0:nodes[day.StartNodeId].DistanceFromStart.GetValueOrDefault()/1000;
            var t=date.AddDays(d-1).Add((day?.Departure??start).ToTimeSpan());
            if(at!=null)t=date.AddDays(d-1+at.DayOffset).Add(at.Time.ToTimeSpan());
            else t=t.AddHours(Math.Max(0,km-baseKm)/pace);
            result.Add(new(p,km,d,t,at==null&&(day?.Departure==null||day.StartNodeId!=id),day?.EndNodeId==id&&d<plan!.Days.Count));
            if(plan?.Days.FirstOrDefault(x=>x.DayNumber==d+1&&x.StartNodeId==id) is {} tomorrow)
                result.Add(new(p,km,d+1,date.AddDays(d).Add((tomorrow.Departure??start).ToTimeSpan()),tomorrow.Departure==null,false));
        }
        if(result.Count==0||result.Count>120)throw new ArgumentException("请选择含轨迹的项目，单次最多 120 个采样位置");
        return result;
    }
    // Partition the walked time at the midpoints between successive stops.
    // Allocate each forecast hour once in proportion to elapsed time in its interval.
    static (double? Rain,double? Snow) Exposure(List<(StopAt Stop,Forecast Data)> samples){
        if(samples.Count<2)return (null,null);
        List<DateTimeOffset> times=[];
        foreach(var (stop,f) in samples){
            var local=DateTime.SpecifyKind(stop.Arrival,DateTimeKind.Unspecified);
            if(f.Zone.IsAmbiguousTime(local)||f.Zone.IsInvalidTime(local))return (null,null);
            DateTimeOffset utc=TimeZoneInfo.ConvertTimeToUtc(local,f.Zone);
            if(times.Count>0&&utc<times[^1])return (null,null);
            times.Add(utc);
        }
        if(times[0]==times[^1])return (null,null);
        double? rain=0,snow=0;
        for(int i=0;i<samples.Count;i++){
            var f=samples[i].Data;
            var start=i==0?times[i]:times[i-1]+(times[i]-times[i-1])/2;
            var end=i==times.Count-1?times[i]:times[i]+(times[i+1]-times[i])/2;
            double covered=0;
            foreach(var h in f.Hours){
                var from=f.Model=="MET Norway"?h.Utc:h.Utc.AddHours(-1);
                var to=from.AddHours(1);
                if(to<=start||from>=end)continue;
                double weight=((to>end?end:to)-(from<start?start:from)).TotalHours;
                covered+=weight;
                rain+=weight*h["precipitation"];snow+=weight*h["snowfall"];
            }
            if(Math.Abs(covered-(end-start).TotalHours)>1e-6)return (null,null);
        }
        return(rain,snow);
    }
    internal string[] GuideCells(Forecast? f,Hour? h,string risk,string model){
        return [h==null?"—":Stamp(f!,h),Show(h?["temperature_2m"],""),Show(h?["wind_gusts_10m"],""),
            Show(h?["precipitation"],""),risk,model,h?.Sky??"—",Show(h?["apparent_temperature"],""),
            Show(h?["wind_speed_10m"],""),Show(h?["precipitation_probability"],""),Show(h?["snowfall"],"")];
    }
    internal string[] DayCells(Forecast? f, DateTime date,string model,string error){
        var day=f?.Hours.Where(h=>f.Local(h).Date==date.Date).ToArray()??[];
        var label=date.ToString("yyyy-MM-dd");
        if(f==null||day.Length==0)return [label,"—","—","—",error,model,"—","—","—","—","—"];
        bool full=f.Local(day[0]).Hour==0 && f.Local(day[^1]).Hour==23 &&
            day.Zip(day.Skip(1)).All(pair=>pair.Second.Utc-pair.First.Utc==TimeSpan.FromHours(1));
        var amounts=day.Select(h=>f.Model=="MET Norway"?h:f.Hours.FirstOrDefault(x=>x.Utc==h.Utc.AddHours(1))).ToArray();
        string Range(string key){
            var values=day.Select(h=>h[key]).ToArray();
            return values.Any(v=>v!=null)?Show(values.Min(),"")+"～"+Show(values.Max(),""):"—";
        }
        string Peak(string key)=>Show(day.Max(h=>h[key]),"");
        string Total(string key)=>full?Show(Sum(amounts.Select(h=>h?[key])),""):"—";
        var flags=day.SelectMany(h=>Risk(f,h).Split('、',StringSplitOptions.RemoveEmptyEntries)).Distinct().ToList();
        if(!full||day.Any(h=>h["temperature_2m"]==null)) {label+=" 部分";flags.Insert(0,"预报不完整");}
        var skies=day.Where(h=>h.Sky!="").GroupBy(h=>h.Sky).OrderByDescending(g=>g.Count()).Select(g=>g.Key).Take(2);
        return [label,Range("temperature_2m"),Peak("wind_gusts_10m"),Total("precipitation"),
            string.Join("、",flags),f.Model,string.Join(" / ",skies),Range("apparent_temperature"),
            Peak("wind_speed_10m"),Peak("precipitation_probability"),Total("snowfall")];
    }
    internal async Task<Dictionary<Guid,string[]>[]> GuideDays(Site[] sites,DateTime first,int count,Action<string> progress,CancellationToken ct){
        bool fixedTrip=Providers.Models.ContainsKey(opt.TripSource);
        var model=fixedTrip?opt.TripSource:Model;
        if(model is "空气质量" or "集合 GFS")throw new ArgumentException("请选择逐小时天气模型");
        bool automatic=!fixedTrip&&models.SelectedIndex==0,off=Offline;
        var days=Enumerable.Range(0,count).Select(_=>new Dictionary<Guid,string[]>()).ToArray();
        int done=0;
        foreach(var site in sites){
            ct.ThrowIfCancellationRequested();
            progress($"节点 {++done}/{sites.Length}");
            Forecast? f=null;string error="无匹配时次或超出预报范围";
            try{
                var p=await Providers.Elevate(site,ct);
                f=await Resolve(p,model,automatic,false,off,ct);
            }catch(Exception ex)when(!ct.IsCancellationRequested){error=ex.Message;}
            ct.ThrowIfCancellationRequested();
            for(int i=0;i<count;i++){
                days[i][site.Id!.Value]=DayCells(f,first.AddDays(i),model,error);
            }
        }
        return days;
    }
    internal async Task Route(CancellationToken ct){
        var project=vm.MapContextProject??throw new ArgumentException("请先打开项目");
        var fixedTrip=Providers.Models.ContainsKey(opt.TripSource);
        var model=fixedTrip?opt.TripSource:Model;var off=Offline;bool automatic=!fixedTrip&&models.SelectedIndex==0;
        if(model is "空气质量" or "集合 GFS")throw new ArgumentException("行程请选择逐小时天气模型");
        var stops=Stops(project);Reload();
        double stay=Number(camp,1,24);
        var t=Table("节点天气","日程|节点|#公里|当地预计|依据|预报当地时间|#气温 °C|#阵风 m/s|#降水 mm|#新雪 cm|风险或状态|模型|坐标|#海拔 m|海拔来源|补充字段与来源");
        nightHours.Clear();nodeData.Clear();
        var nights=Table("营地夜间","节点|开始|结束|#最低 °C|#阵风 m/s|#降水 mm|#新雪 cm|说明");
        var sum=Table("行程汇总","范围|#采样次数|#有效时次|#最低 °C|#最高 °C|#最大阵风 m/s|#单小时最大降水 mm|#单小时最大新雪 cm|模型|#步行时段估算降水 mm|#步行时段估算新雪 cm");
        Dictionary<Guid,string[]> cells=[];
        List<(int Day,Hour H)> valid=[];
        List<(StopAt Stop,Forecast Data)> walked=[];
        tabs.SelectedIndex=6;
        var index=0;
        foreach(var stop in stops){
            ct.ThrowIfCancellationRequested();
            if(vm.MapContextProject!=project)throw new OperationCanceledException("项目已切换，已停止行程天气查询。");
            var p=stop.Place;
            Info($"行程天气 {++index}/{stops.Count}  {p.Name}");
            Forecast? f=null;Hour? h=null;string risk;
            if(stop.Arrival.Date>DateTime.UtcNow.Date.AddDays(automatic?16:Providers.Models[model].Days))risk="尚未进入预报范围";
            else try{
                p=await Providers.Elevate(p,ct);f=await Resolve(p,model,automatic,false,off,ct);Source(f);
                h=Closest(f,stop.Arrival);
                risk=h==null?(stop.Arrival>f.Local(f.Hours[^1]).DateTime?"尚未进入预报范围":"无匹配小时或当地时刻不明确"):Risk(f,h);
                if(h!=null){
                    valid.Add((stop.Day,h));walked.Add((stop,f));
                    if(stop.Night||p.Name.Contains("营地")||p.Name.Contains("山屋")){
                        var end=h.Utc.AddHours(stay);
                        var night=f.Hours.Where(x=>x.Utc>=h.Utc&&x.Utc<=end).ToList();
                        nightHours.AddRange(night.Select(x=>(f,x)));
                        var amounts=night.Where(x=>f.Model=="MET Norway"?x.Utc<end:x.Utc>h.Utc).ToArray();
                        bool full=amounts.Length==stay&&night.Last().Utc==end;
                        nights.Rows.Add(p.Name,Stamp(f,h),TimeZoneInfo.ConvertTime(end,f.Zone).ToString("yyyy-MM-dd HH:mm"),night.Min(x=>x["temperature_2m"]),night.Max(x=>x["wind_gusts_10m"]),full?Sum(amounts.Select(x=>x["precipitation"])):null,full?Sum(amounts.Select(x=>x["snowfall"])):null,full?"按停留时长":"部分时次，累计留空");
                    }
                }
            }catch(Exception e)when(!ct.IsCancellationRequested){risk=e.Message;}
            var used=f?.Model??model;
            var stamp=h==null?"":Stamp(f!,h);
            nodeData.Add((f,h));
            t.Rows.Add("D"+stop.Day,p.Name,Math.Round(stop.Km,2),stop.Arrival.ToString("yyyy-MM-dd HH:mm"),stop.Estimated?"里程估算":"攻略",stamp,h?["temperature_2m"],h?["wind_gusts_10m"],h?["precipitation"],h?["snowfall"],risk,used,p.Key,p.Height,p.Origin,string.Join("；",h?.Supplement??[]));
            if(p.Id is Guid id)cells.TryAdd(id,GuideCells(f,h,risk,used));
        }
        ct.ThrowIfCancellationRequested();
        var totals=stops.GroupBy(s=>s.Day).ToDictionary(g=>g.Key,g=>{
            var sections=walked.Where(x=>x.Stop.Day==g.Key).ToList();
            return sections.Count==g.Count()?Exposure(sections):(Rain:(double?)null,Snow:(double?)null);
        });
        totals[0]=(Sum(totals.Values.Select(x=>x.Rain)),Sum(totals.Values.Select(x=>x.Snow)));
        foreach(int d in stops.Select(x=>x.Day).Distinct().Append(0)){
            var a=valid.Where(x=>d==0||x.Day==d).Select(x=>x.H).ToArray();
            sum.Rows.Add(d==0?"全程":"D"+d,stops.Count(x=>d==0||x.Day==d),a.Length,a.Min(h=>h["temperature_2m"]),a.Max(h=>h["temperature_2m"]),a.Max(h=>h["wind_gusts_10m"]),a.Max(h=>h["precipitation"]),a.Max(h=>h["snowfall"]),automatic?"自动，见节点天气":model,totals[d].Rain,totals[d].Snow);
        }
        RefreshViews("节点天气","行程汇总","营地夜间");
        if(vm.MapContextProject==project)host.GuideWorkbench.SetWeather(project.Id,cells);
        Info($"行程天气 · 有效 {valid.Count}/{stops.Count} · 步行累计按就近采样点及每小时重叠时长估算，缺时段留空。修改行程后请重新分析。");
    }
}
