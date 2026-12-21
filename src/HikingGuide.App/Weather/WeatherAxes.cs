using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
namespace HikingGuide.App.Weather;

internal sealed partial class WeatherPanel
{
    readonly Dictionary<string,Board> boards=[];
    List<Forecast> comparisons=[];
    Forecast? historyPoint,baselinePoint;
    readonly List<(Forecast F,Hour H)> nightHours=[];
    readonly List<(Forecast? F,Hour? H)> nodeData=[];
    readonly ComboBox modes=Choice(["按模型","按要素","叠加曲线"]),metric=Choice(["气温","降水","风速","阵风","新雪","能见度","体感","降水概率"]),nodeAxis=Choice(["按节点","按时间"]);
    static readonly string[] fields=["temperature_2m","precipitation","wind_speed_10m","wind_gusts_10m","snowfall","visibility","apparent_temperature","precipitation_probability"];
    const string Temp="temperature_2m",Wind="wind_speed_10m",Dir="wind_direction_10m",Rain="precipitation",Snow="snowfall",Feel="apparent_temperature",Gust="wind_gusts_10m";
    static readonly string[][] setsOfFields=[
        ["sky",Temp,Rain,Wind,Dir,Gust],
        ["sky",Temp,Feel,Rain,"precipitation_probability",Snow,Wind,Dir,Gust,"visibility","cloud_cover_low","freezing_level_height","risk"],
        ["sky",Temp,Feel,Wind,Dir,Gust,Snow,"snow_depth","precipitation_probability","visibility","cloud_cover_low","freezing_level_height","uv_index","risk"],[]];
    static readonly Dictionary<string,string> labels=new(Providers.Fields){["sky"]="天气",["risk"]="本地提醒"};
    record Column(string Day,string Clock,string Full,DateTimeOffset? Time=null,DataRow? Data=null,bool Night=false,string Sun="");
    record LineRow(string Key,string Title,Func<int,object?> Read,string Model="",string Field="",bool Group=false,string Tip="",Func<int,string>? Explain=null)
    {
        public string Kind=>Field==""?Key:Field;
        public double Height,Top;
        public double Min,Max;
        public bool Curve=>Kind is Temp or Feel or "freezing_level_height" or "surface_pressure" or "pressure_msl" or "dew_point_2m" || Title.Contains("°C");
    }
    static string ZoneText(string id)=>id is "Asia/Shanghai" or "China Standard Time"?"北京时间":id;
    static string ModelInfo(Forecast f)=>$"{f.Model}{(f.Model=="Best Match"?" · 自动组合":"")}  {f.Source.State}{(f.Source.Old?" · 已过期":"")}\n{f.Point.Name}  {ZoneText(f.Zone.Id)}\n网格 {f.Grid}  海拔 {Show(f.Elevation," m")}\n获取 {TimeZoneInfo.ConvertTime(f.Source.Fetched,f.Zone):yyyy-MM-dd HH:mm zzz}\n发布 {(f.Issued==""?"未提供":f.Issued)}";
    static string Caption(DateTimeOffset t,bool year)=>t.ToString(year?"yyyy/MM/dd ddd":"MM/dd ddd",CultureInfo.GetCultureInfo("zh-CN"));
    static string Clock(DateTimeOffset t)=>t.ToString(t.Minute==0?"HH":"HH:mm");
    static string FullTime(DateTimeOffset t)=>t.ToString("yyyy-MM-dd dddd HH:mm 'UTC'zzz",CultureInfo.GetCultureInfo("zh-CN"));
    record SunMark(DateTimeOffset Time,bool Rise);
    static Column Timed(Forecast f,DateTimeOffset utc,bool year,List<SunMark> marks,HashSet<DateTime> days){
        var t=TimeZoneInfo.ConvertTime(utc,f.Zone);
        var sun=Solar(f,t.Date,90.833);
        bool dark=sun.Length==0;
        string note=sun.Length==24?"极昼":sun.Length==0?"极夜":"";
        if(TimeSpan.TryParse(sun.Rise,out var a)&&TimeSpan.TryParse(sun.Set,out var b)){
            dark=a<b?t.TimeOfDay<a||t.TimeOfDay>=b:t.TimeOfDay<a&&t.TimeOfDay>=b;
            note=$"天文日出 {sun.Rise} · 日落 {sun.Set}，未计山体遮挡";
            if(days.Add(t.Date))foreach(var v in new[]{a,b}){
                var local=t.Date+v;
                if(!f.Zone.IsInvalidTime(local))marks.Add(new(new DateTimeOffset(local,f.Zone.GetUtcOffset(local)),v==a));
            }
        }
        return new(Caption(t,year),Clock(t),FullTime(t),t,Night:dark,Sun:note);
    }
    void RefreshViews(params string[] names){
        foreach(var name in names)boards[name].Reload();
    }
    static string Stable(string label){
        if(label is "现象" or "天气现象")return "sky";
        foreach(var pair in labels)if(pair.Value==label)return pair.Key;
        return label switch{
            "最低 °C"=>"minTemp","最高 °C"=>"maxTemp","平均 °C"=>"avgTemp","日出"=>"sunrise","日落"=>"sunset","晨光"=>"dawn","暮光"=>"dusk","昼长 h"=>"dayLength","时次"=>"samples","地点"=>"location","模型"=>"model","日期"=>"date","日程"=>"day","节点"=>"node","公里"=>"km","当地预计"=>"eta","依据"=>"method","预报当地时间"=>"validTime","风险或状态"=>"risk","坐标"=>"position","海拔 m"=>"alt","海拔来源"=>"altSource","补充字段与来源"=>"extra","原气温 °C"=>"oldTemp","新气温 °C"=>"newTemp","温差 °C"=>"deltaTemp","原降水 mm"=>"oldRain","新降水 mm"=>"newRain","原阵风 m/s"=>"oldGust","新阵风 m/s"=>"newGust","原新雪 cm"=>"oldSnow","新新雪 cm"=>"newSnow","开始"=>"start","结束"=>"end","说明"=>"note","采样次数"=>"sampleCount","有效时次"=>"validCount","最大阵风 m/s"=>"maxGust","最大风 m/s"=>"maxWind","单小时最大降水 mm"=>"peakRain","单小时最大新雪 cm"=>"peakSnow","步行时段估算降水 mm"=>"walkRain","步行时段估算新雪 cm"=>"walkSnow","有效气温小时"=>"tempCount","基准获取 UTC"=>"oldFetch","对照获取 UTC"=>"newFetch","基准发布"=>"oldIssue","对照发布"=>"newIssue","基准补充"=>"oldExtra","对照补充"=>"newExtra",_=>"extra-"+label};
    }
    sealed partial class Board
    {
        public List<Column> cols=[];
        public List<LineRow> rows=[];
        public readonly List<SunMark> marks=[];
        readonly Dictionary<string,string> available=[];
        readonly List<(string Model,Func<int,object?> Read)> overlay=[];
        public int step=1;
        public string Zone="";
        public bool NextHour=>Key is "逐小时" or "曲线"&&P.active?.Model=="MET Norway"||Key=="快照变化"&&P.baselinePoint?.Model=="MET Norway";
        public bool timed;
        public void Reload(){
            focus=drop=drag=null;selection=end=hover=-1;
            cols.Clear();rows.Clear();marks.Clear();available.Clear();overlay.Clear();Zone="";timed=false;
            step=P.ui.Step==0?(ActualWidth is >0 and <660?3:1):P.ui.Step;
            if(Key=="模型对比"&&P.comparisons.Count>0)ForecastRows(P.comparisons);
            else if(Key is "逐小时" or "曲线" or "风险"&&P.active is {} a)ForecastRows([a]);
            else if(Key=="营地夜间"&&P.ui.NightDetail&&P.nightHours.Count>0)Camp();
            else if(P.sheets.TryGetValue(Key,out var table))TableRows(table);
            SizeRows();SelectTime(P.chosen,false);InvalidateVisual();
        }
        void Camp(){
            timed=true;step=1;
            var days=new HashSet<DateTime>();
            var list=P.nightHours.ToArray();
            foreach(var (f,h) in list)cols.Add(Timed(f,h.Utc,true,marks,days) with{Full=f.Point.Name+" · "+FullTime(f.Local(h))+(f.Model=="MET Norway"?" · 后1h":" · 前1h")});
            rows.Add(new("site","营地",i=>list[i].F.Point.Name));
            foreach(var k in setsOfFields[1])rows.Add(new(k,labels[k],i=>Value(list[i].F,list[i].H,k)));
            Zone="各营地当地时间";
            ArrangeFields();
        }
        void TableRows(DataTable t){
            var data=t.Rows.Cast<DataRow>().ToArray();
            if(data.Length==0)return;
            var ctx=Key switch{"历史" or "月统计"=>P.historyPoint,"快照变化"=>P.baselinePoint,"多日"=>P.active,_=>null};
            Zone=ZoneText(ctx?.Zone.Id??"");
            timed=Key is "历史" or "快照变化";
            if(timed&&step>1)data=data.GroupBy(r=>DateTimeOffset.Parse((string)r[0]).Year).SelectMany(g=>g.Where((_,i)=>i%step==0)).ToArray();
            var days=new HashSet<DateTime>();
            var year=timed||Key=="多日"&&data[0][0].ToString()![..4]!=data[^1][0].ToString()![..4];
            foreach(var r in data){
                string text=r[0].ToString()!;
                Column col=new(text,"",text,null);
                if(timed&&ctx!=null&&DateTimeOffset.TryParse(text,out var when))col=Timed(ctx,when,year,marks,days);
                else if(Key=="多日"&&DateTime.TryParse(text,out var date))col=new(date.ToString(year?"yy/MM/dd":"MM/dd"),date.ToString("ddd",CultureInfo.GetCultureInfo("zh-CN")),text+" "+Zone);
                else if(Key=="节点天气"){
                    var valid=DateTimeOffset.TryParse(r["预报当地时间"].ToString(),out var dto);
                    col=P.nodeAxis.SelectedIndex==1&&valid?new(Caption(dto,true),Clock(dto),FullTime(dto)+" "+r[1],dto):new(text,r[1].ToString()!,r[1]+" "+r["当地预计"],valid?dto:null);
                }else if(Key=="营地夜间")col=new(text,r[1].ToString()![5..16],text+" "+r[1]+" 至 "+r[2]);
                cols.Add(col with{Data=r});
            }
            foreach(DataColumn c in t.Columns.Cast<DataColumn>().Skip(1)){
                var k=Stable(c.ColumnName);
                rows.Add(new(k,c.ColumnName,i=>data[i][c] is DBNull?null:data[i][c]));
            }
            ArrangeFields();
        }
        object? Value(Forecast f,Hour? h,string k){
            if(h==null)return null;
            return k switch{
                "sky"=>h.Sky==""?null:h.Sky,
                "risk"=>f.Model is "集合 GFS" or "空气质量"?null:P.Risk(f,h),
                Dir when h[Wind]==0=>"静",
                _=>h[k]};
        }
        void ForecastRows(List<Forecast> input){
            bool compare=Key=="模型对比";
            var list=compare?P.VisibleModels():input;
            var anchor=input[0];
            Zone=ZoneText(anchor.Zone.Id);timed=true;
            var start=input.Min(f=>f.Hours.Min(h=>h.Utc));var stop=input.Max(f=>f.Hours.Max(h=>h.Utc));
            HashSet<DateTime> days=[];
            var times=new SortedSet<DateTimeOffset>(input.SelectMany(f=>f.Hours.Select(h=>h.Utc)));
            for(var u=start;u<=stop;u=u.AddHours(1))times.Add(u);
            var years=TimeZoneInfo.ConvertTime(start,anchor.Zone).Year!=TimeZoneInfo.ConvertTime(stop,anchor.Zone).Year;
            foreach(var u in times.Where((_,i)=>i%step==0))cols.Add(Timed(anchor,u,years,marks,days));
            var keys=labels.Keys.Where(k=>k is "sky" or "risk"||input.Any(f=>f.Hours.Any(h=>h[k]!=null))).ToList();
            foreach(var k in keys)available[k]=labels[k];
            if(P.active?.Model is "空气质量" or "集合 GFS"&&!compare&&Key!="风险")keys.Remove("risk");
            var shown=Ordered(keys).Where(Visible).ToList();
            if(shown.Count==0)shown.Add(keys[0]);
            string field=fields[Math.Max(0,P.metric.SelectedIndex)];
            List<Func<int,object?>> series=[];
            foreach(var f in list){
                var map=f.Hours.ToDictionary(h=>h.Utc);
                Hour? At(int i)=>map.GetValueOrDefault(cols[i].Time!.Value);
                string[]? riskText=null;
                object? Read(int i,string k){
                    if(k=="risk"){
                        riskText??=cols.Select((_,index)=>Value(f,At(index),k)?.ToString()!).ToArray();
                        return riskText[i];
                    }
                    var h=At(i);
                    if(compare&&f.Model=="MET Norway"&&k==Rain)h=map.GetValueOrDefault(cols[i].Time!.Value.AddHours(-1));
                    return Value(f,h,k);
                }
                if(Key=="风险"){RiskRows(f,At);return;}
                if(compare&&P.modes.SelectedIndex!=0){
                    object? Get(int i)=>Read(i,field);
                    series.Add(Get);overlay.Add((f.Model,Get));
                    rows.Add(new(field,f.Model+" · "+labels[field],Get,f.Model,field,Tip:ModelInfo(f)));
                    continue;
                }
                if(compare){
                    rows.Add(new("@"+f.Model,f.Model,i=>null,f.Model,Group:true,Tip:ModelInfo(f)));
                    if(P.ui.Fold.Contains(f.Model))continue;
                }
                foreach(var k in shown){
                    rows.Add(new(k,labels[k],i=>Read(i,k),compare?f.Model:"",Tip:ModelInfo(f),
                        Explain:i=>k=="sky"?$"{At(i)?.Sky}  WMO {At(i)?["weather_code"]}":k is Rain or Snow or "rain"?(f.Model=="MET Norway"&&!compare?"后一小时":"前一小时")+"原始值":k==Dir?"箭头指向气流吹去的方向，角度为来向":string.Join(" ",At(i)?.Supplement??[])));
                }
            }
            if(compare&&P.modes.SelectedIndex!=0){
                rows.Add(new("spread","最大差 · "+labels[field],i=>{
                    var x=series.Select(s=>s(i)).OfType<double>().ToArray();
                    return x.Length<2?null:x.Max()-x.Min();
                },Field:field));
                if(P.modes.SelectedIndex==2)rows.Insert(0,new("overlay","模型曲线 · "+labels[field],i=>null,Field:field));
            }
        }
        void RiskRows(Forecast f,Func<int,Hour?> at){
            var v=P.Limits;
            var specs=new (string key,string label,string k,string rule)[]{
                ("cold","低温",Temp,$"气温或体感 ≤ {v[2]} °C"),("heat","高温",Temp,$"≥ {v[3]} °C"),
                ("wind","强风",Wind,$"≥ {v[0]} m/s"),("gust","阵风",Gust,$"≥ {v[1]} m/s"),
                ("rain","强降水",Rain,$"≥ {v[4]} mm/h"),("snow","降雪",Snow,$"≥ {v[5]} cm/h"),
                ("fog","低能见度","visibility",$"< {v[6]} m"),("storm","对流可能","cape",$"CAPE ≥ {v[7]} J/kg 或雷暴"),
                ("uv","强紫外线","uv_index",$"≥ {v[8]}"),("ice","可能结冰",Temp,"≤ 1 °C 且有降水或冻雨"),
                ("div","模型分歧",Temp,$"模型温差 ≥ {v[9]} °C")};
            var spread=P.comparisons.Where(x=>x.Point.Key==f.Point.Key&&x.Point.Height==f.Point.Height).SelectMany(x=>x.Hours).GroupBy(h=>h.Utc).ToDictionary(g=>g.Key,g=>g.Select(h=>h[Temp]).OfType<double>().ToArray());
            var limits=P.Limits;
            var flags=cols.Select((_,i)=>at(i) is {} h?P.Risk(f,h):"").ToArray();
            foreach(var (key,label,k,rule) in specs){
                object? Read(int i){
                    if(at(i) is not {} h)return null;
                    if(f.Model is "集合 GFS" or "空气质量")return "?";
                    if(key=="div")return spread.TryGetValue(h.Utc,out var x)&&x.Length>1?x.Max()-x.Min()>=limits[9]?"!":"·":"?";
                    bool hit=key switch{"wind"=>h[Wind]>=limits[0],"gust"=>h[Gust]>=limits[1],_=>flags[i].Contains(label)};
                    return hit?"!":h[k]==null||key=="ice"&&h[Rain]==null||key=="cold"&&h[Feel]==null?"?":"·";
                }
                rows.Add(new(key,label,Read,Tip:$"本地规则 · {P.opt.Risk} · {rule}\n{ModelInfo(f)}",
                    Explain:i=>at(i) is {} h?$"{labels[k]} {h[k]}  体感 {h[Feel]}  降水 {h[Rain]}  WMO {h["weather_code"]}\n模型气温 {string.Join(", ",spread.GetValueOrDefault(h.Utc)??[])}\n! 触发  · 未触发  ? 资料不足  — 缺测，非官方预警": "缺测"));
            }
            ArrangeFields();
        }
    }
}
