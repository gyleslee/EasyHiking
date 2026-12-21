using System.Windows;
using System.Windows.Controls;
using System.IO;
using System.Text.Json;
using System.Globalization;

namespace HikingGuide.App.Weather;
internal sealed partial class WeatherPanel
{
    Window Dialog(string name,Panel p)=>new(){Owner=host,Title=name,Content=new ScrollViewer{Content=p,MaxHeight=560,VerticalScrollBarVisibility=ScrollBarVisibility.Auto},Width=500,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner};
    void Settings(){
        var p=new StackPanel{Margin=new(12)};var win=Dialog("天气来源与风险规则",p);
        string[] preset=["普通山地","高海拔","山脊","冬季露营","夏季","自定义"];
        string[] values=["10,15,0,32,5,2,1000,1000,7,5","8,12,-5,28,3,1,1500,800,6,4","7,10,3,30,4,2,1200,600,7,4","8,12,-10,30,2,1,800,800,7,5","10,15,10,30,5,2,1000,600,6,5"];
        var risk=Choice(preset);risk.SelectedItem=opt.Risk;
        var limits=Box(opt.Limits,410);
        var priority=Box(opt.Priority,410);
        var tripSource=Choice(["跟随工具栏",..Providers.Models.Keys.Take(8)]);
        tripSource.SelectedItem=opt.TripSource;
        var fill=new CheckBox{Content="仅同网格、同海拔、同一时刻补充瞬时缺项（增加查询）",IsChecked=opt.Fill};
        risk.SelectionChanged+=(_,_)=>{if(risk.SelectedIndex is >=0 and <5)limits.Text=values[risk.SelectedIndex];};
        var checks=Providers.Models.Keys.Take(8).Select(x=>new CheckBox{Content=x,IsChecked=opt.Compare.Split(',').Contains(x)}).ToList();
        var wrap=Bar();foreach(var check in checks)Add(wrap,check);
        var warning=new TextBlock{Foreground=System.Windows.Media.Brushes.Firebrick};
        Add(p,"自动选源及补全顺序（下列模型原名，用英文逗号分隔）",priority,fill,"行程专用来源",tripSource,"Open-Meteo 免费 API 仅限非商业用途。","MET Norway / NWS 请求附易行项目网址及开发者联系邮箱。","多模型对比（至少两项）",wrap,"风险模板 · 仅用于个人提醒，不是通用安全标准",risk,"逗号分隔：风速、阵风(m/s)、低温、高温(°C)、降水(mm/h)、","新雪(cm/h)、能见度(m)、CAPE(J/kg)、紫外线、模型温差(°C)",limits,warning,Btn("保存",()=>{
            var a=limits.Text.Split(',');
            if(a.Length!=10||a.Any(x=>!double.TryParse(x,NumberStyles.Float,CultureInfo.InvariantCulture,out var n)||!double.IsFinite(n))||checks.Count(x=>x.IsChecked==true)<2){warning.Text="请核对十个阈值和模型选择";return;}
            var order=priority.Text.Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
            if(order.Length==0||order.Any(x=>!Providers.Models.Keys.Take(8).Contains(x))){warning.Text="请核对模型原名";return;}
            opt.TripSource=tripSource.Text;opt.Priority=string.Join(',',order);opt.Fill=fill.IsChecked==true;
            opt.Compare=string.Join(',',checks.Where(x=>x.IsChecked==true).Select(x=>x.Content));
            opt.Limits=limits.Text;opt.Risk=risk.SelectedIndex is >=0 and <5&&values[risk.SelectedIndex]==limits.Text?risk.Text:"自定义";
            Save();win.Close();if(active!=null)Render(active);
        }));
        win.ShowDialog();
    }
    async Task Alerts(CancellationToken ct){
        var p=Current();string url;
        await host.WeatherMap.WeatherScript("warnings");
        ct.ThrowIfCancellationRequested();
        bool hk=p.Lat is >=22.13 and <=22.57&&p.Lon is >=113.82 and <=114.45;
        if(hk)url="https://data.weather.gov.hk/weatherAPI/opendata/weather.php?dataType=warnsum&lang=sc";
        else if(p.Lat is >=24 and <=50&&p.Lon is >=-125 and <=-66)url=FormattableString.Invariant($"https://api.weather.gov/alerts/active?point={p.Lat:F4},{p.Lon:F4}");
        else throw new IOException("该坐标尚未接入官方预警，请查询当地气象部门。");
        var snap=await WeatherCache.Get(url,true,Offline,ct,hk?"":opt.Contact);
        using var doc=JsonDocument.Parse(snap.Body);
        var names=hk?doc.RootElement.EnumerateObject().Select(x=>x.Value.Str("name")+" "+x.Value.Str("actionCode")+" "+x.Value.Str("issueTime")):
            doc.RootElement.GetProperty("features").EnumerateArray().Select(x=>x.GetProperty("properties").Str("headline"));
        details.Text=(hk?"香港天文台 · 全港警告摘要":"美国 NWS · 点位预警")+$"\n{p.Key}\n{snap.Fetched:u} {snap.State} {(snap.Old?"已过期":"")}\n"+string.Join("\n",names.DefaultIfEmpty("未返回记录，请核对官方发布"));
        if(!hk&&!snap.Old){
            var features=doc.RootElement.GetProperty("features").EnumerateArray()
                .Where(x=>x.TryGetProperty("geometry",out var g)&&g.ValueKind==JsonValueKind.Object&&g.Str("type") is "Polygon" or "MultiPolygon")
                .Select(x=>new{type="Feature",geometry=x.GetProperty("geometry"),properties=new{expires=x.GetProperty("properties").Str("expires")}}).ToArray();
            ct.ThrowIfCancellationRequested();
            if(features.Length>0)await host.WeatherMap.WeatherScript("warnings",features);
            details.Text+="\n官方区域边界数 "+features.Length+"，仅显示附带有效边界的预警。";
        }
        Info("官方信息与本地风险规则分开显示");
    }
    internal System.Data.DataTable ExportTable(string key,string match="",string fields=""){
        if(key=="来源")return sheets[key].Copy();
        var t=boards[key].LayoutTable();
        if(t.Columns.Count>16384)throw new InvalidOperationException("超过 Excel 列数限制，请缩短日期范围或增加间隔");
        var names=fields.Split([',','，'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        bool Matches(object? v)=>v?.ToString()?.Contains(match,StringComparison.OrdinalIgnoreCase)==true;
        var rows=t.Rows.Cast<System.Data.DataRow>().ToArray();
        var rowHit=rows.Any(r=>Matches(r[0]));
        var columnHit=t.Columns.Cast<System.Data.DataColumn>().Skip(1).Any(c=>Matches(c.ColumnName)||rows.Any(r=>Matches(r[c])));
        for(int i=t.Columns.Count-1;i>0;i--)
            if((columnHit||!rowHit)&&!Matches(t.Columns[i].ColumnName)&&!rows.Any(r=>Matches(r[i])))t.Columns.RemoveAt(i);
        foreach(var row in rows)
            if((rowHit&&!Matches(row[0]))||(names.Length>0&&!names.Any(name=>row[0].ToString()!.Contains(name))))t.Rows.Remove(row);
        return t;
    }
    void Export(){
        var p=new StackPanel{Margin=new(12)};var win=Dialog("导出天气 Excel",p);
        var checks=sheets.Values.Where(x=>x.Rows.Count>0).Select(x=>new CheckBox{Content=x.TableName,IsChecked=true}).ToList();
        if(checks.Count==0){Info("请先查询天气");return;}
        if(active!=null)checks.Add(new CheckBox{Content="曲线",IsChecked=tabs.SelectedIndex==2});
        var match=Box("",360);var cols=Box("",360);
        foreach(var check in checks)Add(p,check);
        Add(p,"按日期、节点或模型筛选（留空为全部）",match,"只导出名称包含以下文字的要素（逗号分隔，留空为全部）",cols,Btn("选择文件…",()=>{
            var dialog=new Microsoft.Win32.SaveFileDialog{Filter="Excel 工作簿|*.xlsx",FileName="易行天气.xlsx"};
            if(dialog.ShowDialog(win)!=true)return;
            var tables=new List<System.Data.DataTable>();
            foreach(var check in checks.Where(x=>x.IsChecked==true||x.Content.ToString()=="来源")){
                var t=ExportTable((string)check.Content,match.Text.Trim(),cols.Text);
                if(t.Rows.Count>0&&t.Columns.Count>1)tables.Add(t);
            }
            if(!tables.Any(t=>t.TableName!="来源")){MessageBox.Show(win,"请选择有匹配数据的工作表");return;}
            win.Close();Run(async ct=>{await Task.Run(()=>WeatherExcel.Write(dialog.FileName,tables,ct),ct);Info("已导出 "+dialog.FileName);});
        }));
        win.ShowDialog();
    }
}
