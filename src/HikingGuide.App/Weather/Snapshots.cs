using System.IO;
using System.Text.Json;

namespace HikingGuide.App.Weather;
internal sealed partial class WeatherPanel
{
    internal record Baseline(Site Point,string Model,string Zone,double? Height,string Grid,
        DateTimeOffset Fetched,DateTimeOffset Until,string Issued,List<Hour> Rows);
    static readonly string snapshotFile=Path.Combine(WeatherCache.Root,"baseline-v1.json");
    void Remember(){
        var f=active??throw new InvalidOperationException("请先在逐小时页查询天气");
        if(f.Model is "空气质量" or "集合 GFS")throw new InvalidOperationException("请先查询单个天气模型");
        WeatherCache.Save(snapshotFile,new Baseline(f.Point,f.Model,f.Zone.Id,f.Elevation,f.Grid,
            f.Source.Fetched,f.Source.Until,f.Issued,f.Hours));
        Info("已保存对照基准："+f.Point.Name+" "+f.Model+" · "+f.Source.Fetched.ToString("u"));
    }
    void Difference(){
        var old=WeatherCache.Read<Baseline>(snapshotFile)??throw new IOException("请先保存预报基准");
        var f=active??throw new InvalidOperationException("请先查询 "+old.Point.Name+" "+old.Model);
        if(old.Point.Key!=f.Point.Key||old.Point.Height!=f.Point.Height||old.Grid!=f.Grid||old.Zone!=f.Zone.Id||old.Model!=f.Model||old.Height!=f.Elevation)
            throw new IOException($"需相同地点、模型、海拔和网格。原基准 {old.Point.Name} {old.Point.Key} {old.Model} {old.Point.Height} m");
        var t=Table("快照变化","当地预报时间|#原气温 °C|#新气温 °C|#温差 °C|#原降水 mm|#新降水 mm|#原阵风 m/s|#新阵风 m/s|#原新雪 cm|#新新雪 cm|地点|模型|基准获取 UTC|对照获取 UTC|基准发布|对照发布|基准补充|对照补充");
        var earlier=old.Rows.ToDictionary(x=>x.Utc);
        foreach(var h in f.Hours){
            if(!earlier.TryGetValue(h.Utc,out var a))continue;
            t.Rows.Add(Stamp(f,h),a["temperature_2m"],h["temperature_2m"],h["temperature_2m"]-a["temperature_2m"],
                a["precipitation"],h["precipitation"],a["wind_gusts_10m"],h["wind_gusts_10m"],a["snowfall"],h["snowfall"],
                f.Point.Name,f.Model,old.Fetched.ToString("u"),f.Source.Fetched.ToString("u"),old.Issued,f.Issued,
                string.Join("、",a.Supplement),string.Join("、",h.Supplement));
        }
        baselinePoint=f;RefreshViews("快照变化");
        Info(old.Fetched==f.Source.Fetched?"同一次获取的数据，暂无新批次":$"已按 UTC 对齐 {t.Rows.Count} 个预报时次");
        details.Text=$"对照基准 · {old.Point.Name}\n{old.Model}\n{old.Point.Key}\n获取 {old.Fetched:u}\n有效至 {old.Until:u}\n\n仅比较重叠时次，基准快照不作为实时预报。";
    }
    internal void CheckBaseline(Forecast f){
        Remember();Difference();
        if(sheets["快照变化"].Rows.Count!=f.Hours.Count)throw new IOException("基准对齐异常");
    }
}
