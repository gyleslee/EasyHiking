using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Interop;
using System.IO;
using System.Runtime.InteropServices;
using System.Globalization;

namespace HikingGuide.App.Weather;
internal sealed partial class WeatherPanel
{
    static readonly string layoutFile=Path.Combine(WeatherCache.Root,"workspace-v2.json");
    Workspace ui=WeatherCache.Read<Workspace>(layoutFile)??new();
    readonly DispatcherTimer debounce=new(){Interval=TimeSpan.FromMilliseconds(420)},clock=new(){Interval=TimeSpan.FromMinutes(1)};
    readonly Dictionary<string,Window> floating=[];
    bool exiting,syncing;
    double previous;
    DateTimeOffset? chosen;
    string CurrentPage=>(tabs.SelectedItem as TabItem)?.Header.ToString()??"";
    Board? CurrentBoard=>boards.GetValueOrDefault(CurrentPage);
    void Later(){if(!exiting){debounce.Stop();debounce.Start();}}
    void Flush(){debounce.Stop();try{WeatherCache.Save(layoutFile,ui);}catch(Exception ex){Info(ex.Message);}}
    internal void ShutdownDesk(){exiting=true;timer.Stop();clock.Stop();Stop();PauseFrames();Flush();}
    void Sides(){Layout(ui.LeftOff?0:opt.Left,ui.RightOff?0:opt.Right);Later();}
    void RefreshAll(){foreach(var board in boards.Values){board.Reload();board.SelectTime(chosen,true);}Later();}
    void WidthChange(double w){ui.Width=Math.Clamp(w,32,158);foreach(var b in boards.Values){b.ResizeRows();b.Bounds();b.InvalidateVisual();}Later();}
    void ShowOptions(){
        var menu=new ContextMenu();
        foreach(var (title,width) in new[]{("极简",32),("紧凑",38),("标准",44),("宽松",54)})Item(menu,title+"  "+width,()=>WidthChange(width),ui.Width==width);
        Item(menu,"时间列加宽   Ctrl + 滚轮",()=>WidthChange(ui.Width+5));
        Item(menu,"时间列缩窄",()=>WidthChange(ui.Width-5));
        foreach(var i in new[]{0,1,3,6})Item(menu,i==0?"自动间隔":i+" 小时",()=>{ui.Step=i;RefreshAll();},ui.Step==i);
        var units=new[]{"m/s","km/h","kt"};
        foreach(var i in Enumerable.Range(0,3))Item(menu,"风速 "+units[i],()=>{ui.Unit=i;RefreshAll();},ui.Unit==i);
        Item(menu,"图标、曲线与色带",()=>{ui.Color=!ui.Color;RefreshAll();},ui.Color);
        Item(menu,"昼夜底色",()=>{ui.Day=!ui.Day;RefreshAll();},ui.Day);
        Item(menu,"日出日落",()=>{ui.Sun=!ui.Sun;RefreshAll();},ui.Sun);
        Item(menu,"当前及悬停时间线",()=>{ui.Lines=!ui.Lines;RefreshAll();},ui.Lines);
        Item(menu,"隐藏零降水",()=>{ui.NoZero=!ui.NoZero;RefreshAll();},ui.NoZero);
        Item(menu,"营地逐小时（关闭看汇总）",()=>{ui.NightDetail=!ui.NightDetail;RefreshAll();},ui.NightDetail);
        menu.IsOpen=true;
    }
    void FieldsMenu(){
        if(CurrentBoard is not {} b)return;
        var m=new ContextMenu();
        Item(m,"选择显示要素…",b.ChooseFields);
        if(b.Key is "逐小时" or "曲线" or "模型对比"){
            var presets=new[]{"精简","普通徒步","高海拔徒步","完整"};
            foreach(var i in Enumerable.Range(0,4))Item(m,presets[i],()=>{ui.Pages[b.Key]=new(){Template=i};RefreshAll();},b.L.Template==i);
            Item(m,"将当前布局应用到逐小时、曲线、模型对比",()=>{foreach(var k in new[]{"逐小时","曲线","模型对比"})ui.Pages[k]=b.L.Copy();RefreshAll();});
        }
        Item(m,"保存为我的布局",()=>{ui.Saved[b.Key]=b.L.Copy();Later();});
        if(ui.Saved.ContainsKey(b.Key))Item(m,"使用我的布局",()=>{ui.Pages[b.Key]=ui.Saved[b.Key].Copy();RefreshAll();});
        Item(m,"恢复本页布局",()=>{ui.Pages.Remove(b.Key);RefreshAll();});
        Item(m,"按当前布局导出 Excel",b.ExportLayout);
        m.IsOpen=true;
    }
    void SetupStrip(WrapPanel bar){
        Add(bar,Btn("左栏",()=>{ui.LeftOff=!ui.LeftOff;Sides();}),Btn("右栏",()=>{ui.RightOff=!ui.RightOff;Sides();}),Btn("双栏",()=>{ui.LeftOff=ui.RightOff=!(ui.LeftOff&&ui.RightOff);Sides();}),Btn("显示 ▾",ShowOptions),Btn("要素 ▾",FieldsMenu),Btn("跳转 ▾",JumpMenu),Btn("浮动",()=>Float(null)),Btn("最大化",()=>Float(null,true)),Btn("停靠",()=>floating.GetValueOrDefault("天气")?.Close()),Btn("恢复布局",ResetWorkspace));
    }
    void SetupWorkspace(){
        debounce.Tick+=(_,_)=>Flush();
        clock.Tick+=(_,_)=>{foreach(var b in boards.Values.Where(b=>b.IsVisible))b.InvalidateVisual();};clock.Start();
        ui.Width=Math.Clamp(ui.Width,32,158);ui.Unit=Math.Clamp(ui.Unit,0,2);
        if(ui.Step is not (0 or 1 or 3 or 6))ui.Step=1;
        if(opt.Left<20)opt.Left=206;if(opt.Right<20)opt.Right=245;
        Sides();
        modes.SelectedIndex=Math.Clamp(ui.Mode,0,2);metric.SelectedIndex=Math.Clamp(ui.Metric,0,fields.Length-1);nodeAxis.SelectedIndex=Math.Clamp(ui.NodeAxis,0,1);
        modes.SelectionChanged+=(_,_)=>{ui.Mode=modes.SelectedIndex;RefreshAll();};
        metric.SelectionChanged+=(_,_)=>{ui.Metric=metric.SelectedIndex;RefreshAll();};
        nodeAxis.SelectionChanged+=(_,_)=>{ui.NodeAxis=nodeAxis.SelectedIndex;RefreshAll();};
        tabs.SelectedIndex=Math.Clamp(ui.Tab,0,tabs.Items.Count-1);
        foreach(TabItem page in tabs.Items){
            var cm=new ContextMenu();Item(cm,"独立浮动",()=>Float(page));Item(cm,"返回停靠",()=>floating.GetValueOrDefault(page.Header.ToString()!)?.Close());page.ContextMenu=cm;
        }
        host.BottomTabs.SelectionChanged+=(_,e)=>{
            if(e.OriginalSource!=host.BottomTabs)return;
            if(host.BottomTabs.SelectedItem==host.WeatherTab){
                previous=host.BottomPanelRow.ActualHeight;
                host.BottomPanelRow.Height=new(Math.Clamp(ui.Height,200,Math.Max(200,host.ActualHeight*.7)));
                Dispatcher.BeginInvoke(()=>{if(host.IsLoaded&&host.BottomTabs.SelectedItem==host.WeatherTab)Reveal();});
            }else if(previous>=200){host.BottomPanelRow.Height=new(previous);previous=0;}
        };
        host.BottomTabs.SizeChanged+=(_,_)=>{if(host.BottomTabs.SelectedItem==host.WeatherTab&&host.BottomPanelRow.ActualHeight>=200){ui.Height=host.BottomPanelRow.ActualHeight;Later();}};
        host.Closing+=(_,eventArgs)=>{if(!eventArgs.Cancel)exiting=true;};
        host.Closed+=(_,_)=>ShutdownDesk();
    }
    void ResetWorkspace(){
        foreach(var win in floating.Values.ToArray())win.Close();
        ui=new(){Saved=ui.Saved};opt.Left=206;opt.Right=245;Sides();Save();
        modes.SelectedIndex=metric.SelectedIndex=nodeAxis.SelectedIndex=tabs.SelectedIndex=0;
        host.BottomPanelRow.Height=new(ui.Height);RefreshAll();
    }
    void Reveal(){
        if(!host.IsLoaded)return;
        if(ui.Open.Contains("天气"))Float(null);
        foreach(TabItem t in tabs.Items)if(ui.Open.Contains((string)t.Header))Float(t);
    }
    [DllImport("user32.dll")]static extern IntPtr MonitorFromWindow(IntPtr window,uint flags);
    void Float(TabItem? page,bool max=false){
        var name=page?.Header.ToString()??"天气";
        if(floating.TryGetValue(name,out var prior)){
            if(max)prior.WindowState=WindowState.Maximized;else if(prior.WindowState==WindowState.Minimized)prior.WindowState=WindowState.Normal;
            prior.Activate();return;
        }
        var tab=page??host.WeatherTab;var control=tab.Content;
        var area=SystemParameters.WorkArea;
        var w=new Window{Owner=host,Title="易行 · "+name,MinWidth=540,MinHeight=290,Width=Math.Min(1230,area.Width),Height=Math.Min(700,area.Height),WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var rect=ui.Windows.GetValueOrDefault(name);
        if(rect is {Length:5}&&rect.All(double.IsFinite)){
            w.Width=Math.Clamp(rect[2],540,Math.Max(540,SystemParameters.VirtualScreenWidth));
            w.Height=Math.Clamp(rect[3],290,Math.Max(290,SystemParameters.VirtualScreenHeight));
            w.WindowStartupLocation=WindowStartupLocation.Manual;w.Left=rect[0];w.Top=rect[1];
        }
        void RememberBounds(){
            if(!w.IsLoaded||w.WindowState==WindowState.Minimized)return;
            var b=w.WindowState==WindowState.Normal?new Rect(w.Left,w.Top,w.ActualWidth,w.ActualHeight):w.RestoreBounds;
            if(!b.IsEmpty&&double.IsFinite(b.X+b.Y+b.Width+b.Height)&&b.Width>=400)ui.Windows[name]=[b.X,b.Y,b.Width,b.Height,w.WindowState==WindowState.Maximized?1:0];
            Later();
        }
        w.SourceInitialized+=(_,_)=>{
            if(MonitorFromWindow(new WindowInteropHelper(w).Handle,0)==IntPtr.Zero){
                w.Width=Math.Min(w.Width,area.Width);w.Height=Math.Min(w.Height,area.Height);
                w.Left=area.Left;w.Top=area.Top;
            }
        };
        w.LocationChanged+=(_,_)=>RememberBounds();w.SizeChanged+=(_,_)=>RememberBounds();w.StateChanged+=(_,_)=>RememberBounds();
        w.Closing+=(_,_)=>RememberBounds();
        w.Closed+=(_,_)=>{
            w.Content=null;tab.Content=control;floating.Remove(name);
            if(!exiting&&host.IsVisible)ui.Open.Remove(name);
            Flush();
        };
        floating[name]=w;ui.Open.Add(name);
        var commands=Bar();Add(commands,Btn("显示浮窗",()=>Float(page)),Btn("返回停靠",w.Close));
        tab.Content=commands;w.Content=control;w.Show();
        if(max||rect is {Length:5}&&rect[4]==1)w.WindowState=WindowState.Maximized;
        RememberBounds();
    }
    List<Forecast> VisibleModels(){
        var visible=comparisons.Where(f=>!ui.Hidden.Contains(f.Model)).OrderByDescending(f=>ui.Top.Contains(f.Model)).ThenBy(f=>ui.Models.IndexOf(f.Model) is int i&&i>=0?i:100).ToList();
        if(visible.Count==0&&comparisons.Count>0){ui.Hidden.Remove(comparisons[0].Model);visible.Add(comparisons[0]);}
        return visible;
    }
    void ModelItems(ItemsControl m,string model){
        var f=comparisons.First(x=>x.Model==model);
        Item(m,"置顶",()=>{Toggle(ui.Top,model);RefreshAll();},ui.Top.Contains(model));
        Item(m,"折叠",()=>{Toggle(ui.Fold,model);RefreshAll();},ui.Fold.Contains(model));
        Item(m,"隐藏",()=>{if(ui.Hidden.Contains(model)||VisibleModels().Count>1)Toggle(ui.Hidden,model);else Info("至少保留一个模型");RefreshAll();},ui.Hidden.Contains(model));
        Item(m,"查看详情",()=>MessageBox.Show(ModelInfo(f),model));
        Item(m,"单独刷新",()=>Run(async ct=>{
            var updated=await Providers.Fetch(f.Point,model,true,Offline,ct,opt.Contact);ct.ThrowIfCancellationRequested();
            var i=comparisons.IndexOf(f);if(i<0)return;
            comparisons[i]=updated;Source(updated);Recompare([]);
        }));
    }
    void ModelMenu(){
        var m=new ContextMenu();
        foreach(var f in comparisons){var e=new MenuItem{Header=f.Model+(ui.Hidden.Contains(f.Model)?" · 隐藏":"")};m.Items.Add(e);ModelItems(e,f.Model);}
        Item(m,"恢复全部模型及顺序",()=>{ui.Top.Clear();ui.Fold.Clear();ui.Models.Clear();ui.Hidden.Clear();RefreshAll();});
        m.IsOpen=true;
    }
    void Sync(Board b){
        if(syncing||b.FirstTime is not {} at)return;
        syncing=true;try{foreach(var other in boards.Values.Where(x=>x!=b&&x.timed&&x.cols.Count>0))other.Align(at);}finally{syncing=false;}
    }
    void Hover(Board b,int i){
        foreach(var other in boards.Values.Where(x=>x.IsVisible)){
            int index=other==b?i:-1;
            if(other!=b&&i>=0&&i<b.cols.Count&&b.cols[i].Time is {} t)index=other.cols.FindIndex(c=>c.Time==t);
            other.Highlight(index);
        }
    }
    void FocusTime(DateTimeOffset time,bool map){
        chosen=time;
        foreach(var b in boards.Values)b.SelectTime(time,b.IsVisible);
        if(map&&!Offline&&!playing&&layerWindow!=null&&animation==null){
            foreach(var frame in frameList.Items.OfType<Frame>()){
                if(!DateTimeOffset.TryParse(frame.Time,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var utc)||Math.Abs((utc-time).TotalMinutes)>5)continue;
                frameList.SelectedItem=frame;_=FrameWork(ct=>Advance(0,ct));break;
            }
        }
    }
    void PickColumn(Board board,int i,bool twice){
        var col=board.cols[i];
        if(board.Key=="节点天气"&&col.Data is {} r){
            var index=r.Table.Rows.IndexOf(r);
            details.Text=string.Join("\n",r.Table.Columns.Cast<System.Data.DataColumn>().Select(c=>c.ColumnName+"  "+r[c]));
            if(index<nodeData.Count&&nodeData[index] is ({} f,{} h)){
                FocusTime(h.Utc,false);
                if(twice){Set(f.Point);Render(f);timeline.Value=f.Hours.IndexOf(h);_=host.WeatherMap.WeatherScript("center",new{lat=f.Point.Lat,lon=f.Point.Lon});}
            }
            return;
        }
        if(board.Key=="多日"&&active is {} data){
            int j=data.Hours.FindIndex(h=>Stamp(data,h).StartsWith(col.Data![0].ToString()!));
            if(j>=0){if(twice)tabs.SelectedIndex=0;timeline.Value=j;}return;
        }
        if(col.Time is not {} time)return;
        FocusTime(time,true);
        if(board.Key is "逐小时" or "多日" or "风险" or "曲线" or "模型对比" or "快照变化"&&active is {} forecast){
            var ix=forecast.Hours.FindIndex(h=>h.Utc==time);
            if(ix>=0&&(board.Key!="模型对比"||comparisons[0].Point.Key==forecast.Point.Key))timeline.Value=ix;
        }
        if(board.Key=="模型对比")details.Text=col.Full+"\n"+col.Sun+"\n"+string.Join("\n",VisibleModels().Select(f=>f.Model+"  "+Show(f.Hours.FirstOrDefault(h=>h.Utc==time)?[Temp]," °C")));
        else if(board.Key is "历史" or "营地夜间")details.Text=col.Full+"\n"+col.Sun;
    }
    void JumpMenu(){
        var b=CurrentBoard;
        if(b==null||b.cols.Count==0)return;
        var m=new ContextMenu();
        void Jump(DateTimeOffset t){
            var points=b.cols.Select((c,i)=>(c.Time,i)).Where(x=>x.Time!=null).ToArray();
            if(points.Length==0||t<points.Min(x=>x.Time)||t>points.Max(x=>x.Time)){Info("目标时间不在当前范围");return;}
            PickColumn(b,points.MinBy(x=>Math.Abs((x.Time!.Value-t).TotalMinutes)).i,false);
        }
        var at=chosen??b.cols[0].Time??DateTimeOffset.Now;
        Item(m,"现在",()=>Jump(DateTimeOffset.Now));Item(m,"上一天",()=>Jump(at.AddDays(-1)));Item(m,"下一天",()=>Jump(at.AddDays(1)));
        foreach(var rise in new[]{true,false})Item(m,rise?"日出":"日落",()=>{
            var x=b.marks.FirstOrDefault(x=>x.Rise==rise&&x.Time>=at);
            if(x!=null)Jump(x.Time);else Info("当前范围内没有对应天文时刻");
        });
        var dates=new MenuItem{Header="指定日期"};m.Items.Add(dates);
        foreach(var g in b.cols.Select((c,i)=>(c,i)).GroupBy(x=>x.c.Day))Item(dates,g.Key,()=>PickColumn(b,g.First().i,false));
        var nodes=new MenuItem{Header="攻略节点"};m.Items.Add(nodes);
        foreach(var (f,h) in nodeData)if(f!=null&&h!=null)Item(nodes,f.Point.Name,()=>Jump(h.Utc));
        m.IsOpen=true;
    }
}
