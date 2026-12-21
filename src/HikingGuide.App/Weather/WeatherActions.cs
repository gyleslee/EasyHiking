using System.Data;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Threading;
using System.IO;
using KeyCode=System.Windows.Input.Key;
using System.Windows.Interop;

namespace HikingGuide.App.Weather;
internal sealed partial class WeatherPanel
{
    sealed class RowLayout{
        public List<string> Order{get;set;}=[];
        public HashSet<string> Hide{get;set;}=[];
        public HashSet<string> Pin{get;set;}=[];
        public HashSet<string> Show{get;set;}=[];
        public Dictionary<string,double> Heights{get;set;}=[];
        public int Template{get;set;}=1;
        public RowLayout Copy()=>new(){Order=[..Order],Hide=[..Hide],Pin=[..Pin],Show=[..Show],Heights=new(Heights),Template=Template};
    }
    sealed class Workspace{
        public Dictionary<string,RowLayout> Pages{get;set;}=[];
        public Dictionary<string,RowLayout> Saved{get;set;}=[];
        public Dictionary<string,double[]> Windows{get;set;}=[];
        public HashSet<string> Hidden{get;set;}=[];
        public HashSet<string> Top{get;set;}=[];
        public HashSet<string> Fold{get;set;}=[];
        public List<string> Models{get;set;}=[];
        public int Step{get;set;}=1;
        public int Tab{get;set;}
        public int Unit{get;set;}
        public int Mode{get;set;}
        public int Metric{get;set;}
        public int NodeAxis{get;set;}
        public double Width{get;set;}=38;
        public double Height{get;set;}=410;
        public bool LeftOff{get;set;}
        public bool RightOff{get;set;}
        public bool Color{get;set;}=true;
        public bool Day{get;set;}=true;
        public bool Sun{get;set;}=true;
        public bool Lines{get;set;}=true;
        public bool NoZero{get;set;}
        public bool NightDetail{get;set;}=true;
        public HashSet<string> Open{get;set;}=[];
    }
    static MenuItem Item(ItemsControl menu,string label,Action click,bool? check=null){
        var b=new MenuItem{Header=label,IsCheckable=check.HasValue,IsChecked=check==true};
        b.Click+=(_,e)=>{e.Handled=true;click();};menu.Items.Add(b);return b;
    }
    static void Toggle(HashSet<string> set,string key){if(!set.Remove(key))set.Add(key);}
    static void Move(List<string> order,IEnumerable<string> ids,string from,string to,bool after){
        if(from==to)return;
        foreach(var id in ids)if(!order.Contains(id))order.Add(id);
        order.Remove(from);order.Insert(Math.Clamp(order.IndexOf(to)+(after?1:0),0,order.Count),from);
    }
    sealed partial class Board
    {
        public RowLayout L{
            get{
                if(!P.ui.Pages.TryGetValue(Key,out var l))P.ui.Pages[Key]=l=new(){Template=Key=="模型对比"?0:Key is "逐小时" or "曲线"?1:3};
                return l;
            }
        }
        bool Visible(string id)=>!L.Hide.Contains(id)&&(L.Show.Contains(id)||L.Template==3||setsOfFields[L.Template].Contains(id)||P.active?.Model is "空气质量" or "集合 GFS"&&Key is "逐小时" or "曲线"||Key=="营地夜间"&&id=="site");
        IEnumerable<string> Ordered(IEnumerable<string> values)=>values.OrderByDescending(L.Pin.Contains).ThenBy(k=>{
            int ix=L.Order.IndexOf(k);if(ix>=0)return ix;
            ix=Array.IndexOf(setsOfFields[L.Template],k);return ix>=0?1000+ix:2000;
        });
        void ArrangeFields(){
            foreach(var r in rows)available[r.Key]=r.Title;
            var dict=rows.ToDictionary(x=>x.Key);
            rows=Ordered(dict.Keys).Where(Visible).Select(k=>dict[k]).ToList();
            if(rows.Count==0&&dict.Count>0)rows.Add(dict.First().Value);
        }
        void Change(){P.Later();Reload();}
        public void Reorder(string from,string to,bool insertAfter){
            if(L.Pin.Contains(to))L.Pin.Add(from);else L.Pin.Remove(from);
            Move(L.Order,rows.Where(x=>!x.Group).Select(x=>x.Key),from,to,insertAfter);
        }
        LineRow? drag,drop;
        bool after,range,resize,moved;
        double startY,oldHeight;
        LineRow? Hit(Point pt)=>pt.Y<Header?null:rows.FirstOrDefault(r=>Offset(r)<=pt.Y&&Offset(r)+r.Height>pt.Y);
        public Board(WeatherPanel owner,string key){
            P=owner;Key=key;ClipToBounds=true;Focusable=true;
            ToolTipService.SetInitialShowDelay(this,200);ToolTipService.SetShowDuration(this,30000);
            X.ValueChanged+=(_,_)=>{InvalidateVisual();if(IsVisible&&timed)P.Sync(this);};
            Y.ValueChanged+=(_,_)=>InvalidateVisual();
            SizeChanged+=(_,_)=>{if(P.ui.Step==0&&step!=(ActualWidth<660?3:1)&&ActualWidth>0)Reload();else Bounds();};
            IsVisibleChanged+=(_,_)=>{if(IsVisible){Bounds();SelectTime(P.chosen,true);}};
            MouseLeave+=(_,_)=>{if(!IsMouseCaptured)P.Hover(this,-1);};
            MouseRightButtonUp+=(_,e)=>{var pt=e.GetPosition(this);Menu(Hit(pt),Index(pt.X));e.Handled=true;};
            KeyDown+=(_,e)=>{if(e.Key==KeyCode.C&&Keyboard.Modifiers.HasFlag(ModifierKeys.Control)){Copy(focus,selection,end);e.Handled=true;}};
            Loaded+=(_,_)=>{if(PresentationSource.FromVisual(this) is HwndSource src){hwnd=src;src.AddHook(Wheel);}};
            Unloaded+=(_,_)=>{hwnd?.RemoveHook(Wheel);hwnd=null;};
        }
        HwndSource? hwnd;
        IntPtr Wheel(IntPtr h,int msg,IntPtr wp,IntPtr lp,ref bool handled){
            if(msg==0x20E&&IsMouseOver&&IsVisible){X.Value+=Math.Sign((short)(wp.ToInt64()>>16))*W*3;handled=true;}return IntPtr.Zero;
        }
        protected override void OnMouseWheel(MouseWheelEventArgs e){
            var pt=e.GetPosition(this);
            int sign=Math.Sign(e.Delta);
            if(Keyboard.Modifiers.HasFlag(ModifierKeys.Control)){
                var pos=(X.Value+pt.X-Left)/W;
                P.WidthChange(P.ui.Width+sign*4);X.Value=pos*W-pt.X+Left;
            }else if(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)||Y.Maximum==0)X.Value-=sign*3*W;
            else Y.Value-=sign*68;
            e.Handled=true;
        }
        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e){
            Focus();var pt=e.GetPosition(this);var row=Hit(pt);
            if(cols.Count==0)return;
            if(pt.X<Left){
                if(row==null){Menu(null,-1);return;}
                drag=row;startY=pt.Y;oldHeight=row.Height;resize=Offset(row)+row.Height-pt.Y<5;moved=false;CaptureMouse();
            }else if(Index(pt.X) is int i&&i>=0&&i<cols.Count){
                focus=row;selection=end=i;range=true;CaptureMouse();InvalidateVisual();
                P.PickColumn(this,i,e.ClickCount==2);
            }
            e.Handled=true;
        }
        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e){
            if(drag is {} r){
                if(!resize&&moved&&drop is {} t&&t!=r){
                    if(r.Group&&t.Model!="")Move(P.ui.Models,P.VisibleModels().Select(x=>x.Model),r.Model,t.Model,after);
                    else if(!r.Group&&!t.Group&&r.Model==t.Model){
                        Reorder(r.Key,t.Key,after);
                    }
                }else if(!moved&&r.Group)Toggle(P.ui.Fold,r.Model);
                Change();
            }
            ReleaseMouseCapture();
        }
        protected override void OnLostMouseCapture(MouseEventArgs e){range=false;drag=drop=null;InvalidateVisual();}
        protected override void OnMouseMove(MouseEventArgs e){
            var pt=e.GetPosition(this);int i=Index(pt.X);var r=Hit(pt);
            if(range){end=Math.Clamp(i,0,Math.Max(0,cols.Count-1));InvalidateVisual();return;}
            if(drag!=null){
                if(Math.Abs(startY-pt.Y)>3)moved=true;
                if(resize){L.Heights[drag.Key]=Math.Clamp(oldHeight+pt.Y-startY,drag.Curve||BarKind(drag.Kind)?34:21,200);SizeRows();}
                else{
                    if(pt.Y<Header+20)Y.Value-=14;
                    if(pt.Y>ActualHeight-20)Y.Value+=14;
                    drop=r;after=r!=null&&pt.Y>Offset(r)+r.Height/2;
                }
                InvalidateVisual();return;
            }
            Cursor=pt.X<Left&&r!=null?Offset(r)+r.Height-pt.Y<5?Cursors.SizeNS:Cursors.SizeAll:Cursors.Hand;
            if(pt.X<Left||i<0||i>=cols.Count){P.Hover(this,-1);ToolTip=r==null?"右击设置显示要素":Title(r)+"\n拖动调整顺序，拖动下边缘改变行高，右击设置\n"+r.Tip;return;}
            P.Hover(this,i);
            ToolTip=cols[i].Full+"\n"+cols[i].Sun+(r==null?"":"\n"+Title(r)+"   "+(Raw(r,i)??"—")+"\n"+r.Explain?.Invoke(i)+"\n"+r.Tip);
        }
        public void SelectTime(DateTimeOffset? time,bool scroll){
            if(!time.HasValue||cols.Count==0)return;
            int i=cols.FindIndex(c=>c.Time==time);
            if(i<0&&timed)i=cols.FindIndex(c=>time>=c.Time&&time<c.Time?.AddHours(step));
            if(i<0&&Key=="多日"&&P.active is {} f)i=cols.FindIndex(c=>c.Data?[0].ToString()==TimeZoneInfo.ConvertTime(time.Value,f.Zone).ToString("yyyy-MM-dd"));
            selection=end=i;
            if(i>=0&&scroll&&ActualWidth>Left&&(Center(i)<Left||Center(i)>ActualWidth))X.Value=(i+.5)*W-X.ViewportSize/2;
            InvalidateVisual();
        }
        public void Highlight(int i){if(i==hover)return;hover=i;InvalidateVisual();}
        public void Align(DateTimeOffset time){
            int i=cols.FindIndex(c=>c.Time>=time);if(i>=0)X.Value=i*W;
        }
        public DateTimeOffset? FirstTime=>cols.Count==0?null:cols[Math.Clamp(Index(Left),0,cols.Count-1)].Time;
        void Menu(LineRow? r,int index){
            var m=new ContextMenu();
            if(r!=null){
                if(r.Model!="")P.ModelItems(m,r.Model);
                if(!r.Group&&r.Key!="overlay"&&!(Key=="模型对比"&&P.modes.SelectedIndex!=0)){
                    Item(m,L.Pin.Contains(r.Key)?"取消固定":"固定到顶部",()=>{Toggle(L.Pin,r.Key);Change();});
                    Item(m,"隐藏该行",()=>{L.Hide.Add(r.Key);Change();});
                    Item(m,"默认行高",()=>{L.Heights.Remove(r.Key);Change();});
                }
                if(!r.Group){
                    if(index>=0&&index<cols.Count)Item(m,"复制单元格",()=>Copy(r,index,index));
                    Item(m,"复制整行",()=>Copy(r,0,cols.Count-1));
                }
            }
            Item(m,"复制选中时间范围",()=>Copy(null,selection,end));
            Item(m,"复制可见数据",()=>Copy(null,Math.Max(0,Index(Left)),Math.Min(cols.Count-1,Index(ActualWidth)),true));
            Item(m,"按布局导出 Excel",ExportLayout);
            Item(m,"选择要素…",ChooseFields);
            Item(m,"显示全部",()=>{L.Hide.Clear();L.Template=3;Change();});
            Item(m,"恢复顺序及行高",()=>{L.Order.Clear();L.Pin.Clear();L.Heights.Clear();Change();});
            m.IsOpen=true;
        }
        public void ChooseFields(){
            if(available.Count==0){P.Info("请先加载数据");return;}
            var p=new StackPanel{Margin=new(12)};
            var win=P.Dialog(Key+" · 显示要素",p);
            var boxes=Ordered(available.Keys).ToDictionary(k=>k,k=>new CheckBox{Content=available[k],IsChecked=Visible(k),Margin=new(4)});
            var bar=Bar();Add(bar,P.Btn("全选",()=>{foreach(var c in boxes.Values)c.IsChecked=true;}),P.Btn("全不选",()=>{foreach(var c in boxes.Values)c.IsChecked=false;}),P.Btn("应用",()=>{
                if(!boxes.Values.Any(c=>c.IsChecked==true))return;
                foreach(var (k,c) in boxes){if(c.IsChecked==true){L.Show.Add(k);L.Hide.Remove(k);}else{L.Hide.Add(k);L.Show.Remove(k);}}
                Change();win.Close();
            }));p.Children.Add(bar);foreach(var c in boxes.Values)p.Children.Add(c);win.ShowDialog();
        }
        void Copy(LineRow? r,int start,int finish,bool visible=false){
            if(start<0||finish<0||cols.Count==0)return;
            int a=Math.Min(start,finish),b=Math.Min(cols.Count-1,Math.Max(start,finish));
            var lines=new List<string>();var ids=Enumerable.Range(a,b-a+1).ToArray();
            if(r==null||a!=b)lines.Add("要素\t"+string.Join('\t',ids.Select(i=>cols[i].Full)));
            foreach(var x in rows.Where(x=>!x.Group&&x.Key!="overlay"&&(r==null||x==r)&&(!visible||Offset(x)+x.Height>Header&&Offset(x)<ActualHeight)))
                lines.Add((r!=null&&a==b?"":x.Model+" "+Title(x)+"\t")+string.Join('\t',ids.Select(i=>Raw(x,i)?.ToString()??"")));
            try{Clipboard.SetText(string.Join(Environment.NewLine,lines));}catch(Exception ex){P.Info(ex.Message);}
        }
        public DataTable LayoutTable(){
            var t=new DataTable("横向"+Key);t.Columns.Add("模型 / 要素");
            foreach(var col in cols){
                var name=col.Full;int i=1;while(t.Columns.Contains(name))name=col.Full+" #"+(++i);
                t.Columns.Add(name,typeof(object));
            }
            foreach(var x in rows.Where(x=>!x.Group&&x.Key!="overlay"))t.Rows.Add([(Title(x).StartsWith(x.Model,StringComparison.Ordinal)?Title(x):x.Model+" "+Title(x)).Trim(),..Enumerable.Range(0,cols.Count).Select(i=>Raw(x,i))]);
            return t;
        }
        public void ExportLayout(){
            if(cols.Count==0)return;
            if(cols.Count>=16384){P.Info("超过 Excel 列数限制，请缩短日期范围或增加间隔");return;}
            var dlg=new Microsoft.Win32.SaveFileDialog{Filter="Excel|*.xlsx",FileName=Key+"-横向.xlsx"};
            if(dlg.ShowDialog()!=true)return;
            var tables=new List<DataTable>{LayoutTable()};if(P.sheets.TryGetValue("来源",out var source))tables.Add(source.Copy());
            P.Run(async ct=>{await Task.Run(()=>WeatherExcel.Write(dlg.FileName,tables,ct),ct);P.Info("已导出 "+dlg.FileName);});
        }
    }
}
