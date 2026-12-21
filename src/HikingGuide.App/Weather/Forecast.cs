using System.Net;
using System.Net.Http;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;
using HikingGuide.Core.Geometry;

namespace HikingGuide.App.Weather;

internal record Site(string Name,double Lat,double Lon,double? Height=null,string Origin="服务默认",Guid? Id=null,string? Zone=null)
{
    public override string ToString()=>Name;
    public string Key=>FormattableString.Invariant($"{Lat:F5},{Lon:F5}");
}
internal record Hour(DateTimeOffset Utc,Dictionary<string,double> Values,string? Symbol=null)
{
    public List<string> Supplement {get;init;}=[];
    public double? this[string key]=>Values.TryGetValue(key,out var x)?x:null;
    static string SkyName(string code){
        var s=code.Split('_')[0].ToLowerInvariant();
        if(!s.Any(char.IsAsciiLetter))return code;
        if(s.Contains("thunder"))return s.Contains("snow")?"雷阵雪":"雷阵雨";
        if(s.Contains("sleet"))return "雨夹雪";
        var amount=s.StartsWith("heavy")?"大":s.StartsWith("light")?"小":"";
        if(s.Contains("snow"))return s.Contains("showers")?"阵雪":amount+"雪";
        if(s.Contains("rain"))return s.Contains("showers")?"阵雨":amount+"雨";
        return s switch{"clearsky"=>"晴","fair"=>"大部晴","partlycloudy"=>"多云","cloudy"=>"阴","fog"=>"雾",_=>"未知"};
    }
    public string Sky=>Symbol is {Length:>0}?SkyName(Symbol):this["weather_code"] switch{
        null=>"",0=>"晴",1=>"大部晴",2=>"局部多云",3=>"阴",45 or 48=>"雾",56 or 57 or 66 or 67=>"冻雨",<=55=>"毛毛雨",<=67=>"雨",<=77=>"雪",<=82=>"阵雨",<=86=>"阵雪",_=>"雷暴"};
}
internal record Forecast(Site Point,string Model,TimeZoneInfo Zone,double? Elevation,string Grid,Snapshot Source,List<Hour> Hours,string Issued="")
{
    public DateTimeOffset Local(Hour h)=>TimeZoneInfo.ConvertTime(h.Utc,Zone);
}
internal record Snapshot(string Body,DateTimeOffset Fetched,DateTimeOffset Until,string? ETag,DateTimeOffset? Modified,string State="联网")
{
    public bool Old=>Until<=DateTimeOffset.UtcNow;
}
internal static class WeatherCache
{
    public static readonly string Root=Path.Combine(new Infrastructure.Projects.ApplicationDataPaths().RootDirectory,"Weather");
    static readonly HttpClient Client=new(){Timeout=TimeSpan.FromSeconds(18),MaxResponseContentBufferSize=16_000_000};
    static readonly SemaphoreSlim Gate=new(1);
    static readonly Dictionary<string,DateTimeOffset> Pause=[];
    static readonly Dictionary<string,int> Fail=[];
    internal static long Requests;
    static DateTimeOffset next;
    public static void Save<T>(string path,T value){
        Directory.CreateDirectory(Root);
        File.WriteAllText(path+".tmp",JsonSerializer.Serialize(value));
        File.Move(path+".tmp",path,true);
    }
    public static T? Read<T>(string path){
        try{return JsonSerializer.Deserialize<T>(File.ReadAllText(path));}
        catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException){return default;}
    }
    public static async Task<Snapshot> Get(string url,bool refresh,bool offline,CancellationToken token,string contact="",HttpClient? transport=null)
    {
        var uri=new Uri(url); var host=uri.Host;
        var file=Path.Combine(Root,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("v1:"+url)))+".raw");
        var start=DateTimeOffset.UtcNow;
        Interlocked.Increment(ref Requests);
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try{
            var old=await Task.Run(()=>Read<Snapshot>(file),token).ConfigureAwait(false);
            if(offline)return old is null?throw new IOException("本地没有匹配的天气快照"):old with{State="离线缓存"};
            if(old!=null&&!old.Old&&(!refresh||host=="api.met.no"||old.Fetched>=start.AddSeconds(-30)))return old with{State="缓存"};
            try{
                if(Pause.GetValueOrDefault(host)>start)throw new IOException("服务限流或连续失败，稍后再试");
                for(int i=0;i<2;i++){
                    var wait=next-DateTimeOffset.UtcNow;
                    if(wait>TimeSpan.Zero)await Task.Delay(wait,token).ConfigureAwait(false);
                    next=DateTimeOffset.UtcNow.AddMilliseconds(1300);
                    using var req=new HttpRequestMessage(HttpMethod.Get,uri);
                    req.Headers.Add("User-Agent","EasyHiking/2.1.0"+(contact.Length>0?" (https://github.com/gyleslee/EasyHiking; "+contact+")":""));
                    if(old?.ETag!=null)req.Headers.Add("If-None-Match",old.ETag);
                    req.Headers.IfModifiedSince=old?.Modified;
                    using var res=await (transport??Client).SendAsync(req,token).ConfigureAwait(false);
                    var now=DateTimeOffset.UtcNow;
                    if(res.StatusCode==HttpStatusCode.TooManyRequests||res.Headers.RetryAfter!=null){
                        Pause[host]=res.Headers.RetryAfter?.Date??now+(res.Headers.RetryAfter?.Delta??TimeSpan.FromMinutes(10));
                        throw new IOException("服务限流，暂停到 "+Pause[host].ToLocalTime());
                    }
                    if(i==0&&(int)res.StatusCode>=500){await Task.Delay(2000,token).ConfigureAwait(false);continue;}
                    bool same=res.StatusCode==HttpStatusCode.NotModified&&old!=null;
                    if(!same)res.EnsureSuccessStatusCode();
                    var body=same?old!.Body:await res.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                    using var parsed=JsonDocument.Parse(body);
                    var cc=res.Headers.CacheControl;
                    var expiry=cc?.NoCache==true?now:cc?.MaxAge is {} age?now+age:res.Content.Headers.Expires??now.AddMinutes(45);
                    var item=new Snapshot(body,same?old!.Fetched:now,expiry,res.Headers.ETag?.ToString()??(same?old?.ETag:null),res.Content.Headers.LastModified??(same?old?.Modified:null),same?"已校验":"联网");
                    Fail[host]=0;
                    if(cc?.NoStore!=true){
                        Save(file,item);
                        if(Random.Shared.Next(10)==0)foreach(var f in new DirectoryInfo(Root).GetFiles("*.raw").OrderByDescending(x=>x.LastWriteTimeUtc).Skip(400))f.Delete();
                    }
                    return item;
                }
                throw new IOException("天气服务未响应");
            }catch(Exception e)when(!token.IsCancellationRequested&&e is HttpRequestException or IOException or TaskCanceledException or JsonException){
                if((Fail[host]=Fail.GetValueOrDefault(host)+1)>=3&&Pause.GetValueOrDefault(host)<=start)Pause[host]=DateTimeOffset.UtcNow.AddMinutes(5);
                if(old!=null)return old with{State="请求失败，回退缓存 "+e.Message};
                throw;
            }
        }finally{Gate.Release();}
    }
}
internal static class Providers
{
    public static readonly Dictionary<string,string> Fields=new(){
        ["temperature_2m"]="气温 °C",["apparent_temperature"]="体感 °C",["wind_speed_10m"]="风速 m/s",["wind_gusts_10m"]="阵风 m/s",["wind_direction_10m"]="风向 °",["precipitation"]="降水 mm",["precipitation_probability"]="降水概率 %",["rain"]="雨 mm",["snowfall"]="新雪 cm",["snow_depth"]="积雪 m",["freezing_level_height"]="冰冻高度 m",["visibility"]="能见度 m",["relative_humidity_2m"]="湿度 %",["dew_point_2m"]="露点 °C",["surface_pressure"]="地面 hPa",["pressure_msl"]="海平面 hPa",["cloud_cover"]="云量 %",["cloud_cover_low"]="低云 %",["cloud_cover_mid"]="中云 %",["cloud_cover_high"]="高云 %",["cape"]="CAPE J/kg",["uv_index"]="紫外线指数",["weather_code"]="WMO",["european_aqi"]="欧洲 AQI",["pm2_5"]="PM2.5 μg/m³",["pm10"]="PM10 μg/m³",["p10"]="气温P10 °C",["p90"]="气温P90 °C",["members"]="气温成员数",["precipitation_p50"]="降水P50 mm",["precipitation_p90"]="降水P90 mm",["wet"]="降水≥0.1mm 成员占比 %",["wind_p50"]="风速P50 m/s",["wind_p90"]="风速P90 m/s",["snow_p90"]="新雪P90 cm"};
    public static readonly Dictionary<string,(string Id,int Days)> Models=new(){
        ["Best Match"]=("best_match",16),["ECMWF IFS"]=("ecmwf_ifs025",10),["ECMWF AIFS"]=("ecmwf_aifs025_single",10),["NOAA GFS"]=("gfs_seamless",16),["DWD ICON"]=("icon_seamless",7),["加拿大 GEM"]=("gem_seamless",7),["日本 JMA"]=("jma_seamless",7),["MET Norway"]=("",10),["集合 GFS"]=("gfs025",7),["空气质量"]=("",5)};
    public static double? Num(this JsonElement obj,string key)=>obj.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.Number?v.GetDouble():null;
    public static string Str(this JsonElement obj,string key)=>obj.TryGetProperty(key,out var v)?v.ToString():"";
    public static async Task<Site> Elevate(Site p,CancellationToken ct){
        if(p.Height!=null&&p.Origin!="轨迹")return p;
        var app=(App)System.Windows.Application.Current;
        var db=app.DemCatalog.Sources.FirstOrDefault(d=>d.Id==HikingGuide.Infrastructure.Elevation.OnlineDem.Auto);
        if(db!=null&&app.DemProvider is {} dem)try{
            var sample=await Task.Run(()=>dem.SampleDetailed(db.Id,new GeoCoordinate(p.Lat,p.Lon),ct),ct);var height=sample.ElevationMeters;
            if(height is double x&&double.IsFinite(x))return p with{Height=Math.Round(x),Origin="DEM "+app.DemCatalog.Get(sample.DemDatabaseId).Name};
        }catch(Exception)when(!ct.IsCancellationRequested){}
        return p;
    }
    public const string Basic="temperature_2m,wind_speed_10m,wind_direction_10m,wind_gusts_10m,precipitation,snowfall,relative_humidity_2m,cloud_cover,pressure_msl,weather_code";
    public static async Task<Forecast> Fetch(Site point,string model,bool force,bool offline,CancellationToken ct,string contact="",DateTime? from=null,DateTime? to=null){
        var p=point;
        var q=FormattableString.Invariant($"latitude={p.Lat:F5}&longitude={p.Lon:F5}&timezone=auto&timeformat=unixtime");
        var elev=p.Height.HasValue?"&elevation="+Math.Round(p.Height.Value).ToString(CultureInfo.InvariantCulture):"";
        async Task<Snapshot> Request(string url)=>await WeatherCache.Get(url,force,offline,ct);
        if(model=="MET Norway"){
            if(!System.Net.Mail.MailAddress.TryCreate(contact,out var addr)||addr.Address!=contact)throw new InvalidOperationException("设置中需填写可联系的真实邮箱，随 MET 请求发送。");
            var zone=p.Zone;
            if(string.IsNullOrEmpty(zone)){
                var tz=await Request("https://api.open-meteo.com/v1/forecast?"+q+"&forecast_days=1&hourly=temperature_2m");
                using var loc=JsonDocument.Parse(tz.Body);
                zone=loc.RootElement.Str("timezone");
            }
            var raw=await WeatherCache.Get(FormattableString.Invariant($"https://api.met.no/weatherapi/locationforecast/2.0/complete?lat={p.Lat:F4}&lon={p.Lon:F4}")+elev.Replace("elevation","altitude"),force,offline,ct,contact);
            using var met=JsonDocument.Parse(raw.Body);
            var root=met.RootElement;var prop=root.GetProperty("properties");var coords=root.GetProperty("geometry").GetProperty("coordinates");
            List<Hour> list=[];
            var keys=new Dictionary<string,string>{{"air_temperature","temperature_2m"},{"wind_speed","wind_speed_10m"},{"wind_from_direction","wind_direction_10m"},{"wind_speed_of_gust","wind_gusts_10m"},{"relative_humidity","relative_humidity_2m"},{"air_pressure_at_sea_level","pressure_msl"},{"cloud_area_fraction","cloud_cover"},{"dew_point_temperature","dew_point_2m"}};
            foreach(var step in prop.GetProperty("timeseries").EnumerateArray()){
                var data=step.GetProperty("data");var instant=data.GetProperty("instant").GetProperty("details");Dictionary<string,double> values=[];
                foreach(var (k,v) in keys)if(instant.Num(k) is double n)values[v]=n;
                string? sky=null;
                if(data.TryGetProperty("next_1_hours",out var h)){
                    sky=h.GetProperty("summary").Str("symbol_code");
                    if(h.GetProperty("details").Num("precipitation_amount") is double rain)values["precipitation"]=rain;
                }
                list.Add(new(step.GetProperty("time").GetDateTimeOffset(),values,sky));
            }
            return new(p,model,TimeZoneInfo.FindSystemTimeZoneById(zone),coords.GetArrayLength()>2?coords[2].GetDouble():null,$"{coords[1]}, {coords[0]}",raw,list,prop.GetProperty("meta").Str("updated_at"));
        }
        var (id,days)=Models.GetValueOrDefault(model);
        var url=from.HasValue?$"https://archive-api.open-meteo.com/v1/archive?{q}{elev}&start_date={from:yyyy-MM-dd}&end_date={to:yyyy-MM-dd}&wind_speed_unit=ms&hourly={Basic}":
            model=="空气质量"?$"https://air-quality-api.open-meteo.com/v1/air-quality?{q}&hourly=pm2_5,pm10,european_aqi":
            model=="集合 GFS"?$"https://ensemble-api.open-meteo.com/v1/ensemble?{q}&models={id}&forecast_days={days}&wind_speed_unit=ms&hourly=temperature_2m,precipitation,wind_speed_10m,snowfall":
            $"https://api.open-meteo.com/v1/forecast?{q}{elev}&models={id}&forecast_days={days}&wind_speed_unit=ms&hourly="+(model=="Best Match"?string.Join(',',Fields.Keys.Take(23)):Basic);
        var snap=await Request(url);
        using var doc=JsonDocument.Parse(snap.Body);
        var r=doc.RootElement;var table=r.GetProperty("hourly");
        var rows=table.GetProperty("time").EnumerateArray().Select(t=>new Hour(DateTimeOffset.FromUnixTimeSeconds(t.GetInt64()),new())).ToList();
        var members=new Dictionary<string,List<double>[]>();
        static double Quantile(List<double> sorted,double q){
            double idx=q*(sorted.Count-1);int left=(int)idx;
            return Math.Round(sorted[left]+(sorted[(int)Math.Ceiling(idx)]-sorted[left])*(idx-left),2);
        }
        foreach(var col in table.EnumerateObject()){
            int i=0;
            foreach(var val in col.Value.EnumerateArray()){
                if(val.ValueKind==JsonValueKind.Number&&i<rows.Count){
                    if(model=="集合 GFS"&&col.Name!="time"){
                        var name=col.Name.Split("_member")[0];
                        if(!members.TryGetValue(name,out var series))members[name]=series=rows.Select(_=>new List<double>()).ToArray();
                        series[i].Add(val.GetDouble());
                    }
                    else if(Fields.ContainsKey(col.Name))rows[i].Values[col.Name]=val.GetDouble();
                }
                i++;
            }
        }
        foreach(var (field,series) in members)for(int i=0;i<rows.Count;i++){
            var a=series[i];if(a.Count==0)continue;
            a.Sort();var v=rows[i].Values;
            switch(field){
                case "temperature_2m":
                    v["members"]=a.Count;v["temperature_2m"]=Quantile(a,.5);v["p10"]=Quantile(a,.1);v["p90"]=Quantile(a,.9);break;
                case "precipitation":
                    v["precipitation_p50"]=Quantile(a,.5);v["precipitation_p90"]=Quantile(a,.9);
                    v["wet"]=Math.Round(100d*a.Count(x=>x>=.1)/a.Count,1);break;
                case "wind_speed_10m":v["wind_p50"]=Quantile(a,.5);v["wind_p90"]=Quantile(a,.9);break;
                case "snowfall":v["snow_p90"]=Quantile(a,.9);break;
            }
        }
        if(rows.All(h=>h.Values.Count==0))throw new IOException("该模型或日期没有数据");
        return new(p,model,TimeZoneInfo.FindSystemTimeZoneById(r.Str("timezone")),r.Num("elevation"),$"{r.Str("latitude")}, {r.Str("longitude")}",snap,rows);
    }
}
