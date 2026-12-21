using System.Data;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.IO;
using System.Text.Json;
using System.Globalization;

namespace HikingGuide.App.Weather;
internal sealed partial class WeatherPanel
{
    internal void CheckExport(string folder,Action<string> log){
        foreach(var t in sheets.Values)log(t.TableName+" "+t.Rows.Count);
        if(sheets["行程汇总"].Rows.Count!=4||sheets["行程汇总"].Rows.Cast<DataRow>().Any(x=>x["步行时段估算降水 mm"] is DBNull))throw new IOException("三日累计天气未完成");
        log("步行累计估算 mm "+sheets["行程汇总"].Rows[3]["步行时段估算降水 mm"]);
        WeatherExcel.Write(System.IO.Path.Combine(folder,"天气.xlsx"),sheets.Values.ToList(),default);
        if(sheets["模型对比"].Rows.Count<400||!sheets["节点天气"].Rows.Cast<DataRow>().Any(x=>x[5].ToString()!.Contains("+05:45")))throw new IOException("模型或时区校验失败");
    }
    DataTable Table(string name,string names){
        var t=new DataTable(name);
        foreach(var key in names.Split('|'))t.Columns.Add(key.TrimStart('#'),key.StartsWith('#')?typeof(double):typeof(string));
        sheets[name]=t;if(name=="来源")grids[name].ItemsSource=t.DefaultView;
        return t;
    }
    static string Stamp(Forecast f,Hour h)=>f.Local(h).ToString("yyyy-MM-dd HH:mm zzz");
    static string Show(double? n,string unit)=>n is null?"—":$"{n:0.##}{unit}";
    double[] Limits=>opt.Limits.Split(',').Select(s=>double.Parse(s,CultureInfo.InvariantCulture)).ToArray();
    string Risk(Forecast f,Hour h){
        var v=Limits;List<string> flags=[];
        if(f.Source.Old)flags.Add("缓存过期");
        if(h["temperature_2m"]==null||h["wind_gusts_10m"]==null||h["precipitation"]==null)flags.Add("关键数据缺失");
        if(h["wind_speed_10m"]>=v[0]||h["wind_gusts_10m"]>=v[1])flags.Add("强风");
        if(h["temperature_2m"]<=v[2]||h["apparent_temperature"]<=v[2])flags.Add("低温");
        if(h["temperature_2m"]>=v[3])flags.Add("高温");
        if(h["precipitation"]>=v[4])flags.Add("强降水");
        if(h["snowfall"]>=v[5])flags.Add("降雪");
        if(h["visibility"]<v[6])flags.Add("低能见度");
        if(h["cape"]>=v[7]||h["weather_code"]>=95||h.Sky.Contains("雷"))flags.Add("对流可能");
        if(h["uv_index"]>=v[8])flags.Add("强紫外线");
        if(h["temperature_2m"]<=1&&h["precipitation"]>0||h["weather_code"] is 56 or 57 or 66 or 67)flags.Add("可能结冰");
        return string.Join("、",flags);
    }
    void Source(Forecast f){
        if(!sheets.TryGetValue("来源",out var t))t=Table("来源","地点|坐标|模型|时区|#查询海拔 m|依据|#返回海拔 m|网格纬经度|获取 UTC|发布时间|缓存|有效至 UTC|来源及定义");
        t.Rows.Add(f.Point.Name,f.Point.Key,f.Model,ZoneText(f.Zone.Id),f.Point.Height,f.Point.Origin,f.Elevation,f.Grid,f.Source.Fetched.UtcDateTime.ToString("s"),f.Issued,f.Source.State+(f.Source.Old?" · 已过期":""),f.Source.Until.UtcDateTime.ToString("s"),
            f.Model=="MET Norway"?"api.met.no CC BY 4.0 · 后一小时降水":f.Model=="空气质量"?"CAMS via Open-Meteo · 无手动高程订正":"Open-Meteo CC BY 4.0 · 前一小时降水及新雪");
    }
    static double? Sum(IEnumerable<double?> x){var a=x.ToArray();return a.Length>0&&a.All(y=>y!=null)?a.Sum():null;}
    internal void Render(Forecast f){
        var old=active;var oldTime=chosen;active=f;Source(f);
        var keys=Providers.Fields.Keys.Where(k=>f.Hours.Any(h=>h[k]!=null)).ToArray();
        var t=Table("逐小时","当地时间|现象|"+string.Join('|',keys.Select(k=>"#"+Providers.Fields[k]))+"|风险提示|地点|模型|补充字段与来源");
        var risks=Table("风险","当地时间|本地规则|模板|地点|模型");
        foreach(var h in f.Hours){
            string risk=f.Model is "空气质量" or "集合 GFS"?"":Risk(f,h);
            t.Rows.Add([Stamp(f,h),h.Sky,..keys.Select(k=>(object?)h[k]),risk,f.Point.Name,f.Model,string.Join("；",h.Supplement)]);
            if(risk!="")risks.Rows.Add(Stamp(f,h),risk,opt.Risk,f.Point.Name,f.Model);
        }
        var daily=Table("多日","日期|#最低 °C|#最高 °C|#阵风 m/s|#降水 mm|#新雪 cm|日出|日落|晨光|暮光|#昼长 h|#时次|地点|模型");
        foreach(var day in f.Hours.GroupBy(h=>f.Local(h).Date)){
            var sun=Solar(f,day.Key,90.833);var civil=Solar(f,day.Key,96);
            var amounts=day.Select(h=>f.Model=="MET Norway"?h:f.Hours.ElementAtOrDefault(f.Hours.IndexOf(h)+1)).ToArray();
            bool full=f.Local(day.First()).Hour==0&&f.Local(day.Last()).Hour==23&&day.Zip(day.Skip(1)).All(pair=>pair.Second.Utc-pair.First.Utc==TimeSpan.FromHours(1));
            daily.Rows.Add(day.Key.ToString("yyyy-MM-dd"),day.Min(h=>h["temperature_2m"]),day.Max(h=>h["temperature_2m"]),day.Max(h=>h["wind_gusts_10m"]),full?Sum(amounts.Select(h=>h?["precipitation"])):null,full?Sum(amounts.Select(h=>h?["snowfall"])):null,sun.Rise,sun.Set,civil.Rise,civil.Set,sun.Length,day.Count(),f.Point.Name,f.Model);
        }
        RefreshViews("逐小时","曲线","多日","风险");tabs.SelectedIndex=0;timeline.Maximum=f.Hours.Count-1;var target=old?.Point.Key==f.Point.Key&&oldTime>=f.Hours[0].Utc&&oldTime<=f.Hours[^1].Utc?oldTime.Value:DateTimeOffset.UtcNow;timeline.Value=f.Hours.IndexOf(f.Hours.MinBy(h=>Math.Abs((h.Utc-target).TotalMinutes))!);Tick();
        Info($"{f.Point.Name}  {f.Model} · {ZoneText(f.Zone.Id)} · {f.Source.State}  获取 {TimeZoneInfo.ConvertTime(f.Source.Fetched,f.Zone):MM-dd HH:mm}  {(!f.Source.Old?"":"已过期，仅作参考")}  发布时间 {(f.Issued==""?"未提供":f.Issued)}");
    }
    static (string Rise,string Set,double? Length) Solar(Forecast f,DateTime day,double zenith){
        double rad=Math.PI/180,g=2*Math.PI/365*(day.DayOfYear-1),lat=f.Point.Lat*rad;
        double eq=229.18*(.000075+.001868*Math.Cos(g)-.032077*Math.Sin(g)-.014615*Math.Cos(2*g)-.040849*Math.Sin(2*g));
        double dec=.006918-.399912*Math.Cos(g)+.070257*Math.Sin(g)-.006758*Math.Cos(2*g)+.000907*Math.Sin(2*g)-.002697*Math.Cos(3*g)+.00148*Math.Sin(3*g);
        var a=Math.Cos(zenith*rad)/(Math.Cos(lat)*Math.Cos(dec))-Math.Tan(lat)*Math.Tan(dec);
        if(Math.Abs(a)>1)return ("","",a<0?24:0);
        double span=Math.Acos(a)/rad*4;
        var noon=new DateTimeOffset(day,TimeSpan.Zero).AddMinutes(720-4*f.Point.Lon-eq);
        string Local(double m)=>TimeZoneInfo.ConvertTime(noon.AddMinutes(m),f.Zone).ToString("HH:mm");
        return(Local(-span),Local(span),Math.Round(span/30,2));
    }
    void Tick(){
        if(active is not {} f||timeline.Value>=f.Hours.Count)return;
        var h=f.Hours[(int)timeline.Value];
        FocusTime(h.Utc,false);
        var temp=Show(h["temperature_2m"],"°C");var wind=Show(h["wind_gusts_10m"]," m/s");var rain=Show(h["precipitation"]," mm");
        now.Text=$"{f.Point.Name}  ·  {f.Model}  {h.Sky}   "+(f.Model=="空气质量"?$"欧洲 AQI  {h["european_aqi"]}":f.Model=="集合 GFS"?$"集合气温中位数 {temp}   降水≥0.1 mm 成员占比 {Show(h["wet"],"%")}   风速P90 {Show(h["wind_p90"]," m/s")}":$"气温 {temp}   体感 {Show(h["apparent_temperature"],"°C")}   阵风 {wind}   降水 {rain}")+(f.Source.Old?" · 已过期":"");
        details.Text=$"本地规则  ·  {opt.Risk}\n{(f.Model is "空气质量" or "集合 GFS"?"不适用":Risk(f,h))}\n非官方预警，未触发不代表安全。\n\n{f.Point.Key}\n{f.Point.Origin}  {Show(f.Point.Height," m")}\n返回海拔  {Show(f.Elevation," m")}\n"+(Math.Abs((f.Point.Height-f.Elevation)??0)>200?"海拔相差较大，山区预报不确定性较高\n":"")+$"网格  {f.Grid}\n{ZoneText(f.Zone.Id)}\n模型值，非实测。日照时刻为天文估算，未计山体遮挡。\n"+(f.Model=="MET Norway"?"降水为后一小时。":"降水为前一小时。")+(f.Model is "空气质量" or "集合 GFS"?"未使用海拔订正。":"");
    }
    internal async Task Compare(CancellationToken ct){
        var p=await Providers.Elevate(Current(),ct);var results=new List<Forecast>();var errors=new List<string>();
        foreach(var name in opt.Compare.Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries).Distinct()){
            try{Info("查询 "+name);var f=await Providers.Fetch(p,name,false,Offline,ct,opt.Contact);results.Add(f);Source(f);}
            catch(Exception ex)when(!ct.IsCancellationRequested){errors.Add(name+" "+ex.Message);}
        }
        if(results.Count==0){Info(string.Join(" · ",errors));return;}
        ct.ThrowIfCancellationRequested();
        comparisons=results;
        Recompare(errors);
    }
    void Recompare(List<string> errors){
        var results=comparisons;
        var p=results[0].Point;
        var t=Table("模型对比","当地时间|模型|#气温 °C|#降水 mm|#阵风 m/s|#新雪 cm|#气温差 °C|分歧|网格|地点|状态");
        var limit=Limits[9];
        foreach(var group in results.SelectMany(f=>f.Hours.Select(h=>(f,h))).GroupBy(x=>x.h.Utc).OrderBy(x=>x.Key)){
            var diff=group.Max(x=>x.h["temperature_2m"])-group.Min(x=>x.h["temperature_2m"]);
            foreach(var (f,h) in group)t.Rows.Add(Stamp(f,h),f.Model,h["temperature_2m"],f.Model=="MET Norway"?f.Hours.FirstOrDefault(x=>x.Utc==h.Utc.AddHours(-1))?["precipitation"]:h["precipitation"],h["wind_gusts_10m"],h["snowfall"],group.Count(x=>x.h["temperature_2m"]!=null)>1&&diff.HasValue?Math.Round(diff.Value,2):null,group.Count(x=>x.h["temperature_2m"]!=null)>1&&diff>=limit?"温差较大":"",f.Grid,p.Name,f.Source.Old?"过期":f.Source.State);
        }
        RefreshViews("模型对比","风险");
        now.Text=$"{p.Name}  ·  {results.Count} 个模型  ·  降水为前一小时";details.Text="同一时刻分别展示各模型原值，网格不同。仅单个模型时不计算分歧。\n"+string.Join("\n",errors);Info(now.Text+" "+string.Join(" ",errors));
    }
    async Task History(CancellationToken ct){
        if(from.SelectedDate is not {} a||to.SelectedDate is not {} b||a>b||b>DateTime.UtcNow.Date||b-a>TimeSpan.FromDays(366))throw new ArgumentException("历史范围应在过去，单次最多 367 天");
        var p=await Providers.Elevate(Current(),ct);int count=(int)Number(years,1,10);
        var t=Table("历史","当地时间|#气温 °C|#降水 mm|#新雪 cm|#风速 m/s|地点|类型");
        var m=Table("月统计","所选年月|#有效气温小时|#平均 °C|#最低 °C|#最高 °C|#降水 mm|#新雪 cm|#最大风 m/s|地点");
        tabs.SelectedIndex=4;
        historyPoint=null;
        for(int i=0;i<count;i++){
            var f=await Providers.Fetch(p,"历史再分析",false,Offline,ct,from:a.AddYears(-i),to:b.AddYears(-i));Source(f);historyPoint=f;
            foreach(var h in f.Hours)t.Rows.Add(Stamp(f,h),h["temperature_2m"],h["precipitation"],h["snowfall"],h["wind_speed_10m"],p.Name,f.Model);
            foreach(var g in f.Hours.GroupBy(h=>f.Local(h).ToString("yyyy-MM")))m.Rows.Add(g.Key,g.Count(h=>h["temperature_2m"]!=null),g.Average(h=>h["temperature_2m"]),g.Min(h=>h["temperature_2m"]),g.Max(h=>h["temperature_2m"]),Sum(g.Select(h=>h["precipitation"])),Sum(g.Select(h=>h["snowfall"])),g.Max(h=>h["wind_speed_10m"]),p.Name);
        }
        RefreshViews("历史","月统计");
        Info("Open-Meteo 历史再分析，月统计仅覆盖所选小时，不是未来预报");
    }
}
