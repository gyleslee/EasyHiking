using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using System.Windows.Controls;

namespace HikingGuide.App.Weather;
internal sealed partial class WeatherPanel
{
    internal async Task CheckPanelLayout(string folder,Action<string> log){
        void Check(bool ok,string label){if(!ok)throw new IOException(label);log("OK "+label);}
        var site=new Site("广州",23.13,113.26,40,"手动");
        offline.IsChecked=true;
        Open(site,"搜索结果关注");
        Check(opt.Favorites.First().Name=="广州","直接关注地物名称");
        void Respond(string? value){
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(()=>{
                var win=System.Windows.Application.Current.Windows.OfType<Window>().First(w=>w.Title.Contains("天气关注"));
                var input=FavoritesPanel.Descendants<TextBox>(win).First();
                if(value!=null)input.Text=value;
                win.DialogResult=value!=null;
            }));
        }
        Respond("广州测试点");((MenuItem)sites.ContextMenu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(WeatherCache.Read<Options>(config)?.Favorites.First().Name=="广州测试点","关注右键改名保存");
        Respond("广州");Set(site with{Name="地图位置",Lat=23.14});Favorite();Check(opt.Favorites.First().Name=="广州","新增关注命名");
        Set(site);Respond(null);Favorite();Check(opt.Favorites.Last().Name=="广州测试点","取消改名");
        var start=new DateTimeOffset(2026,12,19,0,0,0,TimeSpan.FromHours(8));
        var time=Enumerable.Range(0,72).Select(i=>start.AddHours(i).ToUnixTimeSeconds()).ToArray();
        var body=System.Text.Json.JsonSerializer.Serialize(new{latitude=23.13,longitude=113.26,timezone="Asia/Shanghai",elevation=40,hourly=new{time,weather_code=time.Select((_,i)=>new[]{0,2,3,55,67,75,95,61}[i%8]),temperature_2m=time.Select((_,i)=>12+i%9),precipitation=time.Select((_,i)=>i%4),wind_speed_10m=time.Select(_=>3)}});
        opt.Compare="Best Match,ECMWF IFS";
        foreach(var model in opt.Compare.Split(',')){
            var (id,days)=Providers.Models[model];
            var url=$"https://api.open-meteo.com/v1/forecast?latitude=23.13000&longitude=113.26000&timezone=auto&timeformat=unixtime&elevation=40&models={id}&forecast_days={days}&wind_speed_unit=ms&hourly="+(model=="Best Match"?string.Join(',',Providers.Fields.Keys.Take(23)):Providers.Basic);
            var file=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("v1:"+url)))+".raw";
            WeatherCache.Save(Path.Combine(WeatherCache.Root,file),new Snapshot(body,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow.AddHours(1),null,null));
        }
        Render(await Providers.Fetch(site,"Best Match",false,true,default));
        await Task.Delay(400);
        Check(boards["逐小时"].Zone=="北京时间"&&ZoneText("Asia/Kathmandu")=="Asia/Kathmandu","当地时区");
        async Task Shot(string name){
            await Task.Delay(300);UpdateLayout();
            var img=new RenderTargetBitmap((int)ActualWidth,(int)ActualHeight,96,96,PixelFormats.Pbgra32);
            img.Render(this);var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(img));
            using var file=File.Create(Path.Combine(folder,name+".png"));enc.Save(file);
        }
        WidthChange(32);await Shot("hourly");tabs.SelectedIndex=1;await Shot("daily");
        tabs.SelectedIndex=3;
        for(int i=0;i<50&&task!=null;i++)await Task.Delay(100);
        Check(comparisons.Count==2,"切换自动比较 "+status.Text);
        modes.SelectedIndex=0;await Shot("groups");modes.SelectedIndex=2;await Shot("overlay");tabs.SelectedIndex=9;await Shot("risk");
        var book=new[]{"逐小时","多日","模型对比","来源"}.Select(k=>ExportTable(k)).ToList();
        Check(book[0].Columns.Count==73&&book[0].Rows[0][1].ToString()=="晴","横向导出天气行");
        Check(ExportTable("逐小时","","气温").Rows.Count==1,"按要素筛选");
        WeatherExcel.Write(Path.Combine(folder,"天气.xlsx"),book,default);
    }
    internal async Task CheckWorkspace(string folder,Action<string> log,bool route=false){
        void Check(bool ok,string desc){if(!ok)throw new IOException(desc);log("OK "+desc);}
        async Task Shot(int index,string name,double scale=1){
            tabs.SelectedIndex=index;
            await Task.Delay(260);UpdateLayout();
            var board=CurrentBoard!;
            Check(board.cols.Count>0&&board.rows.Count>0&&board.ActualHeight>60,$"{name} {board.cols.Count}×{board.rows.Count} {ActualWidth:F0}×{ActualHeight:F0}");
            var img=new RenderTargetBitmap((int)Math.Ceiling(ActualWidth*scale),(int)Math.Ceiling(ActualHeight*scale),96*scale,96*scale,PixelFormats.Pbgra32);
            img.Render(this);var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(img));
            using var file=File.Create(Path.Combine(folder,name+".png"));enc.Save(file);
        }
        Float(null);
        var win=floating["天气"];win.WindowState=WindowState.Normal;
        if(route){
            await Shot(4,"history");await Shot(5,"monthly");
            await Shot(6,"nodes");await Shot(7,"trip");if(nightHours.Count>0)await Shot(8,"camp");
            win.Close();return;
        }
        var f=active!;var hour=boards["逐小时"];
        if(hour.L.Order.Count>0){
            Check(hour.L.Order.IndexOf(Wind)<hour.L.Order.IndexOf(Temp)&&Math.Abs(win.Width-1250)<5&&Math.Abs(win.Left-36)<6,"restart bounds and field order");
            hour.L.Order.Clear();hour.Reload();
        }
        win.Width=1250;win.Height=685;win.Left=36;win.Top=42;
        ui.RightOff=ui.LeftOff=true;Sides();
        await Shot(0,"hourly");
        Check(hour.cols.Count==f.Hours.Count&&hour.rows.Any(r=>r.Key==Temp),"hourly axis");
        Check(hour.marks.Count>0,"sun lines "+hour.marks[0]);
        Check(hour.cols.Select(c=>c.Time).SequenceEqual(f.Hours.Select(h=>(DateTimeOffset?)h.Utc)),"all hourly UTC stamps");
        ui.Step=3;RefreshAll();
        Check(hour.cols.Count==(f.Hours.Count+2)/3&&hour.rows.First(x=>x.Key==Rain).Read(1) as double?==f.Hours[3][Rain],"3h raw rain");
        ui.Step=1;RefreshAll();
        await Shot(11,"difference");
        await Shot(1,"daily");await Shot(2,"curves");await Shot(9,"risk");
        await Shot(3,"groups");
        var model=boards["模型对比"];
        var network=WeatherCache.Requests;
        model.X.Value=16*ui.Width;
        Check(model.FirstTime==model.cols[16].Time,"scroll position");
        PickColumn(model,19,false);Check(chosen==model.cols[19].Time,"select time");
        model.X.Value=0;
        Check(weatherSame(),"time interactions without fetch");
        bool weatherSame()=>WeatherCache.Requests==network;
        log("models "+string.Join(",",comparisons.Select(x=>x.Model)));
        if(comparisons.Count>1){
            Toggle(ui.Fold,comparisons[0].Model);Toggle(ui.Top,comparisons[1].Model);RefreshAll();
            Check(VisibleModels()[0]==comparisons[1]&&boards["模型对比"].rows.Count(r=>r.Model==comparisons[0].Model)==1,"pin fold");
            ui.Fold.Clear();ui.Top.Clear();RefreshAll();
        }
        modes.SelectedIndex=1;await Shot(3,"elements");
        modes.SelectedIndex=2;await Shot(3,"overlay");modes.SelectedIndex=0;
        win.WindowState=WindowState.Maximized;await Shot(3,"max");
        win.WindowState=WindowState.Normal;
        foreach(var (width,height) in new[]{(1366,768),(1920,1080),(2560,1440)})
            foreach(double scale in new[]{1,1.25,1.5}){
                win.Width=width/scale;win.Height=height/scale;
                await Shot(0,$"size-{width}-{(int)(scale*100)}",scale);
            }
        win.Width=1250;win.Height=685;win.Left=36;win.Top=42;
        await Task.Delay(150);
        hour.Reorder(Wind,Temp,false);hour.Reload();
        Check(hour.rows.FindIndex(x=>x.Key==Wind)<hour.rows.FindIndex(x=>x.Key==Temp),"row order");
        await Shot(0,"sorted");WeatherExcel.Write(Path.Combine(folder,"横向.xlsx"),[hour.LayoutTable(),sheets["来源"]],default);
        Float((TabItem)tabs.Items[2]);Float((TabItem)tabs.Items[2]);Check(floating.Count==2,"single child");floating["曲线"].Close();
        win.Close();Check(host.WeatherTab.Content==this&&active==f&&weatherSame(),"dock retains data without fetch");
        Float(null);await Task.Delay(220);
        Check(Math.Abs(floating["天气"].Width-1250)<5,"restore width");floating["天气"].Close();Flush();
    }
    internal async Task TestHistory(string folder,Action<string> log){
        to.SelectedDate=from.SelectedDate!.Value.AddDays(2);
        await History(default);
        log($"history rows {boards["历史"].cols.Count} months {boards["月统计"].cols.Count}");
    }
    internal void CheckReload(Action<string> log){
        if(ui.Windows.TryGetValue("天气",out var b))log("RESTORE "+string.Join(',',b)+" "+string.Join(',',boards["逐小时"].L.Order));
    }
}
