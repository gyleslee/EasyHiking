using System.Data;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Text.Json;
using System.IO;
using System.Globalization;
using HikingGuide.Core.Models;
using HikingGuide.App.ViewModels;

namespace HikingGuide.App.Weather;

internal sealed class Options
{
    public List<Site> Favorites{get;set;}=[];
    public List<Site> Recent{get;set;}=[];
    public string Contact{get;set;}="gyleslee@gmail.com";
    public double Left{get;set;}=206;
    public double Right{get;set;}=245;
    public string Risk{get;set;}="普通山地";
    public string Limits{get;set;}="10,15,0,32,5,2,1000,1000,7,5";
    public bool Fill{get;set;}
    public string TripSource{get;set;}="跟随工具栏";
    public string Priority{get;set;}="Best Match,MET Norway";
    public string Compare{get;set;}="Best Match,ECMWF IFS,NOAA GFS,DWD ICON";
}
internal sealed partial class WeatherPanel:UserControl
{
    readonly MainWindow host;
    readonly MainViewModel vm;
    static readonly string config=Path.Combine(WeatherCache.Root,"panel.json");
    readonly Options opt=WeatherCache.Read<Options>(config)??new();
    readonly TextBox lat=Box("23.13",80),lon=Box("113.26",86),alt=Box("",56);
    readonly ComboBox models=Choice(["自动",..Providers.Models.Keys]),sets=Choice(["攻略节点","项目标注","关注","最近"]);
    readonly ListBox sites=new(){DisplayMemberPath="Name"};
    readonly CheckBox offline=new(){Content="离线"},auto=new(){Content="每小时刷新"};
    readonly TextBlock status=new(){Foreground=Brushes.DarkSlateBlue,TextTrimming=TextTrimming.CharacterEllipsis},details=new(){TextWrapping=TextWrapping.Wrap,Margin=new(6)},now=new(){FontWeight=FontWeights.Bold,Foreground=Brushes.Teal,Margin=new(3)};
    readonly TabControl tabs=new();
    readonly Slider timeline=new(){Minimum=0,TickFrequency=1,IsSnapToTickEnabled=true,MinWidth=90};
    readonly Dictionary<string,DataTable> sheets=[];
    readonly Dictionary<string,DataGrid> grids=[];
    readonly Grid body=new();
    readonly DatePicker from=new(){SelectedDate=DateTime.Today.AddYears(-1)},to=new(){SelectedDate=DateTime.Today.AddYears(-1).AddDays(6)},trip=new(){SelectedDate=DateTime.Today};
    readonly TextBox years=Box("1",36),interval=Box("5",42),speed=Box("3",36),camp=Box("12",36),depart=Box("08:00",55);
    readonly CheckBox sample=new(){Content="沿途采样"},waypoints=new(){Content="含标注"};
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromHours(1)};
    Site point=new("广州",23.13,113.26);

    Forecast? active;
    CancellationTokenSource? task;
    
    static TextBox Box(string text,double width)=>new(){Text=text,Width=width,VerticalContentAlignment=VerticalAlignment.Center};
    static ComboBox Choice(string[] list)=>new(){ItemsSource=list,SelectedIndex=0,VerticalContentAlignment=VerticalAlignment.Center};
    static WrapPanel Bar()=>new(){Margin=new(1)};
    static void Add(Panel p,params object[] controls){
        foreach(var c in controls){
            var el=c as FrameworkElement??new TextBlock{Text=c.ToString(),VerticalAlignment=VerticalAlignment.Center};
            el.Margin=new(2,1,2,1);if(el is Control)el.VerticalAlignment=VerticalAlignment.Center;
            p.Children.Add(el);
        }
    }
    Button Btn(string label,Action click){
        var b=new Button{Content=label,Padding=new(6,2,6,2)};
        b.Click+=(_,_)=>{try{click();}catch(Exception ex){Info(ex.Message);}};
        return b;
    }
    static void DockAt(DockPanel p,UIElement el,Dock d){DockPanel.SetDock(el,d);p.Children.Add(el);}
    public WeatherPanel(MainWindow window,MainViewModel main){
        host=window;vm=main;
        offline.Checked+=async (_,_)=>{
            PauseFrames();
            try{await host.WeatherMap.WeatherScript("cloud");}catch(Exception ex){Info(ex.Message);}
        };
        main.AnalysisSelectionChanged+=(_,_)=>{if(IsVisible)Reload();};
        var root=new DockPanel{Background=Brushes.White};Content=root;
        var bar=Bar();
        Add(bar,Btn("地图选点",()=>Run(Pick)),"纬度",lat,"经度",lon,"海拔 m",alt,models,Btn("查询",()=>Query()),Btn("刷新",()=>Query(true)),offline,auto,Btn("取消",Stop),Btn("导出 Excel",Export),Btn("设置",Settings));
        SetupStrip(bar);
        DockAt(root,bar,Dock.Top);
        var foot=new DockPanel();
        DockAt(foot,new TextBlock{Text=" Open-Meteo · MET Norway  CC BY 4.0  |  模型参考，留意官方预警 ",Foreground=Brushes.DimGray},Dock.Right);
        foot.Children.Add(status);DockAt(root,foot,Dock.Bottom);
        for(int i=0;i<5;i++)body.ColumnDefinitions.Add(new(){Width=i==2?new(1,GridUnitType.Star):new(5)});
        void Place(FrameworkElement e,int col){Grid.SetColumn(e,col);body.Children.Add(e);}
        foreach(var i in new[]{1,3}){
            var sp=new GridSplitter{HorizontalAlignment=HorizontalAlignment.Stretch,Background=Brushes.Gainsboro,ResizeBehavior=GridResizeBehavior.PreviousAndNext};
            sp.DragCompleted+=(_,_)=>{if(!ui.LeftOff)opt.Left=Math.Clamp(body.ColumnDefinitions[0].ActualWidth,90,460);if(!ui.RightOff)opt.Right=Math.Clamp(body.ColumnDefinitions[4].ActualWidth,110,460);Sides();Save();};Place(sp,i);
        }
        Layout(opt.Left,opt.Right);
        var side=new DockPanel();var search=Bar();Add(search,sets,Btn("关注",Favorite),Btn("取消关注",()=>{if(sets.SelectedIndex!=2||sites.SelectedItem is not Site chosen){Info("先在关注列表选择要移除的地点");return;}opt.Favorites.RemoveAll(p=>p.Key==chosen.Key);Save();Reload();}));
        DockAt(side,search,Dock.Top);side.Children.Add(sites);Place(side,0);
        var center=new DockPanel();
        DockAt(center,now,Dock.Top);center.Children.Add(tabs);Place(center,2);
        var right=new DockPanel();var alerts=Bar();Add(alerts,Btn("官方预警",()=>Run(Alerts)),Btn("地图图层",Layers),Btn("清除预警区",()=>Run(async ct=>{await host.WeatherMap.WeatherScript("warnings");Info("预警区域已清除");})));DockAt(right,alerts,Dock.Top);
        right.Children.Add(new ScrollViewer{Content=details,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});Place(right,4);root.Children.Add(body);
        Page("逐小时");Page("多日");tabs.Items.Add(new TabItem{Header="曲线",Content=CreateBoard("曲线")});
        now.TextTrimming=TextTrimming.CharacterEllipsis;
        var compare=Bar();Add(compare,Btn("重新对比",()=>Run(Compare)),modes,metric,Btn("模型管理",ModelMenu),"UTC 对齐 · 降水为前 1 h");Page("模型对比",compare);
        var history=Bar();Add(history,from,"至",to,"同期年数",years,Btn("查再分析",()=>Run(History)));Page("历史",history);Page("月统计");
        var route=Bar();Add(route,nodeAxis,"出发",trip,Btn("−1",()=>Shift(-1)),Btn("+1",()=>Shift(1)),depart,"估速 km/h",speed,"营地 h",camp,sample,interval,"km",waypoints,Btn("分析行程",()=>Run(Route)));
        Page("节点天气",route);Page("行程汇总");Page("营地夜间");var legend=Bar();Add(legend,"本地规则   ! 触发   · 未触发   ? 资料不足   — 缺测   |   不代表安全，请查官方预警");Page("风险",legend);Page("来源");
        var historyDiff=Bar();Add(historyDiff,Btn("将逐小时预报存为基准",Remember),Btn("与当前预报比较",Difference),"仅保存一个基准，再次保存会替换");Page("快照变化",historyDiff);
        sets.SelectionChanged+=(_,_)=>Reload();
        sites.SelectionChanged+=(_,_)=>{if(sites.SelectedItem is Site s)Set(s);};
        sites.MouseDoubleClick+=(_,_)=>Query();
        sites.ContextMenuOpening+=(_,e)=>{
            if(sets.SelectedIndex!=2||sites.SelectedItem is not Site)e.Handled=true;
        };
        sites.PreviewMouseRightButtonDown+=(_,e)=>{
            if(ItemsControl.ContainerFromElement(sites,e.OriginalSource as DependencyObject) is ListBoxItem item)
                item.IsSelected=true;
        };
        var rename=new MenuItem{Header="重命名"};
        rename.Click+=(_,_)=>{if(sets.SelectedIndex==2&&sites.SelectedItem is Site site)SaveFavorite(site,true);};
        sites.ContextMenu=new ContextMenu();sites.ContextMenu.Items.Add(rename);
        timeline.ValueChanged+=(_,_)=>Tick();
        tabs.SelectionChanged+=(_,e)=>{
            if(e.OriginalSource!=tabs)return;
            ui.Tab=tabs.SelectedIndex;Later();
            if(tabs.SelectedIndex==3 && IsLoaded && IsVisible)Run(Compare);
            now.Visibility=tabs.SelectedIndex<3?Visibility.Visible:Visibility.Collapsed;
            if(tabs.SelectedIndex<3)Tick();
            else if(tabs.SelectedIndex is 6 or 7 or 8)details.Text="行程天气\n双击节点列查看对应逐小时预报并定位地图。采用攻略当前方案及每日出发时间。缺少计划用时时按里程和设定速度估算。\n\n步行累计按相邻采样点的时间中点划分，以重叠时长折算小时降水和新雪，缺测留空。\n营地按抵达后指定小时统计。夜间缺时次时，累计值留空。\n\n请在行程或节点变更后重新分析。";
            else if(tabs.SelectedIndex is 4 or 5)details.Text="历史再分析 · Open-Meteo\n选择过去日期及同期年数。按当地时间统计所选月份内的有效小时。";
            else details.Text="各表保留最近一次查询结果，请核对地点、模型和获取时间。";
        };
        SetupWorkspace();
        IsVisibleChanged+=(_,_)=>{if(IsVisible){Reload();timer.Start();}else{timer.Stop();Dispatcher.BeginInvoke(()=>{if(!IsVisible&&floating.Count==0)Stop();});}};
        timer.Tick+=(_,_)=>{if(IsVisible&&auto.IsChecked==true&&!Offline&&task==null&&tabs.SelectedIndex<3)Query(true);};
        Set(opt.Recent.FirstOrDefault()??point);
        Info("输入坐标或双击地点查询。联网会发送坐标及海拔。Open-Meteo 免费接口限非商业使用。");
        details.Text="当地时间显示 · 地图右击可直接查询。\n空白表示未提供，0 表示有效零值。\n仅发送所需位置，不发送项目或轨迹文件。";
    }
    void Page(string name,WrapPanel? tools=null){
        var p=new DockPanel();if(tools!=null)DockAt(p,tools,Dock.Top);
        if(name!="来源"){
            p.Children.Add(CreateBoard(name));tabs.Items.Add(new TabItem{Header=name,Content=p});return;
        }
        var g=grids[name]=new(){IsReadOnly=true,CanUserAddRows=false,AutoGenerateColumns=true,AlternatingRowBackground=Brushes.AliceBlue,HeadersVisibility=DataGridHeadersVisibility.Column,GridLinesVisibility=DataGridGridLinesVisibility.Horizontal,HorizontalGridLinesBrush=Brushes.Gainsboro,EnableColumnVirtualization=true};
        g.AutoGeneratingColumn+=(_,e)=>{
            if(e.Column is DataGridTextColumn col)col.Binding=new System.Windows.Data.Binding("["+e.PropertyName+"]"){Mode=System.Windows.Data.BindingMode.OneWay,StringFormat=e.PropertyType==typeof(double)?"{0:0.##}":null};
        };
        p.Children.Add(g);tabs.Items.Add(new TabItem{Header=name,Content=p});
    }
    void Layout(double l,double r){body.ColumnDefinitions[0].Width=new(Math.Clamp(l,0,460));body.ColumnDefinitions[4].Width=new(Math.Clamp(r,0,460));}
    void Save(){try{WeatherCache.Save(config,opt);}catch(Exception e){Info(e.Message);}}
    void Info(string s){status.Text=s;status.ToolTip=s;}
    bool Offline=>offline.IsChecked==true;
    string Model=>models.SelectedIndex==0?opt.Priority.Split(',')[0]:models.Text;
    void Shift(int n)=>trip.SelectedDate=(trip.SelectedDate??DateTime.Today).AddDays(n);
    public static Site? Marker(MapMarkerBase m){
        var c=m switch{GuideNode n=>n.SnappedCoordinate??n.OriginalCoordinate,Waypoint w=>new Core.Geometry.GeoCoordinate(w.Latitude,w.Longitude),_=>default};
        return new(m.Name??"未命名",c.Latitude,c.Longitude,m.SourceElevation??m.DemElevation,m.SourceElevation!=null?"标注":m.DemElevation!=null?"节点 DEM":"服务默认",m.Id);
    }
    void Reload(){
        var project=vm.MapContextProject;
        sites.ItemsSource=sets.SelectedIndex switch{0=>project?.GuideNodes.Select(Marker).ToList(),1=>project?.Waypoints.Select(Marker).ToList(),2=>opt.Favorites.ToArray(),3=>opt.Recent.ToArray(),_=>null};
    }
    void Set(Site p){point=p;lat.Text=p.Lat.ToString("F5",CultureInfo.InvariantCulture);lon.Text=p.Lon.ToString("F5",CultureInfo.InvariantCulture);alt.Text=p.Height?.ToString("F0",CultureInfo.InvariantCulture)??"";}
    static double Number(TextBox b,double min,double max){
        if(!double.TryParse(b.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var v)||!double.IsFinite(v)||v<min||v>max)throw new ArgumentException($"请输入 {min} 至 {max} 的数字");
        return v;
    }
    Site Current(){
        var p=new Site("坐标",Number(lat,-90,90),Number(lon,-180,180));
        if(p.Key==point.Key)p=point;
        if(string.IsNullOrWhiteSpace(alt.Text))return p with{Height=null,Origin="服务默认"};
        var h=Number(alt,-500,9000);return p.Height is double old&&Math.Round(old)==h?p:p with{Height=h,Origin="手动"};
    }
    void Favorite()=>SaveFavorite(Current(),true);
    void SaveFavorite(Site p,bool prompt){
        var index=opt.Favorites.FindIndex(x=>x.Key==p.Key);
        if(prompt){
            var body=new StackPanel{Margin=new(12)};
            var win=Dialog(index<0?"加入天气关注":"重命名天气关注",body);
            win.Owner=Window.GetWindow(this)??host;
            win.Width=350;
            var name=Box(index>=0?opt.Favorites[index].Name:p.Name is "地图位置" or "坐标"?p.Key:p.Name,288);
            var ok=Btn("确定",()=>win.DialogResult=true);ok.IsDefault=true;
            var cancel=Btn("取消",()=>win.DialogResult=false);cancel.IsCancel=true;
            name.TextChanged+=(_,_)=>ok.IsEnabled=!string.IsNullOrWhiteSpace(name.Text);
            ok.IsEnabled=!string.IsNullOrWhiteSpace(name.Text);
            var buttons=Bar();buttons.HorizontalAlignment=HorizontalAlignment.Right;
            Add(buttons,ok,cancel);Add(body,"请输入关注名称",name,buttons);
            win.ContentRendered+=(_,_)=>{name.Focus();name.SelectAll();};
            if(win.ShowDialog()!=true)return;
            p=p with{Name=name.Text.Trim()};
        }
        if(index<0)opt.Favorites.Insert(0,p);
        else opt.Favorites[index]=p;
        Save();sets.SelectedIndex=2;Reload();sites.SelectedItem=p;sites.ScrollIntoView(p);
    }
    public void Open(Site? p,string action){
        Reveal();if(p!=null)Set(p);
        switch(action){case "搜索结果关注" when p!=null:SaveFavorite(p,false);break;case "加入天气关注":Favorite();break;case "多模型天气比较":if(tabs.SelectedIndex==3)Run(Compare);else {tabs.SelectedIndex=3;if(!IsLoaded||!IsVisible)Run(Compare);}break;case "历史天气":tabs.SelectedIndex=4;break;case "行程天气":tabs.SelectedIndex=6;break;default:Query();break;}
    }
    public void Stop(){task?.Cancel();}
    async void Run(Func<CancellationToken,Task> work){
        Stop();using var c=new CancellationTokenSource();task=c;
        try{Info("正在查询…");await work(c.Token);}
        catch(Exception e){if(task==c)Info(c.IsCancellationRequested?"已取消":e is TaskCanceledException?"天气请求超时":e.Message);}
        finally{if(task==c)task=null;}
    }
    async Task Pick(CancellationToken ct){
        if(await host.WeatherMap.WeatherScript("pick")!="true")throw new IOException("请先显示地图并等待加载");
        Info("在地图单击选点，右击取消");
        try{while(true){
            await Task.Delay(150,ct);var json=await host.WeatherMap.WeatherScript("read");
            if(json=="[]")continue;
            if(JsonSerializer.Deserialize<double[]>(json) is [var y,var x]){Set(new("地图位置",y,x));break;}
            Info("选点已取消");return;
        }}finally{await host.WeatherMap.WeatherScript("stop");}
        await Single(false,ct);
    }
    void Query(bool force=false)=>Run(ct=>Single(force,ct));
    async Task<Forecast> Resolve(Site p,string model,bool autoSource,bool force,bool off,CancellationToken token){
        if(model is "集合 GFS" or "空气质量")return await Providers.Fetch(p,model,force,off,token);
        var sources=new[]{model}.Concat(opt.Priority.Split(',')).Distinct();
        Forecast? choice=null;
        List<string> failure=[];
        foreach(string source in sources){
            if(source!=model&&!autoSource&&!opt.Fill)break;
            if(choice!=null&&(!choice.Source.Old||!autoSource)&&!opt.Fill)break;
            try{
                var candidate=await Providers.Fetch(p,source,force,off,token,opt.Contact);
                token.ThrowIfCancellationRequested();
                if(!candidate.Hours.Any(h=>h["temperature_2m"]!=null&&h.Utc>=DateTimeOffset.UtcNow.AddHours(-2))&&autoSource&&!off){
                    failure.Add(source+" 无近期有效气温");continue;
                }
                if(choice==null||autoSource&&choice.Source.Old&&!candidate.Source.Old){choice=candidate;continue;}
                if(!opt.Fill||candidate.Source.Old||candidate.Grid!=choice.Grid||candidate.Zone.Id!=choice.Zone.Id||candidate.Elevation is null||choice.Elevation!=candidate.Elevation)continue;
                var byTime=candidate.Hours.ToDictionary(h=>h.Utc);
                bool changed=false;
                foreach(var hour in choice.Hours){
                    if(!byTime.TryGetValue(hour.Utc,out var peer))continue;
                    foreach(var key in new[]{"temperature_2m","relative_humidity_2m","dew_point_2m","pressure_msl","surface_pressure","cloud_cover","visibility","freezing_level_height","cape","uv_index"}){
                        if(hour[key]!=null||peer[key] is not double number)continue;
                        hour.Values[key]=number;hour.Supplement.Add(Providers.Fields[key]+" ← "+source);changed=true;
                    }
                }
                if(changed)Source(candidate);
            }catch(Exception e)when(!token.IsCancellationRequested){failure.Add(source+" "+e.Message);}
        }
        token.ThrowIfCancellationRequested();
        if(choice==null)throw new IOException(string.Join(" · ",failure));
        if(failure.Count>0)choice=choice with{Source=choice.Source with{State=choice.Source.State+" · "+string.Join(" · ",failure)}};
        return choice;
    }
    async Task Single(bool force,CancellationToken ct){
        var p=await Providers.Elevate(Current(),ct);ct.ThrowIfCancellationRequested();
        var f=await Resolve(p,Model,models.SelectedIndex==0,force,Offline,ct);
        ct.ThrowIfCancellationRequested();Render(f);
        opt.Recent.RemoveAll(x=>x.Key==p.Key);opt.Recent.Insert(0,p);opt.Recent=opt.Recent.Take(40).ToList();Save();Reload();
    }
}
