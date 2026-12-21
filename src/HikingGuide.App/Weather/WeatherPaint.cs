using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Globalization;
namespace HikingGuide.App.Weather;

internal sealed partial class WeatherPanel
{
    FrameworkElement CreateBoard(string name){
        var panel=new DockPanel();
        var board=boards[name]=new Board(this,name);
        DockAt(panel,board.X,Dock.Bottom);DockAt(panel,board.Y,Dock.Right);
        panel.Children.Add(board);
        return panel;
    }
    sealed partial class Board:FrameworkElement
    {
        readonly WeatherPanel P;
        public readonly string Key;
        public readonly ScrollBar X=new(){Orientation=Orientation.Horizontal,SmallChange=45},Y=new(){Orientation=Orientation.Vertical,SmallChange=28};
        const double Header=44;
        double Left=>Math.Min(ActualWidth*.42,Key=="模型对比"&&P.modes.SelectedIndex>0?216:146);
        double W=>Math.Max(P.ui.Width,Key switch{"节点天气" or "营地夜间"=>90,"月统计"=>70,"多日"=>64,"行程汇总"=>76,_=>0});
        double Center(int i)=>Left+(i+.5)*W-X.Value;
        int Index(double x)=>(int)Math.Floor((x-Left+X.Value)/W);
        double total;
        int hover=-1,selection=-1,end=-1;
        LineRow? focus;
        bool Frozen(LineRow r)=>Key!="模型对比"&&L.Pin.Contains(r.Key)&&r.Top+r.Height<=ActualHeight-Header-28;
        double Offset(LineRow r)=>Header+r.Top-(Frozen(r)?0:Y.Value);
        IEnumerable<LineRow> PaintRows()=>rows.OrderBy(Frozen);
        static readonly Brush Ink=Paint(0x19364B),Sub=Paint(0x496576),Divider=Paint(0xD5E2E9),Teal=Paint(0x007878),HeaderBg=Paint(0xECF4F8),Night=Paint(0xE7EFF9),Orange=Paint(0xD76520);
        static readonly Brush[] seriesColors=[Teal,Orange,Brushes.MediumVioletRed,Brushes.SlateBlue,Brushes.Olive,Brushes.SteelBlue,Brushes.Brown,Brushes.Black];
        static Brush Paint(int c,byte opacity=255){
            var b=new SolidColorBrush(Color.FromArgb(opacity,(byte)(c>>16),(byte)(c>>8),(byte)c));b.Freeze();return b;
        }
        readonly Dictionary<(string,double,Brush,bool),FormattedText> cache=[];
        readonly Dictionary<(string,int),Brush> tints=[];
        static readonly Typeface plain=new("Microsoft YaHei UI"),bold=new(new FontFamily("Microsoft YaHei UI"),FontStyles.Normal,FontWeights.SemiBold,FontStretches.Normal);
        void Text(DrawingContext dc,string s,double x,double y,double width,Brush? color=null,double size=12,bool left=false,bool strong=false){
            if(width<=1||s.Length==0)return;
            color??=Ink;
            if(s.Length>90)s=s[..89]+"…";
            var key=(s,size,color,strong);
            if(!cache.TryGetValue(key,out var ft)){
                if(cache.Count>3000)cache.Clear();
                ft=new(s,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,strong?bold:plain,size,color,VisualTreeHelper.GetDpi(this).PixelsPerDip);
                cache[key]=ft;
            }
            if(ft.Width>width){
                if(width/ft.Width>=.72||double.TryParse(s,out _)){
                    dc.PushTransform(new ScaleTransform(width/ft.Width,1,x,y));dc.DrawText(ft,new(x,y-ft.Height/2));dc.Pop();return;
                }
                ft=new(s,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,plain,size,color,VisualTreeHelper.GetDpi(this).PixelsPerDip){MaxTextWidth=width,MaxLineCount=1,Trimming=TextTrimming.CharacterEllipsis};
            }
            dc.DrawText(ft,new(left?x:x+(width-ft.Width)/2,y-ft.Height/2));
        }
        static void Box(DrawingContext d,Brush b,double x,double y,double w,double h){
            if(w>0&&h>0)d.DrawRectangle(b,null,new Rect(x,y,w,h));
        }
        static void Stroke(DrawingContext d,Brush b,double x,double y,double u,double v,double thick=1,bool dashed=false){
            var pen=new Pen(b,thick);if(dashed)pen.DashStyle=DashStyles.Dash;
            d.DrawLine(pen,new(x,y),new(u,v));
        }
        static bool BarKind(string k)=>k is Rain or "rain" or Snow or "newRain" or "oldRain" or "newSnow" or "oldSnow" or "walkRain" or "walkSnow" or "peakRain" or "peakSnow";
        static bool Speed(LineRow r)=>r.Title.Contains("m/s");
        double Factor=>P.ui.Unit switch{1=>3.6,2=>3600d/1852,_=>1};
        string Title(LineRow r)=>r.Title.Replace("m/s",new[]{"m/s","km/h","kt"}[P.ui.Unit]);
        object? Raw(LineRow r,int i)=>r.Read(i) is double n&&Speed(r)?n*Factor:r.Read(i);
        string Display(LineRow r,int i){
            var v=Raw(r,i);
            if(v is double n){
                if(n==0&&BarKind(r.Kind)&&P.ui.NoZero)return "";
                return n.ToString("0.##");
            }
            if(v==null)return "—";
            if(r.Key=="risk")return v.ToString()==""?"·":"⚠";
            return v.ToString()!;
        }
        Brush Tint(LineRow r,double n){
            string kind=r.Curve&&Title(r).Contains("°C")?"heat":Speed(r)?"wind":r.Kind;
            var t=kind switch{
                "heat"=>(n+24)/66,"wind"=>n/23,"visibility"=>1-n/6000,"uv_index"=>n/12,"cape"=>n/2600,
                "snow_depth"=>n/1.5,"precipitation_probability" or "relative_humidity_2m" or "wet"=>n/100,
                _ when kind.StartsWith("cloud_cover")=>n/100,_=>-1};
            int q=(int)Math.Round(Math.Clamp(t,0,1)*100);
            if(tints.TryGetValue((kind,q),out var b))return b;
            if(kind=="heat"){
                int[] palette=[0xAC85E2,0x639DF0,0x47C9E5,0x65D4A5,0xFFDA64,0xFF9854,0xEF5959];
                double u=q*.06;int j=Math.Min(5,(int)u);
                int C(int shift)=>(int)Math.Round(((palette[j]>>shift)&255)*(1-u+j)+((palette[j+1]>>shift)&255)*(u-j));
                b=Paint((C(16)<<16)+(C(8)<<8)+C(0),110);
            }else b=Paint(kind switch{"wind"=>q>62?0xF39051:0x45BEA7,"visibility" or "uv_index" or "cape"=>0xF17854,_ when kind.StartsWith("cloud")=>0x627990,_=>0x449CE0},(byte)(q*1.15));
            return tints[(kind,q)]=b;
        }
        public void ResizeRows()=>SizeRows();
        void SizeRows(){
            total=0;
            foreach(var r in rows){
                r.Top=total;
                var fallback=r.Group?24:r.Key=="overlay"?112:Key=="曲线"&&r.Curve?92:r.Curve?Key=="模型对比"?41:51:BarKind(r.Kind)?36:26;
                r.Height=Math.Clamp(L.Heights.GetValueOrDefault(r.Key,fallback),20,200);
                if(r.Key=="sky"&&P.ui.Color)r.Height=Math.Max(r.Height,W<46?56:44);
                total+=r.Height;
            }
            foreach(var group in rows.Where(r=>!r.Group&&(r.Curve||BarKind(r.Kind)||r.Key=="overlay")).GroupBy(r=>r.Kind)){
                var lo=double.MaxValue;var hi=double.MinValue;
                foreach(var r in group.Where(r=>r.Key is not "spread" and not "overlay"))
                    for(int i=0;i<cols.Count;i++)if(r.Read(i) is double n){lo=Math.Min(n,lo);hi=Math.Max(n,hi);}
                if(lo>hi){lo=0;hi=1;}
                if(BarKind(group.Key)){lo=0;hi=Math.Max(1,hi);}
                else if(hi-lo<6){lo=(hi+lo)/2-3;hi=lo+6;}
                foreach(var r in group){r.Min=lo;r.Max=hi;}
            }
            Bounds();
        }
        public void Bounds(){
            X.ViewportSize=Math.Max(0,ActualWidth-Left);X.Maximum=Math.Max(0,W*cols.Count-X.ViewportSize);
            Y.ViewportSize=Math.Max(0,ActualHeight-Header);Y.Maximum=Math.Max(0,total-Y.ViewportSize);
            X.LargeChange=X.ViewportSize;Y.LargeChange=Y.ViewportSize;
        }
        protected override void OnDpiChanged(DpiScale oldDpi,DpiScale newDpi){base.OnDpiChanged(oldDpi,newDpi);cache.Clear();InvalidateVisual();}
        static void Icon(DrawingContext d,string sky,bool night,double x,double y){
            var s=sky.ToLowerInvariant();
            bool Has(string a,string b)=>s.Contains(a)||s.Contains(b);
            bool storm=Has("雷","thunder"),rain=Has("雨","rain"),snow=Has("雪","snow")||s.Contains("sleet"),fog=Has("雾","fog");
            if(Has("晴","clear")||Has("多云","partly")||s.Contains("fair")){
                d.DrawEllipse(night?Brushes.SlateBlue:Brushes.Orange,null,new(x-3,y-2),6,6);
                if(night)d.DrawEllipse(Night,null,new(x,y-4),5,5);
                else for(int j=0;j<8;j++){double a=j*Math.PI/4;Stroke(d,Orange,x-3+7*Math.Cos(a),y-2+7*Math.Sin(a),x-3+9*Math.Cos(a),y-2+9*Math.Sin(a));}
                if(s=="晴"||s.Contains("clear"))return;
            }
            if(fog){for(int j=-1;j<=1;j++)Stroke(d,Sub,x-9,y+j*4,x+9,y+j*4,2);return;}
            Brush cloud=storm||s.Contains("heavy")?Ink:Brushes.SlateGray;
            d.DrawEllipse(cloud,null,new(x,y-3),6,6);d.DrawRoundedRectangle(cloud,null,new(x-10,y-2,21,7),4,4);
            if(storm){Stroke(d,Orange,x+2,y,x-2,y+6,2);Stroke(d,Orange,x-2,y+6,x+3,y+5,2);Stroke(d,Orange,x+3,y+5,x,y+11,2);}
            else for(int j=-1;j<=1;j++){
                if(snow)d.DrawEllipse(Brushes.MediumSlateBlue,null,new(x+j*6,y+8),1.6,1.6);
                if(rain||s.Contains("sleet"))Stroke(d,Brushes.DodgerBlue,x+j*6+2,y+6,x+j*6,y+10,s.Contains("heavy")?2.5:1.4);
            }
        }
        void Cell(DrawingContext d,LineRow r,int i,double y){
            double x=Center(i),h=r.Height,l=x-W/2;
            var v=r.Read(i);string text=Display(r,i);
            if(r.Key is "eta" or "validTime" or "start" or "end"&&text.Length>=16)text=text[5..16];
            if(r.Key=="position"&&text.Length>8){var split=text.Split(',');if(split.Length==2)text=split[0]+" / "+split[1];}
            if(P.ui.Color&&v is double n){
                Box(d,Tint(r,n),l,y,W,h);
                if(BarKind(r.Kind)&&n>0){
                    var bh=Math.Max(2,(h-17)*n/r.Max);
                    Box(d,r.Title.Contains('雪')?Brushes.MediumPurple:Brushes.DodgerBlue,l+W*.24,y+h-bh,W*.52,bh);
                }
                if(r.Kind==Dir){
                    d.PushTransform(new RotateTransform(n+180,x,y+h/2));
                    Stroke(d,Teal,x,y+h/2+8,x,y+h/2-8,2);
                    foreach(int sign in new[]{-1,1})Stroke(d,Teal,x,y+h/2-8,x+sign*5,y+h/2-2,2);
                    d.Pop();return;
                }
            }
            if(Key=="风险"&&P.ui.Color)Box(d,text switch{"!"=>Brushes.MistyRose,"·"=>Paint(0x87C8A1,32),_=>HeaderBg},l+1,y+1,W-2,h-2);
            if(r.Key=="sky"&&v!=null&&P.ui.Color){
                var sky=v.ToString()!;
                if(sky.Length==0)return;
                Icon(d,sky,cols[i].Night,x,y+13);
                var split=sky.Length*10>W-2 && sky.Length>1;
                var mid=split?(sky.Length+1)/2:sky.Length;
                var size=Math.Min(11,(W-2)/mid);
                Text(d,sky[..mid],l+1,y+26+(h-26)/2-(split?6:0),W-2,Ink,size);
                if(split)Text(d,sky[mid..],l+1,y+26+(h-26)/2+6,W-2,Ink,size);
                return;
            }
            if(r.Key=="overlay")return;
            Text(d,text,l+1,y+(P.ui.Color&&(r.Curve||BarKind(r.Kind))?9:h/2),W-2,text is "!" or "⚠"?Brushes.Firebrick:Ink,12,false,r.Curve||text=="!");
        }
        void Curve(DrawingContext d,LineRow r,int first,int last,double top,Func<int,object?> read,Brush brush){
            double bottom=top+r.Height-4;
            double Pos(double n)=>bottom-(n-r.Min)/(r.Max-r.Min)*(r.Height-24);
            if(r.Height<28)return;
            if(r.Min<0&&r.Max>0)Stroke(d,Sub,Left,Pos(0),ActualWidth,Pos(0),.7,true);
            Point? prev=null;
            for(int i=Math.Max(0,first-1);i<=Math.Min(cols.Count-1,last+1);i++){
                if(read(i) is not double v){prev=null;continue;}
                if(i>0&&timed&&cols[i].Time-cols[i-1].Time!=TimeSpan.FromHours(step))prev=null;
                Point p=new(Center(i),Pos(v));
                if(prev is {} a){
                    if(r.Key!="overlay"){
                        var grad=new LinearGradientBrush(Color.FromArgb(62,0,113,133),Colors.Transparent,90);
                        var area=new StreamGeometry();using(var ctx=area.Open()){ctx.BeginFigure(a,true,true);ctx.LineTo(p,true,false);ctx.LineTo(new(p.X,bottom),true,false);ctx.LineTo(new(a.X,bottom),true,false);}
                        d.DrawGeometry(grad,null,area);
                    }
                    Stroke(d,brush,a.X,a.Y,p.X,p.Y,1.7);
                }
                d.DrawEllipse(brush,null,p,1.85,1.85);prev=p;
            }
        }
        protected override void OnRender(DrawingContext d){
            double width=ActualWidth,height=ActualHeight;
            Box(d,Brushes.White,0,0,width,height);
            if(width<20||height<10)return;
            if(cols.Count==0){Text(d,"暂无数据 · 请先查询或运行分析",12,24,width-22,Sub,13,true);return;}
            int first=Math.Max(0,Index(Left)),last=Math.Min(cols.Count-1,Index(width));
            d.PushClip(new RectangleGeometry(new Rect(Left,0,width-Left,height)));
            for(int i=first;i<=last;i++){
                double x=Center(i)-W/2;
                if(P.ui.Day&&cols[i].Night)Box(d,Night,x,0,W,height);
                if(i==hover||i==selection)Box(d,Paint(0x2196E0,35),x,0,W,height);
            }
            d.PushClip(new RectangleGeometry(new(0,Header,width,Math.Max(0,height-Header))));
            foreach(var r in PaintRows()){
                double y=Offset(r);
                if(y+r.Height<=Header||y>height)continue;
                if(Frozen(r))Box(d,Brushes.White,Left,y,width,r.Height);
                if(r.Group){
                    Box(d,HeaderBg,Left,y,width,r.Height);
                    Text(d,r.Tip.Split('\n')[0],Left+8,y+r.Height/2,width-Left-12,Teal,12,true,true);
                }else{
                    for(int i=first;i<=last;i++)Cell(d,r,i,y);
                    if(r.Key=="overlay"){int j=0;foreach(var pair in overlay)Curve(d,r,first,last,y,pair.Read,seriesColors[j++%8]);}
                    else if(P.ui.Color&&r.Curve&&r.Key!="spread")Curve(d,r,first,last,y,r.Read,Teal);
                }
                Stroke(d,Divider,Left,y+r.Height,width,y+r.Height);
            }
            d.Pop();
            Box(d,HeaderBg,Left,0,width,Header);
            for(int i=first;i<=last;i++){
                double x=Center(i)-W/2;
                if(i==first||cols[i].Day!=cols[i-1].Day){
                    int j=i+1;while(j<cols.Count&&cols[j].Day==cols[i].Day)j++;
                    var start=Math.Max(Left,x);
                    double w=Center(j)-W/2-start;
                    Text(d,cols[i].Day,start+2,11,Math.Min(width-start,w)-3,Ink,12,w>100,true);
                    Stroke(d,Paint(0xAAC3CE),x,0,x,height);
                }
                if(i==hover||i==selection)Box(d,i==selection?Teal:Brushes.LightBlue,x,22,W,22);
                Text(d,cols[i].Clock,x+1,33,W-2,i==selection?Brushes.White:Sub,12);
            }
            if(timed&&P.ui.Sun)foreach(var m in marks){
                if(Position(m.Time,first,last) is not double x)continue;
                var brush=m.Rise?Brushes.DarkGoldenrod:Orange;
                Stroke(d,brush,x,Header,x,height,1.3,true);
                Text(d,m.Rise?"▲":"▼",x-6,Header,12,brush,11);
            }
            if(timed&&P.ui.Lines&&Position(DateTimeOffset.UtcNow,first,last) is double now)Stroke(d,Brushes.Crimson,now,Header,now,height,1.6);
            if(P.ui.Lines&&hover>=0)Stroke(d,Brushes.SlateGray,Center(hover),Header,Center(hover),height,1,true);

            if(focus!=null&&selection>=0) d.DrawRectangle(null,new Pen(Teal,1.5),new(Center(Math.Min(selection,end))-W/2,Offset(focus),W*(Math.Abs(end-selection)+1),focus.Height));
            d.Pop();
            Box(d,HeaderBg,0,0,Left,Header);
            Text(d,Key,9,11,Left-12,Teal,12,true,true);
            Text(d,timed?$"{step}h · {Zone}":"要素 / 单位",9,32,Left-12,Sub,11,true);
            d.PushClip(new RectangleGeometry(new(0,Header,Left,Math.Max(0,height-Header))));
            foreach(var r in PaintRows()){
                double y=Offset(r);if(y+r.Height<=Header||y>height)continue;
                Box(d,r.Group?Teal:r==focus?HeaderBg:Paint(0xF6F9FB),0,y,Left,r.Height);
                var tag=r.Group?P.ui.Fold.Contains(r.Model)?"▸":"▾":L.Pin.Contains(r.Key)?"◆":"⠿";
                var color=r.Group?Brushes.White:r.Key=="spread"?Orange:Ink;
                if(Key=="模型对比"&&P.modes.SelectedIndex==2&&r.Model!="")color=seriesColors[overlay.FindIndex(x=>x.Model==r.Model)%8];
                Text(d,tag,2,y+r.Height/2,15,r.Group?Brushes.White:Sub);
                var suffix=r.Kind==Dir?" · 吹向":timed&&r.Kind is Rain or "rain" or Snow?Key=="营地夜间"?" · 1h":NextHour?" · 后1h":" · 前1h":"";
                Text(d,Title(r)+suffix,19,y+r.Height/2,Left-22,color,12,true,r.Group);
                Stroke(d,Divider,0,y+r.Height,Left,y+r.Height);
            }
            if(drop!=null)Stroke(d,Teal,0,Offset(drop)+(after?drop.Height:0),Left,Offset(drop)+(after?drop.Height:0),3);
            d.Pop();
            Stroke(d,Divider,Left,0,Left,height);
        }
        double? Position(DateTimeOffset time,int first,int last){
            for(int i=Math.Max(0,first-1);i<=last;i++){
                if(cols[i].Time is not {} t)continue;
                double u=(time-t).TotalHours/step;
                if(u>=0&&u<1&&i+1<cols.Count&&cols[i+1].Time-t==TimeSpan.FromHours(step))return Center(i)+u*W;
                if(u>=-.5&&u<.5)return Center(i)+u*W;
            }
            return null;
        }
    }
}
