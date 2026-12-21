using System.IO;
using System.Net.Http;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;

namespace HikingGuide.App.Weather;

internal sealed partial class WeatherPanel
{
    const string Infrared="Himawari_AHI_Band13_Clean_Infrared";
    const string Terra="MODIS_Terra_CorrectedReflectance_TrueColor";
    const string GIBS="https://gibs.earthdata.nasa.gov/wmts/epsg3857/best/1.0.0/WMTSCapabilities.xml";
    const string Radar="https://api.rainviewer.com/public/weather-maps.json";
    static readonly HttpClient catalogClient=new(new HttpClientHandler{AutomaticDecompression=System.Net.DecompressionMethods.All}){Timeout=TimeSpan.FromSeconds(35)};
    internal record Frame(string Layer,string Time,string? RadarPath=null){
        public override string ToString()=>Time.Replace("T"," ").Replace("Z","")+" UTC";
        public string Caption=>(RadarPath!=null?"降水雷达":Layer==Infrared?"葵花红外":"Terra 日合成")+" "+this;
    }
    Window? layerWindow;
    readonly ComboBox frameList=new(){MinWidth=205};
    readonly ComboBox sourceKind=Choice(["葵花卫星 · 红外云图（亚太）","RainViewer · 降水雷达","Terra · 真彩色日合成"]);
    readonly Slider alpha=new(){Minimum=.1,Maximum=1,Value=.65,Width=210};
    readonly CheckBox above=new(){Content="置于标注上方"};
    readonly TextBlock message=new(){TextWrapping=TextWrapping.Wrap,MaxWidth=430};
    readonly DatePicker day=new(){SelectedDate=DateTime.UtcNow.Date.AddDays(-1),DisplayDateEnd=DateTime.UtcNow.Date};
    readonly ComboBox delay=Choice(["2 秒","5 秒","10 秒","20 秒"]);
    CancellationTokenSource? animation;
    bool playing;
    Button? play;
    static DateTimeOffset catalogAt;
    static XElement? catalog;

    static async Task<Frame[]> GetFrames(int kind,CancellationToken token){
        if(kind==1){
            var raw=await WeatherCache.Get(Radar,true,false,token);
            using var json=JsonDocument.Parse(raw.Body);
            return json.RootElement.GetProperty("radar").GetProperty("past").EnumerateArray()
                .Select(x=>new Frame("radar",DateTimeOffset.FromUnixTimeSeconds(x.GetProperty("time").GetInt64()).ToString("yyyy-MM-ddTHH:mm:ssZ",CultureInfo.InvariantCulture),x.Str("path"))).ToArray();
        }
        if(catalog==null||DateTimeOffset.UtcNow-catalogAt>TimeSpan.FromMinutes(8)){
            var text=await catalogClient.GetStringAsync(GIBS,token);
            catalog=await Task.Run(()=>XElement.Parse(text),token);catalogAt=DateTimeOffset.UtcNow;
        }
        XNamespace ns="http://www.opengis.net/wmts/1.0",ows="http://www.opengis.net/ows/1.1";
        var layer=kind==0?Infrared:Terra;
        var dim=catalog.Descendants(ns+"Layer").FirstOrDefault(x=>x.Element(ows+"Identifier")?.Value==layer)?.Element(ns+"Dimension")
            ??throw new IOException("卫星服务未列出该图层");
        var times=new SortedSet<string>(StringComparer.Ordinal);
        foreach(var v in dim.Elements(ns+"Value").Reverse()){
            string[] span=v.Value.Split('/');
            if(span.Length==1){times.Add(v.Value);continue;}
            if(span.Length!=3)continue;
            var first=DateTimeOffset.Parse(span[0],CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal);
            var last=DateTimeOffset.Parse(span[1],CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal);
            var step=System.Xml.XmlConvert.ToTimeSpan(span[2]);
            if(step<=TimeSpan.Zero)continue;
            for(var t=last;t>=first&&times.Count<12;t-=step)
                times.Add(t.UtcDateTime.ToString(kind==0?"yyyy-MM-ddTHH:mm:ssZ":"yyyy-MM-dd",CultureInfo.InvariantCulture));
            if(times.Count>=12)break;
        }
        return times.TakeLast(12).Select(t=>new Frame(layer,t)).ToArray();
    }
    void PauseFrames(){
        if(animation!=null){
            animation.Cancel();
            _=CancelPendingAsync();
        }
        playing=false;
        if(play!=null)play.Content="播放";
    }
    async Task CancelPendingAsync(){
        try{await host.WeatherMap.WeatherScript("cancelFrame");}catch(Exception ex){Info(ex.Message);}
    }
    async Task FrameWork(Func<CancellationToken,Task> action){
        PauseFrames();
        using var source=new CancellationTokenSource();
        animation=source;
        try{
            if(Offline)throw new IOException("离线模式不加载联网图层");
            await action(source.Token);
        }catch(Exception ex){
            if(animation==source)message.Text=source.IsCancellationRequested?"已暂停":ex.Message;
        }finally{
            if(animation==source){
                animation=null;playing=false;
                if(play!=null)play.Content="播放";
            }
        }
    }
    internal async Task LoadFrames(int kind,CancellationToken token){
        message.Text="查询服务可用时间…";
        var frames=await GetFrames(kind,token);
        token.ThrowIfCancellationRequested();
        if(frames.Length==0)throw new IOException("当前没有可用时次");
        frameList.ItemsSource=frames;frameList.SelectedIndex=frames.Length-1;
        if(kind==2)day.SelectedDate=DateTime.ParseExact(frames[^1].Time,"yyyy-MM-dd",CultureInfo.InvariantCulture);
    }
    sealed class EmptyFrameException(string time):IOException(time+" 无可用影像，已保留上一帧");
    internal async Task<string> DrawFrame(Frame f,CancellationToken token){
        token.ThrowIfCancellationRequested();
        if(Offline)throw new IOException("离线模式已暂停播放");
        var map=host.WeatherMap;
        var reply=await map.WeatherScript("cloud",new{layer=f.Layer,time=f.Time,radar=f.RadarPath,label=f.Caption,alpha=alpha.Value,top=above.IsChecked==true});
        for(int i=0;i<310;i++){
            token.ThrowIfCancellationRequested();
            if(reply=="null")throw new IOException("请先打开地图并等待加载");
            using var doc=JsonDocument.Parse(reply);var r=doc.RootElement;
            if(r.Str("state")=="ready"){
                message.Text=f.Caption+" · 已加载 "+r.Str("ok")+" 块"+(r.Num("content")==0?" · 未见回波或无覆盖":"");Info(message.Text);
                return reply;
            }
            if(r.Str("state")=="empty")throw new EmptyFrameException(f.Time);
            if(r.Str("state")!="loading")throw new IOException("未切换图层，保留上一帧。"+r.Str("error"));
            message.Text=f.Caption+" · 加载中 "+r.Str("ok");
            await Task.Delay(250,token);
            reply=await map.WeatherScript("progress");
        }
        throw new IOException("加载超时");
    }
    internal async Task Advance(int delta,CancellationToken token){
        if(frameList.Items.Count==0)await LoadFrames(sourceKind.SelectedIndex,token);
        int n=frameList.Items.Count;
        frameList.SelectedIndex=(frameList.SelectedIndex+delta+n)%n;
        if(frameList.SelectedItem is not Frame frame)throw new IOException("请选择时次");
        if(frame.Layer==Terra)day.SelectedDate=DateTime.ParseExact(frame.Time,"yyyy-MM-dd",CultureInfo.InvariantCulture);
        await DrawFrame(frame,token);
    }
    internal async Task Animate(CancellationToken token,Func<int,Task>? check=null){
        playing=true;if(play!=null)play.Content="暂停";
        if(frameList.Items.Count==0)await LoadFrames(sourceKind.SelectedIndex,token);
        if(frameList.Items.Count<2)throw new IOException("当前不足两个时次");
        int count=0,skipped=0;
        while(true){
            try{await Advance(1,token);skipped=0;}
            catch(EmptyFrameException ex)when(++skipped<frameList.Items.Count){message.Text=ex.Message;await Task.Delay(350,token);continue;}
            if(check!=null){await check(++count);if(count>=3)return;}
            await Task.Delay(TimeSpan.FromSeconds(new[]{2,5,10,20}[delay.SelectedIndex]),token);
        }
    }
    internal async Task TestFrames(string folder,Action<string> log){
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token=timeout.Token;
        var map=host.WeatherMap;
        foreach(int kind in new[]{0,1,2}){
            string key=new[]{"sat","radar","terra"}[kind];
            sourceKind.SelectedIndex=kind;
            await map.WeatherScript("weatherView",new{center=kind==1?new[]{10d,50d}:new[]{113.26,23.13},zoom=kind==1?3:5});
            await Task.Delay(1500,token);
            await map.CaptureWeather(Path.Combine(folder,key+"-0.png"));
            await LoadFrames(kind,token);
            log(key+" frames "+frameList.Items.Count+" latest "+frameList.SelectedItem);
            frameList.SelectedIndex=frameList.Items.Count-4;
            await Animate(token,async i=>{
                await Task.Delay(550,token);
                log(key+" "+await map.WeatherScript("progress"));
                await map.CaptureWeather(Path.Combine(folder,key+"-"+i+".png"));
            });
            log(await map.WeatherScript("cloud"));
            if(kind==1){
                await map.WeatherScript("weatherView",new{center=new[]{113.26,23.13},zoom=5});
                await Task.Delay(1000,token);
                await Advance(0,token);
                await Task.Delay(500,token);
                log("广州雷达 "+await map.WeatherScript("progress"));
                await map.CaptureWeather(Path.Combine(folder,"radar-gz.png"));
                await map.WeatherScript("cloud");
            }
        }
    }
    internal void Layers(){
        if(layerWindow!=null){layerWindow.WindowState=WindowState.Normal;layerWindow.Activate();return;}
        var p=new StackPanel{Margin=new(12)};
        var win=layerWindow=Dialog("气象图层与动画",p);
        var sources=Bar();var time=Bar();var controls=Bar();var options=Bar();var custom=Bar();
        Add(sources,sourceKind,Btn("加载最新帧",()=>_=FrameWork(async ct=>{await LoadFrames(sourceKind.SelectedIndex,ct);
            for(int i=0;i<frameList.Items.Count;i++){
                try{await Advance(i==0?0:-1,ct);if(i>0)message.Text+=" · 已回退 "+i+" 帧";break;}
                catch(EmptyFrameException)when(i+1<frameList.Items.Count){}
            }})));
        Add(time,frameList,Btn("显示所选",()=>_=FrameWork(ct=>Advance(0,ct))));
        play=Btn("播放",async ()=>{
            if(playing){PauseFrames();message.Text="已暂停";return;}
            await FrameWork(ct=>Animate(ct));
        });
        Add(controls,Btn("上一帧",()=>_=FrameWork(ct=>Advance(-1,ct))),Btn("下一帧",()=>_=FrameWork(ct=>Advance(1,ct))),play,"停留",delay,Btn("隐藏",async ()=>{
            PauseFrames();try{await host.WeatherMap.WeatherScript("cloud");message.Text="已隐藏";}catch(Exception ex){message.Text=ex.Message;}
        }));
        Add(options,"不透明度",alpha,above);
        Add(custom,"指定日期",day,Btn("加载日合成",()=>_=FrameWork(async ct=>{
            if(day.SelectedDate is {} d)await DrawFrame(new(Terra,d.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)),ct);
        })));
        custom.Visibility=sourceKind.SelectedIndex==2?Visibility.Visible:Visibility.Collapsed;
        void Change(object sender,SelectionChangedEventArgs args){
            PauseFrames();frameList.ItemsSource=null;custom.Visibility=sourceKind.SelectedIndex==2?Visibility.Visible:Visibility.Collapsed;
            message.Text="点击加载最新帧，或播放可用时段。";
        }
        sourceKind.SelectionChanged+=Change;
        Add(p,sources,time,custom,options,controls,message,"时间为 UTC。网络慢时等待新帧加载，未覆盖区域可能透明。","卫星影像由 NASA GIBS 提供。红外云图可查看夜间云系。","RainViewer 仅限个人、教育和小型社区用途。");
        win.Closed+=(_,_)=>{sourceKind.SelectionChanged-=Change;PauseFrames();foreach(var bar in new[]{sources,time,custom,options,controls})bar.Children.Clear();p.Children.Clear();layerWindow=null;};
        win.Show();
    }
}
