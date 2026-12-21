using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Diagnostics;
using System.Text.Json;
using HikingGuide.Infrastructure.Elevation;
using HikingGuide.Core.Geometry;
using SkiaSharp;

namespace HikingGuide.App;
public partial class DemDatabaseWindow
{
    internal static float[] DecodeTile(byte[] bytes,int n){
        if(bytes.Length<32||bytes.Length>4000000||(n==512?
            !bytes.AsSpan(0,4).SequenceEqual("RIFF"u8)||!bytes.AsSpan(8,8).SequenceEqual("WEBPVP8L"u8):
            !bytes.AsSpan(1,3).SequenceEqual("PNG"u8)||bytes[24]!=8||bytes[25] is not (2 or 6)))throw new InvalidDataException("非有效无损 Terrarium 瓦片");
        using var codec=SKCodec.Create(new MemoryStream(bytes));
        if(codec==null||codec.Info.Width!=n||codec.Info.Height!=n)throw new InvalidDataException("图像尺寸异常");
        using var bmp=new SKBitmap(new SKImageInfo(n,n,SKColorType.Rgba8888,SKAlphaType.Unpremul));
        if(codec.GetPixels(bmp.Info,bmp.GetPixels())!=SKCodecResult.Success)throw new InvalidDataException("瓦片损坏");
        var rgba=bmp.GetPixelSpan();var result=new float[n*n];var any=false;
        for(int i=0;i<result.Length;i++){
            int j=i*4;var h=OnlineDem.Decode(rgba[j],rgba[j+1],rgba[j+2]);
            if(rgba[j+3]==0||h is < -12000 or > 10000)result[i]=float.NaN;
            else{result[i]=(float)h;any=true;}
        }
        if(!any)throw new InvalidDataException("整块缺测");return result;
    }
    OnlineDem Engine=>_catalog.Online!;
    internal readonly TabControl pages=new();
    readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap,Margin=new(8)};
    readonly TextBlock progress=new(){TextWrapping=TextWrapping.Wrap,Margin=new(8)};
    readonly ComboBox source=new(){ItemsSource=new[]{"Mapterhorn","AWS Terrain Tiles"},SelectedIndex=0,MinWidth=145};
    readonly TextBox bounds=new(){Width=285,Text="113.25,23.12,113.27,23.14"};
    Guid Id=>source.SelectedIndex==0?OnlineDem.Map:OnlineDem.Aws;
    CancellationTokenSource? job;
    string Journal=>Path.Combine(Engine.Cache,"pending.json");
    string QueueFolder=>Path.Combine(Engine.Cache,"queue");
    string[] Waiting()=>Directory.Exists(QueueFolder)?Directory.GetFiles(QueueFolder,"*.json").Where(f=>long.TryParse(Path.GetFileNameWithoutExtension(f),out _)).Order().ToArray():[];
    readonly ListBox jobs=new(){MaxHeight=100,MinHeight=28,Margin=new(5)};
    void RefreshJobs(){
        var list=new List<string>();
        foreach(var path in new[]{Journal}.Concat(Waiting()).Where(File.Exists)){
            try{
                var tiles=JsonSerializer.Deserialize<OnlineDem.Tile[]>(File.ReadAllBytes(path))!;
                var t=tiles.First();
                list.Add($"{(path==Journal?(job==null?"待继续":"执行中"):"排队")} · {OnlineDem.Name(t.Id)} · Z{t.Z} · X {tiles.Min(k=>k.X)}–{tiles.Max(k=>k.X)} · Y {tiles.Min(k=>k.Y)}–{tiles.Max(k=>k.Y)} · {tiles.Length} 块");
            }catch{list.Add("任务数据异常");}
        }
        jobs.ItemsSource=list;jobs.SelectedIndex=list.Count>0?0:-1;
    }
    void Promote(){
        if(!File.Exists(Journal)&&Waiting().FirstOrDefault() is {} next)File.Move(next,Journal);
    }
    async Task CopyCache(string to){
        if(job!=null||File.Exists(Journal)||Waiting().Length!=0)throw new IOException("请先完成现有任务");
        if(!Path.IsPathFullyQualified(to)||!Directory.Exists(to)||to.StartsWith(@"\\"))throw new IOException("请选择现有本地目录");
        string target=Path.Combine(to,"EasyHiking-Terrarium-v1");
        if(Directory.Exists(target))throw new IOException("目标已有缓存目录，请选择空目录");
        if(MessageBox.Show(this,"将复制现有高程瓦片并切换目录。原文件保留。","迁移确认",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        await Transfer(to,target);
    }
    bool transferring;
    static long Allocation(long length)=>checked(((length+4095)/4096)*4096);
    static void RequireSpace(string path,long required){
        if(new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace<required+1048576)
            throw new IOException("目标磁盘可用空间不足，请释放空间后重试");
    }
    async Task Transfer(string to,string target,Action<int>? checkpoint=null){
        if(job!=null||File.Exists(Journal)||Waiting().Length!=0)throw new IOException("请先完成现有任务");
        if(Path.GetFullPath(target).StartsWith(Path.GetFullPath(Engine.Cache)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new IOException("目标不能位于原缓存目录内");
        var before=Engine.Policy;
        var temp=target+"."+Guid.NewGuid()+".partial";
        job=new();var ct=job.Token;
        transferring=true;
        var source=Engine.Cache;
        IProgress<string> notify=new Progress<string>(text=>{if(transferring)progress.Text=text;});
        try{
            var count=await Task.Run(()=>{
                var files=Engine.Files(true).Concat(Engine.Files(false)).ToArray();
                long bytesNeeded=0;
                foreach(var f in files){
                    ct.ThrowIfCancellationRequested();
                    bytesNeeded=checked(bytesNeeded+Allocation(f.Length));
                    foreach(var ext in new[]{".etag",".expires"}){
                        var side=new FileInfo(f.FullName+ext);
                        if(side.Exists)bytesNeeded=checked(bytesNeeded+Allocation(side.Length));
                    }
                }
                RequireSpace(target,bytesNeeded);
                Directory.CreateDirectory(temp);int copied=0;
                foreach(var f in files){
                    var keep=f.Directory!.Name=="offline";
                    ct.ThrowIfCancellationRequested();
                    var dest=Path.Combine(temp,keep?"offline":"temporary",f.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    if(f.Length>4000000)throw new InvalidDataException("缓存文件长度异常");
                    var bytes=File.ReadAllBytes(f.FullName);
                    DecodeTile(bytes,f.Extension==".png"?256:512);
                    File.WriteAllBytes(dest,bytes);
                    File.SetLastWriteTimeUtc(dest,f.LastWriteTimeUtc);
                    if(!File.ReadAllBytes(dest).SequenceEqual(bytes))throw new IOException("复制校验失败");
                    foreach(var ext in new[]{".etag",".expires"})if(File.Exists(f.FullName+ext))File.Copy(f.FullName+ext,dest+ext);
                    copied++;
                    checkpoint?.Invoke(copied);
                    if(copied%16==0||copied==files.Length)notify.Report($"正在复制并校验 {copied}/{files.Length} 块");
                }
                return copied;
            });
            ct.ThrowIfCancellationRequested();
            if(Engine.Policy!=before||Engine.Cache!=source||File.Exists(Journal)||Waiting().Length>0)throw new IOException("设置或下载队列已改变，未切换目录");
            Directory.Move(temp,target);
            try{Engine.Save(before with{Folder=to});}
            catch{Directory.Move(target,temp);throw;}
            DatabasesChanged?.Invoke(this,EventArgs.Empty);
            progress.Text=$"已校验并切换 {count} 块 · {target}";
        }catch(OperationCanceledException){
            progress.Text="迁移已取消，原缓存仍在使用。";return;
        }catch(IOException ex)when((ex.HResult&65535) is 39 or 112){
            throw new IOException("迁移时磁盘空间不足，原缓存仍在使用。",ex);
        }finally{
            transferring=false;job.Dispose();job=null;
            // Only discard the private staging folder created for this transaction.
            try{if(Directory.Exists(temp))Directory.Delete(temp,true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
    static TextBox Field(object value,int width=70)=>new(){Text=value.ToString(),Width=width};
    static CheckBox Flag(string text,bool value)=>new(){Content=text,IsChecked=value};
    static void Line(Panel p,params object[] children){
        var bar=new WrapPanel{Margin=new(2)};
        foreach(var x in children){
            var e=x as FrameworkElement??new TextBlock{Text=x.ToString(),TextWrapping=TextWrapping.Wrap};
            e.Margin=new(4);e.VerticalAlignment=VerticalAlignment.Center;bar.Children.Add(e);
        }
        p.Children.Add(bar);
    }
    static Button ActionButton(string title,TextBlock output,Func<Task> run){
        var b=new Button{Content=title,Padding=new(8,3,8,3)};
        b.Click+=async(_,_)=>{b.IsEnabled=false;try{await run();}catch(OperationCanceledException){output.Text="已暂停，可继续";}catch(Exception ex){output.Text=ex.Message;}finally{b.IsEnabled=true;}};
        return b;
    }
    void SetupOnline(){
        var local=(UIElement)Content;Content=null;
        pages.Items.Add(new TabItem{Header="本地高程数据库",Content=local});
        Content=pages;
        StackPanel Page(string name){
            var stack=new StackPanel{Margin=new(10)};
            pages.Items.Add(new TabItem{Header=name,Content=new ScrollViewer{Content=stack,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}});
            return stack;
        }
        var page=Page("在线高程数据库");var down=Page("下载与缓存");
        var p=Engine.Policy;
        var map=Flag("Mapterhorn",p.Map);var aws=Flag("AWS Terrain Tiles",p.Aws);
        var first=Flag("AWS 优先",p.AwsFirst);var off=Flag("完全离线",p.Offline);
        var fetch=Flag("允许按需联网",p.Fetch);var nearest=Flag("最近邻（默认双线性）",p.Nearest);
        var fallback=Flag("指定来源缺测时允许回退",p.Fallback);
        var mirror=Flag("AWS 备用地址",p.Mirror);
        var mode=new ComboBox{ItemsSource=new[]{"本地优先，在线补充","在线优先，本地补充","仅本地及离线数据","仅在线来源及缓存"},SelectedIndex=p.Mode};
        var mz=Field(p.MapZ,40);var az=Field(p.AwsZ,40);var capacity=Field(p.LimitMb);
        var custom=Field(p.Folder,330);
        Button B(string label,Action f)=>ActionButton(label,status,()=>{f();return Task.CompletedTask;});
        void Apply(){
            if(job!=null)throw new IOException("请先暂停下载");
            if(custom.Text.Trim()!=Engine.Policy.Folder&&(File.Exists(Journal)||Waiting().Length>0))throw new IOException("请先完成待下载任务");
            Engine.Save(new(map.IsChecked==true,aws.IsChecked==true,first.IsChecked==true,mode.SelectedIndex,off.IsChecked==true,fetch.IsChecked==true,int.Parse(mz.Text),int.Parse(az.Text),int.Parse(capacity.Text),nearest.IsChecked==true,fallback.IsChecked==true,mirror.IsChecked==true,custom.Text.Trim()));
            RefreshJobs();DatabasesChanged?.Invoke(this,EventArgs.Empty);status.Text="已保存。使用自动高程可按策略补充缺测。";
        }
        Line(page,"来源及采样层级上限  ·  地形按视图自动降级，单点用所设层级");
        Line(page,map,"Z 0–12",mz,"512 × 512 无损 WebP",OnlineDem.Url(OnlineDem.Map));
        Line(page,aws,"Z 0–15",az,"256 × 256 PNG",OnlineDem.Url(OnlineDem.Aws));
        Line(page,mode,first,off,fetch,mirror);
        mirror.ToolTip=OnlineDem.MirrorUrl;
        Line(page,nearest,fallback,B("保存设置",Apply),B("恢复默认",()=>{
            map.IsChecked=aws.IsChecked=fetch.IsChecked=true;mirror.IsChecked=first.IsChecked=off.IsChecked=nearest.IsChecked=fallback.IsChecked=false;
            mode.SelectedIndex=0;mz.Text="12";az.Text="13";capacity.Text="5120";custom.Text="";Apply();
        }));
        Line(page,"Terrarium · XYZ · ±85.0511° · 米。多源垂直基准未统一，像素间距不代表测量精度。精确分析请指定单库并关闭回退。");
        var lon=Field("113.26",95);var lat=Field("23.13",95);
        Line(page,"经度",lon,"纬度",lat,ActionButton("测试高程与对比",status,async()=>{Apply();await Compare(double.Parse(lat.Text),double.Parse(lon.Text),false);}),
            ActionButton("测试连接",status,async()=>{Apply();await Compare(double.Parse(lat.Text),double.Parse(lon.Text),true);}));
        Line(page,"来源与许可 · 2026-12-18",B("Mapterhorn",()=>Open("https://mapterhorn.com/attribution/")),B("Mapzen / Tilezen",()=>Open("https://github.com/tilezen/joerd/blob/master/docs/attribution.md")));
        var exportStop=new CancellationTokenSource();
        Closed+=(_,_)=>exportStop.Cancel();
        Line(page,ActionButton("导出选中轨迹双源对比 CSV",status,async()=>{
            var vm=(ViewModels.MainViewModel)Owner.DataContext;
            var project=vm.MapContextProject??throw new IOException("请先打开项目");
            var track=vm.PrimarySelectedTrack??throw new IOException("请在项目中选中一条轨迹");
            if(!Engine.Policy.Map||!Engine.Policy.Aws)throw new IOException("请先启用并保存两个在线来源");
            var save=new Microsoft.Win32.SaveFileDialog{Filter="CSV|*.csv",FileName="双源高程对比.csv"};
            if(save.ShowDialog(this)!=true)return;
            var snapshot=ElevationAnalysisCoordinator.ForTrack(project,track);
            var data=ElevationAnalysisCoordinator.Snapshot(project,snapshot);
            status.Text="正在按相同的轨迹采样位置计算…";
            var stop=exportStop=new();
            var report=await Task.Run(()=>CompareRoute((App)System.Windows.Application.Current,data,save.FileName,stop.Token));
            status.Text=report;
        }),B("停止对比",()=>exportStop.Cancel()),"每 10 m 采样，空值为缺测。差值不代表测量误差。");
        page.Children.Add(status);
        Button D(string title,Func<Task> f)=>ActionButton(title,progress,f);
        Line(down,"永久离线",source,"单侧缓冲 km",buffer);
        Line(down,"西、南、东、北",bounds,D("当前视野",()=>{
            if(Services.DemTerrainTiles.CurrentBounds is {} v)bounds.Text=string.Join(",",v.Select(x=>x.ToString("F6",System.Globalization.CultureInfo.InvariantCulture)));
            else throw new IOException("请先移动地图");return Task.CompletedTask;}));
        down.Children.Add(jobs);RefreshJobs();
        Line(down,D("矩形下载",()=>Plan(0)),D("选中轨迹",()=>Plan(1)),D("项目全部轨迹",()=>Plan(2)),D("攻略主轨迹",()=>Plan(3)),
            D("暂停",()=>{job?.Cancel();return Task.CompletedTask;}),D("继续 / 重试",()=>Run(null)),D("取消任务",()=>{
                if(job!=null)throw new IOException("请先暂停");
                if(MessageBox.Show(this,"取消待下载任务？保留已下载数据。","确认",MessageBoxButton.YesNo)==MessageBoxResult.Yes){var index=jobs.SelectedIndex;var paths=new[]{Journal}.Concat(Waiting()).Where(File.Exists).ToArray();if(index>=0&&index<paths.Length){File.Delete(paths[index]);Promote();RefreshJobs();}progress.Text="任务已取消";}return Task.CompletedTask;}));
        Line(down,usePackage,"超过 64 块自动使用区域包，上限 2048 块。AWS 上限 64 块。",B("Mapterhorn PMTiles",()=>Open("https://download.mapterhorn.com/")));
        Line(down,"缓存根目录（留空默认）",custom,D("浏览",()=>{var dlg=new Microsoft.Win32.OpenFolderDialog();if(dlg.ShowDialog(this)==true)custom.Text=dlg.FolderName;return Task.CompletedTask;}),"临时上限 MB",capacity,D("保存",()=>{Apply();return Stats(false);}));
        Line(down,D("复制并切换目录",()=>CopyCache(custom.Text.Trim())),D("容量统计",()=>Stats(false)),D("检查完整性",()=>Stats(true)),D("清空临时",async()=>{
            if(job!=null)throw new IOException("请先暂停");if(MessageBox.Show(this,"清空两个来源临时高程瓦片？","确认",MessageBoxButton.YesNo)==MessageBoxResult.Yes){await Task.Run(()=>Engine.Trim(true));await Stats(false);}}),
            D("删除所选源离线数据",async()=>{
                if(job!=null)throw new IOException("请先暂停");
                var id=Id;var files=Engine.Files(true).Where(x=>x.Name.EndsWith(OnlineDem.Ext(id))).ToArray();
                if(MessageBox.Show(this,$"删除 {OnlineDem.Name(id)} 全部永久离线数据 {files.Length} 块，共 {files.Sum(x=>x.Length)/1048576d:F2} MB？","确认",MessageBoxButton.YesNo)==MessageBoxResult.Yes){
                    foreach(var f in files)File.Delete(f.FullName);Engine.ClearMemory();await Stats(false);}
            }));
        down.Children.Add(progress);progress.Text=Engine.Cache+(File.Exists(Journal)?" · 有未完成任务，点击继续":"");
        Closed+=(_,_)=>job?.Cancel();
    }
    static void Open(string url)=>Process.Start(new ProcessStartInfo(url){UseShellExecute=true});
    readonly CheckBox usePackage=Flag("Mapterhorn 区域包提取",false);
    readonly TextBox buffer=Field(3,45);
    internal async Task Compare(double lat,double lon,bool refresh){
        status.Text="检测中…";var c=new GeoCoordinate(lat,lon);c.Validate();
        var app=(App)System.Windows.Application.Current;
        status.Text=await Task.Run(async()=>{
            var lines=new List<string>{$"{lon}, {lat} · {DateTime.Now:g}"};
            foreach(var id in Engine.Order){
                var sw=Stopwatch.StartNew();var z=Engine.Level(id);var (x,y)=OnlineDem.XY(lat,lon,z);
                var label=$"{OnlineDem.Name(id)} {z}/{(int)x%(1<<z)}/{Math.Clamp((int)y,0,(1<<z)-1)}";
                try{
                    if(!Engine.Enabled(id)){lines.Add(label+" 已停用");continue;}
                    var grid=new OnlineDem.Grid(Engine,id,z,default);
                    if(refresh)await Engine.Read(new(id,z,(int)x%(1<<z),Math.Clamp((int)y,0,(1<<z)-1)),true,default,true);
                    var h=grid.At(c);lines.Add($"{label}  {(h.HasValue?$"{h:F2} m":"缺测")} · {sw.ElapsedMilliseconds} ms · {(refresh||grid.Downloaded?"联网":"缓存")}");
                }catch(Exception e){lines.Add(label+" "+e.Message);}
            }
            foreach(var db in _catalog.Databases){
                var r=app.DemProvider?.SampleDetailed(db.Id,c);
                lines.Add(db.Name+" "+(r?.ElevationMeters is {} h?$"{h:F2} m":"无覆盖")+" "+db.VerticalDatumName);
            }
            return string.Join("\n",lines);
        });
    }
    internal Task CheckStats()=>Stats(true);
    internal static async Task<string> CompareRoute(App app,HikingGuide.Core.Elevation.ElevationTargetDescriptor data,string path,CancellationToken token){
        if(!path.EndsWith(".csv",StringComparison.OrdinalIgnoreCase))throw new IOException("请选择 CSV 文件");
        var o=app.DemCatalog.Online!;
        var engine=new HikingGuide.Core.Elevation.StandardElevationAnalysisV1();
        var policy=o.Policy;
        if(policy.Fallback)throw new IOException("为保证两列来源独立，请先关闭指定来源回退并保存");
        async Task<HikingGuide.Core.Elevation.ElevationAnalysisResult> Sample(Guid id){
            var provider=app.DemProvider!.ForSeries(id,data.GeometryParts.SelectMany(x=>x.Points).Select(x=>x.Coordinate),token);
            return await engine.AnalyzeAsync(data,new(HikingGuide.Core.Elevation.ElevationSourceType.Dem,id,OnlineDem.Name(id),app.DemCatalog.Get(id).Fingerprint),new(),provider,cancellationToken:token);
        }
        var m=await Sample(OnlineDem.Map);var a=await Sample(OnlineDem.Aws);
        var text=new System.Text.StringBuilder("距离m,纬度,经度,Mapterhorn原始m,AWS原始m,Mapterhorn平滑m,AWS平滑m,平滑差值Mapterhorn减AWS米,垂直基准未统一 https://mapterhorn.com/attribution/ https://github.com/tilezen/joerd/blob/master/docs/attribution.md").AppendLine();
        int common=0;
        foreach(var (x,y) in m.Series.Zip(a.Series)){
            token.ThrowIfCancellationRequested();
            if(x.DistanceMeters!=y.DistanceMeters||x.Coordinate!=y.Coordinate)throw new IOException("采样坐标不一致");
            var delta=x.ProcessedElevationMeters-y.ProcessedElevationMeters;if(delta!=null)common++;
            text.AppendLine(FormattableString.Invariant($"{x.DistanceMeters:F2},{x.Coordinate.Latitude:F7},{x.Coordinate.Longitude:F7},{x.RawElevationMeters:F3},{y.RawElevationMeters:F3},{x.ProcessedElevationMeters:F3},{y.ProcessedElevationMeters:F3},{delta:F3}"));
        }
        if(policy!=o.Policy)throw new IOException("设置已变动，请重新对比");
        if(common==0)throw new IOException("两库无共同有效采样位置");
        OnlineDem.Write(path,System.Text.Encoding.UTF8.GetBytes("\ufeff"+text));
        return $"已导出 {m.Series.Count} 个位置，共同有效 {common} 个。";
    }
    async Task Stats(bool verify){
        progress.Text=await Task.Run(()=>{
            var list=new List<string>{Engine.Cache};
            foreach(var keep in new[]{false,true})foreach(var g in Engine.Files(keep).GroupBy(f=>f.Extension)){
                var id=g.Key==".png"?OnlineDem.Aws:OnlineDem.Map;int bad=0;
                if(verify)foreach(var f in g)try{DecodeTile(File.ReadAllBytes(f.FullName),OnlineDem.Size(id));}catch{bad++;}
                list.Add($"{OnlineDem.Name(id)} {(keep?"永久":"临时")} {g.Count()} 块 {g.Sum(f=>f.Length)/1048576d:F2} MB"+(verify?$" · 异常 {bad}":""));
            }
            return string.Join("\n",list);
        });
    }
    internal async Task CheckQueue(OnlineDem.Tile sample){
        var path=Path.Combine(QueueFolder,$"{DateTime.UtcNow.Ticks}.json");
        OnlineDem.Write(path,JsonSerializer.SerializeToUtf8Bytes(new[]{sample}));
        await Run([sample]);
        if(File.Exists(Journal)||File.Exists(path))throw new IOException("queue");
    }
    async Task Plan(int kind){
        if(transferring)throw new IOException("正在迁移高程缓存，请完成后再下载");
        if(Engine.Policy.Offline||Engine.Policy.Mode==2||!Engine.Enabled(Id))throw new IOException("请检查来源启用状态及离线设置");
        var id=Id;var z=Engine.Level(id);var tiles=new HashSet<OnlineDem.Tile>();var n=1<<z;
        void Box(double w,double s,double e,double north){
            var a=OnlineDem.XY(north,w,z);var b=OnlineDem.XY(s,e,z);var pad=.5/OnlineDem.Size(id);
            if(w>e||north<s)throw new ArgumentException("请检查范围，跨日期线请分开下载");
            for(int x=(int)Math.Floor(a.X-pad);x<=b.X+pad;x++)for(int y=Math.Max(0,(int)(a.Y-pad));y<=Math.Min(n-1,b.Y+pad);y++){
                tiles.Add(new(id,z,(x+n)%n,y));if(tiles.Count>(id==OnlineDem.Map?2048:64))throw new IOException("区域过大，请缩小范围");
            }
        }
        if(kind==0){
            var v=bounds.Text.Split(',', '，').Select(x=>double.Parse(x,System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            if(v.Length!=4)throw new ArgumentException("请填写西南东北四个坐标");Box(v[0],v[1],v[2],v[3]);
        }else{
            var vm=(ViewModels.MainViewModel)Owner.DataContext;var project=vm.MapContextProject??throw new IOException("请先打开项目");
            var dy=double.Parse(buffer.Text)/110;if(!(dy>0&&dy<=1))throw new IOException("请填写有效单侧缓冲");
            var tracks=kind==1?vm.SelectedTracks():project.Tracks.Where(t=>kind==2||t.Id==project.MainGuideTrackId).ToArray();
            foreach(var segment in tracks.SelectMany(t=>t.Segments)){
                GeoCoordinate? prev=null;
                foreach(var point in segment.Points){
                    var p=new GeoCoordinate(point.Latitude,point.Longitude);var q=prev??p;prev=p;
                    var dx=dy/Math.Cos(Math.Max(Math.Abs(q.Latitude),Math.Abs(p.Latitude))*Math.PI/180);
                    Box(Math.Min(p.Longitude,q.Longitude)-dx,Math.Min(p.Latitude,q.Latitude)-dy,Math.Max(p.Longitude,q.Longitude)+dx,Math.Max(p.Latitude,q.Latitude)+dy);
                }
            }
        }
        if(tiles.Count==0)throw new IOException("没有选定轨迹");
        var cached=tiles.Count(t=>File.Exists(Engine.PathOf(t,false))||File.Exists(Engine.PathOf(t,true)));
        var free=new DriveInfo(Path.GetPathRoot(Engine.Cache)!).AvailableFreeSpace;
        var spacing=40075016.69/OnlineDem.Size(id)/n/Math.Cosh(Math.PI*(1-2*(tiles.Average(t=>t.Y)+.5)/n));
        var info=$"{OnlineDem.Name(id)} · Z{z} · 约 {spacing:F1} m/像素\n{(kind==0?bounds.Text:"轨迹分段包围盒，单侧 "+buffer.Text+" km")}\n{tiles.Count} 块，已有 {cached} 块，预计新增 {(tiles.Count-cached)*(id==OnlineDem.Map?.4:.15):F2} MB，磁盘剩余 {free/1048576} MB";
        if(MessageBox.Show(this,info,"确认永久下载",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        if(job!=null||File.Exists(Journal)||Waiting().Length>0){
            OnlineDem.Write(Path.Combine(QueueFolder,$"{DateTime.UtcNow.Ticks}.json"),JsonSerializer.SerializeToUtf8Bytes(tiles));
            RefreshJobs();return;
        }
        await Run(tiles.ToArray());
    }
    async Task Run(OnlineDem.Tile[]? items,Action<int>? checkpoint=null){
        if(job!=null)throw new IOException("任务进行中");
        if(Engine.Policy.Offline||Engine.Policy.Mode==2)throw new IOException("当前为离线模式");
        Promote();
        if(items==null&&!File.Exists(Journal))throw new IOException("没有待继续任务");
        bool resume=items==null;
        items??=JsonSerializer.Deserialize<OnlineDem.Tile[]>(File.ReadAllBytes(Journal))!;
        if(items.Length is <1 or >2048||items.Length>64&&items.Any(t=>t.Id!=OnlineDem.Map)||items.Any(t=>!OnlineDem.Remote(t.Id)||!Engine.Enabled(t.Id)||t.Z<0||t.Z>(t.Id==OnlineDem.Map?12:15)||t.X<0||t.Y<0||Math.Max(t.X,t.Y)>=(1<<t.Z)))throw new IOException("任务无效或来源已停用");
        if(!resume)OnlineDem.Write(Journal,JsonSerializer.SerializeToUtf8Bytes(items));
        job=new();RefreshJobs();
        var proceed=false;
        try{
            int done=0,failed=0;long size=0;var sw=Stopwatch.StartNew();string err="";
            var archive=new OnlineDem.Archive(Engine);
            var package=items.Length>64||usePackage.IsChecked==true;
            if(package&&items.All(t=>t.Id==OnlineDem.Map))items=await Task.Run(()=>archive.Plan(items));
            foreach(var t in items){
                job.Token.ThrowIfCancellationRequested();
                if(done%32==0&&!File.Exists(Engine.PathOf(t,true)))RequireSpace(Engine.Cache,0);
                try{await Task.Run(()=>package&&t.Id==OnlineDem.Map?archive.Pin(t,job.Token):Engine.Pin(t,job.Token));size+=new FileInfo(Engine.PathOf(t,true)).Length;done++;checkpoint?.Invoke(done);}
                catch(IOException ex)when((ex.HResult&65535) is 39 or 112){throw new IOException("磁盘空间不足，已保留任务，请释放空间后继续。",ex);}
                catch(Exception e)when(!job.IsCancellationRequested){failed++;err=e.Message;if(failed>=3)throw new IOException($"已完成 {done} 块，失败 {failed} 块，任务暂停。{err}");}
                progress.Text=$"{OnlineDem.Name(t.Id)} Z{t.Z} · 完成 {done}/{items.Length} · 失败 {failed} · {size/1048576d:F2} MB · {sw.Elapsed.TotalSeconds:F1} 秒 · {size/1024d/Math.Max(.1,sw.Elapsed.TotalSeconds):F0} KB/s {err}";
            }
            job.Token.ThrowIfCancellationRequested();
            if(failed>0)throw new IOException($"已完成 {done} 块，失败 {failed} 块，可继续重试。{err}");
            File.Delete(Journal);Promote();proceed=File.Exists(Journal);
        }finally{job.Dispose();job=null;RefreshJobs();}
        if(proceed&&IsVisible)await Run(null);
    }
}
