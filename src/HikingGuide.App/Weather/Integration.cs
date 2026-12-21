using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Text.Json;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;
using HikingGuide.Core.Guides;
using HikingGuide.App.ViewModels;
using HikingGuide.App.Weather;

namespace HikingGuide.App;

public partial class MapSourceManagerWindow
{
    void OnWeatherLayers(object sender,RoutedEventArgs e){if(Owner is MainWindow host)host.WeatherDesk.Layers();}
}
public partial class MainWindow
{
    internal readonly TabItem WeatherTab=new(){Header="天气"};
    internal WeatherPanel WeatherDesk{get;private set;}=null!;
    void InstallWeather(MainViewModel vm){
        WeatherTab.Content=WeatherDesk=new WeatherPanel(this,vm);
        BottomTabs.Items.Add(WeatherTab);

    }
    internal void WeatherAt(Site? point=null,string action="查询此处天气"){
        ShowBottomPanel(5);
        WeatherDesk.Open(point,action);
    }
    internal void WeatherActions(ContextMenu menu,GeoCoordinate center){
        var parent=new MenuItem{Header="天气"};
        foreach(var title in new[]{"查询此处天气","加入天气关注","多模型天气比较","历史天气"}){
            var item=new MenuItem{Header=title};
            item.Click+=(_,_)=>WeatherAt(new("地图位置",center.Latitude,center.Longitude),title);
            parent.Items.Add(item);
        }
        menu.Items.Insert(1,parent);
    }
    private void OnMarkerWeather(object sender,RoutedEventArgs e){
        if(sender is MenuItem item&&ItemsControl.ItemsControlFromItemContainer(item) is ContextMenu{PlacementTarget:FrameworkElement{DataContext:NavigationNode{Model:MapMarkerBase m}}}&&WeatherPanel.Marker(m) is {} p)WeatherAt(p);
    }
}
public sealed partial class GuideWorkbenchControl
{
    readonly CheckBox weatherVisible=new(){Content="节点天气",VerticalAlignment=VerticalAlignment.Center};
    Dictionary<Guid,string[]> weatherResults=[];
    Guid weatherProject;
    static readonly string[] weatherHeaders=["当地预报时间","气温 °C","阵风 m/s","降水 mm","天气风险","气象模型","天气现象","体感 °C","风速 m/s","降水概率 %","新雪 cm"];
    static readonly string[] dayHeaders=["当地日期","气温范围 °C","最大阵风 m/s","日降水 mm","天气风险","气象模型","主要天气","体感范围 °C","最大风速 m/s","最高降水概率 %",weatherHeaders[10]];
    string[] ActiveHeaders=>forecastDays.Length>0?dayHeaders:weatherHeaders;
    bool NumericWeather(int i)=>i is 2 or 3 or 8 or 9 or 10 || (forecastDays.Length==0 && i is 1 or 7);
    DateTime loadedStart;
    readonly ComboBox forecastDate=new(){MinWidth=130,Margin=new(3),Visibility=Visibility.Collapsed};
    readonly TextBlock forecastHint=new(){VerticalAlignment=VerticalAlignment.Center};
    readonly HashSet<int> fields=[];
    Dictionary<Guid,string[]>[] forecastDays=[];
    DateTime forecastStart=DateTime.Today;
    int forecastCount=5;
    CancellationTokenSource? forecastRequest;
    void ResetGuideForecast(){
        forecastRequest?.Cancel();
        forecastDays=[];forecastDate.ItemsSource=null;forecastDate.Visibility=Visibility.Collapsed;
        weatherResults=[];forecastHint.Text="";
    }
    void SelectForecast(){
        var index=forecastDate.SelectedIndex;
        if(index<0||index>=forecastDays.Length)return;
        weatherResults=forecastDays[index];
        int missing=weatherResults.Values.Count(v=>v[1]=="—");
        forecastHint.Text=missing>0?$"{missing} 个节点无预报，详见天气风险":"当地时间";
        RefreshWeatherCells();
    }
    async Task ConfigureForecast(){
        if(forecastRequest!=null){forecastRequest.Cancel();return;}
        if(_project is not {} project || project.GuideNodes.Count==0)throw new InvalidOperationException("请先设置攻略节点。");
        var host=(MainWindow)Window.GetWindow(this);
        var panel=new StackPanel{Margin=new(14)};
        var dlg=new Window{Owner=host,Title="攻略节点天气",SizeToContent=SizeToContent.WidthAndHeight,WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,Content=panel};
        var date=new DatePicker{SelectedDate=forecastStart.Date,Width=145};
        var count=new ComboBox{ItemsSource=Enumerable.Range(1,16),SelectedItem=forecastCount,Width=50};
        var line=new WrapPanel();panel.Children.Add(line);
        AddLabel(line,"从");line.Children.Add(date);AddLabel(line,"起，含当天");line.Children.Add(count);
        AddLabel(line,"天");
        panel.Children.Add(new TextBlock{Text="按节点当地日期统计。温度显示最低～最高，降水和新雪为全天累计。\n预报不完整时会标注“部分”，累计值缺测时显示“—”。",Margin=new(0,10,0,10)});
        var options=new WrapPanel{Width=480};panel.Children.Add(options);
        var checks=dayHeaders.Select((name,i)=>new CheckBox{Content=name,IsChecked=fields.Contains(i),Width=155,Margin=new(2),IsEnabled=true}).ToArray();
        foreach(var box in checks)options.Children.Add(box);
        var buttons=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right,Margin=new(0,12,0,0)};panel.Children.Add(buttons);
        bool query=false;
        void Apply(bool fetch){
            if(!checks.Skip(1).Any(c=>c.IsChecked==true)){MessageBox.Show(dlg,"请选择天气要素。");return;}
            if(fetch&&date.SelectedDate==null){MessageBox.Show(dlg,"请选择起始日期。");return;}
            query=fetch;dlg.DialogResult=true;
        }
        Button(buttons,"仅调整显示列",()=>{Apply(false);return Task.CompletedTask;});
        Button(buttons,"查询节点天气",()=>{Apply(true);return Task.CompletedTask;});
        if(dlg.ShowDialog()!=true)return;
        fields.Clear();
        for(int i=0;i<checks.Length;i++)if(checks[i].IsChecked==true)fields.Add(i);
        weatherVisible.IsChecked=true;SaveGuideVisibility();RefreshWeatherCells();
        if(!query)return;
        forecastStart=date.SelectedDate!.Value.Date;
        forecastCount=count.SelectedIndex+1;
        using var request=new CancellationTokenSource();forecastRequest=request;
        var sites=project.GuideNodes.Select(n=>WeatherPanel.Marker(n)!).ToArray();
        try{
            var data=await host.WeatherDesk.GuideDays(sites,forecastStart,forecastCount,
                text=>forecastHint.Text=text+" · 再点取消",request.Token);
            if(request.IsCancellationRequested||project!=_project)return;
            if(!sites.SequenceEqual(project.GuideNodes.Select(n=>WeatherPanel.Marker(n)!)))
                throw new InvalidOperationException("攻略节点有变化，请重新查询。");
            weatherProject=project.Id;forecastDays=data;loadedStart=forecastStart;
            forecastDate.ItemsSource=Enumerable.Range(0,data.Length).Select(i=>forecastStart.AddDays(i).ToString("yyyy-MM-dd")).ToArray();
            forecastDate.Visibility=Visibility.Visible;forecastDate.SelectedIndex=0;SelectForecast();
        }catch(OperationCanceledException)when(request.IsCancellationRequested){forecastHint.Text="";}
        catch{forecastHint.Text="";throw;}
        finally{forecastRequest=null;}
    }

    internal GuidePlanTimingResult? WeatherTiming=>_plan.SelectedItem is PlanChoice plan?_snapshot?.PlanTimings.GetValueOrDefault(plan.Id):null;
    internal Guid[] WeatherOrder=>_snapshot?.Rows.Select(x=>x.NodeId).ToArray()??[];
    void InstallWeatherButtons(Panel bar){
        Button(bar,"行程天气",()=>{(Window.GetWindow(this) as MainWindow)?.WeatherAt(null,"行程天气");return Task.CompletedTask;});
        var settings=Host.GlobalSettingsService.Current;
        weatherVisible.IsChecked=settings.GuideWeatherVisible;
        fields.Clear();
        fields.UnionWith((settings.GuideWeatherFields??Enumerable.Range(0,weatherHeaders.Length).ToArray()).Where(i=>i>=0&&i<weatherHeaders.Length));
        bar.Children.Add(weatherVisible);
        Button(bar,"按日期查询",ConfigureForecast);
        bar.Children.Add(forecastDate);bar.Children.Add(forecastHint);
        forecastDate.SelectionChanged+=(_,_)=>SelectForecast();
        weatherVisible.Click+=(_,_)=>{ SaveGuideVisibility(); RefreshWeatherCells(); };
        var cm=new ContextMenu();var item=new MenuItem{Header="查询此处天气"};
        item.Click+=(_,_)=>{
            if(_table.SelectedItem is Row row&&_project?.GuideNodes.FirstOrDefault(n=>n.Id==row.Id) is {} n)
                (Window.GetWindow(this) as MainWindow)?.WeatherAt(WeatherPanel.Marker(n));
        };
        cm.Items.Add(item);
        _table.PreviewMouseRightButtonDown+=(_,e)=>{if(ItemsControl.ContainerFromElement(_table,e.OriginalSource as DependencyObject) is DataGridRow row){row.IsSelected=true;row.ContextMenu=cm;}};
    }
    void AddWeatherColumns(){
        for(int i=0;i<weatherHeaders.Length;i++){
            var column=new DataGridTextColumn{Header=weatherHeaders[i],Binding=new Binding("[Weather"+i+"]"){Mode=BindingMode.OneWay},IsReadOnly=true,Visibility=Visibility.Collapsed,SortMemberPath="Weather"+i};
            RegisterColumnWidth(column,"NodeWeather:"+i);
            _table.Columns.Add(column);
        }
    }
    internal void SetWeather(Guid id,Dictionary<Guid,string[]> results){
        ResetGuideForecast();
        weatherProject=id;weatherResults=results;weatherVisible.IsChecked=true;SaveGuideVisibility();RefreshWeatherCells();
    }
    internal GuideExportSnapshot WithWeather(GuideExportSnapshot snapshot){
        var hidden=_table.Columns.Where(c=>c.Visibility!=Visibility.Visible).Select(c=>c.SortMemberPath).ToHashSet();
        snapshot=snapshot with {HiddenKeys=hidden};
        if(_project?.Id!=weatherProject||weatherResults.Count==0)return snapshot;
        var order=_table.Columns.Where(c=>c.SortMemberPath.StartsWith("Weather"))
            .OrderBy(c=>c.DisplayIndex).Select(c=>int.Parse(c.SortMemberPath[7..])).ToArray();
        var columns=snapshot.Columns.ToList();
        var at=columns.FindIndex(c=>c.Location);
        columns.InsertRange(at<0?columns.Count:at,order.Select(i=>new GuideOutputColumn("Weather"+i,ActiveHeaders[i],NumericWeather(i)?"DistanceFromStart":"GuideNodeName")));
        var selected=order.Where(i=>i!=0).ToArray();
        var rows=new List<object?[]>();
        if(forecastDays.Length>0)rows.Add(["当地日期","编号","攻略节点",..selected.Select(i=>dayHeaders[i])]);
        for(int day=0;day<forecastDays.Length;day++){
            var cells=forecastDays[day];
            foreach(var row in snapshot.Rows){
                var values=cells.GetValueOrDefault(row.NodeId);
                object? Value(int i)=>NumericWeather(i)&&double.TryParse(values?[i],out var n)?n:values?[i];
                rows.Add([loadedStart.AddDays(day).ToString("yyyy-MM-dd"),row.Values["Index"],row.Values["GuideNodeName"],..selected.Select(Value)]);
            }
        }
        return snapshot with{WeatherKeys=["Weather0","Index","GuideNodeName",..selected.Select(i=>"Weather"+i)],WeatherRows=rows.ToArray(),Columns=columns,Rows=snapshot.Rows.Select(row=>{
            var values=row.Values.ToDictionary();
            if(weatherResults.TryGetValue(row.NodeId,out var data))
                for(int i=0;i<data.Length;i++)values["Weather"+i]=NumericWeather(i)?double.TryParse(data[i],out var n)?n:null:data[i];
            return row with{Values=values};
        }).ToArray(),Warnings=[..snapshot.Warnings,"包含上次分析的天气快照，若行程有变化请先重新分析。"]};
    }
    void RefreshWeatherCells(){
        foreach(var col in _table.Columns.Where(c=>c.SortMemberPath?.StartsWith("Weather")==true)){
            if(!int.TryParse(col.SortMemberPath[7..],out var index))continue;
            col.Header=ActiveHeaders[index];
            col.Visibility=weatherVisible.IsChecked==true&&fields.Contains(index)?Visibility.Visible:Visibility.Collapsed;

        }
        foreach(var row in _table.Items.OfType<Row>()){
            var cells=_project?.Id==weatherProject?weatherResults.GetValueOrDefault(row.Id):null;
            for(int i=0;i<weatherHeaders.Length;i++)row.Values["Weather"+i]=cells?[i];
            row.NotifyWeather();
        }
        ApplyGuideVisibility();
        FitGuideHeaders();
        RefreshPicker();
    }
}
public partial class MapView
{
    internal async Task CaptureWeather(string path){
        using var file=System.IO.File.Create(path);
        await MapWebView.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png,file);
    }
    internal Task<string> TestWeatherPointAsync()=>MapWebView.ExecuteScriptAsync("(()=>{const pane=mapPickForCheck();return pane;function mapPickForCheck(){const el=[...document.querySelectorAll('div')].find(d=>d.style.cursor==='crosshair'&&d.style.zIndex==='15');if(!el)return null; const r=el.getBoundingClientRect();el.dispatchEvent(new MouseEvent('click',{clientX:r.left+r.width/2,clientY:r.top+r.height/2,bubbles:true}));return window.easyWeather('read');}})()");
    internal async Task<string> WeatherScript(string op,object? value=null){
        if(MapWebView.CoreWebView2==null)return "null";
        return await MapWebView.ExecuteScriptAsync($"window.easyWeather?.('{op}',{JsonSerializer.Serialize(value)})");
    }
}
