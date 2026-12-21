using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;
using P = System.Numerics.Vector2;

namespace HikingGuide.Application.Routing;

public sealed class VisibleTrackRouter(Func<Track[]> visible, Func<TrackSegment,bool>? include=null) : IRoutingProvider
{
    private const float Snap=60;
    private record Line(int Id,P[] Points);
    private record Candidate(int Id,P[] Points,float Start,float End,float Cost);
    private record struct Hit(int Index,P Point,float Distance,float Arc);

    public Task<RoutingResult> RouteFootShortestAsync(GeoCoordinate start, GeoCoordinate end,CancellationToken cancellationToken=default)
    {
        var data=visible().SelectMany((t,i)=>t.Segments.Where(s=>s.Points.Count>1 && (include?.Invoke(s)??true))
            .Select(s=>(Id:i,Points:s.Points.ToArray()))).ToArray();
        return Task.Run(()=>
        {
            double scale=111320*Math.Max(.001,Math.Cos(start.Latitude*Math.PI/180));
            P Project(double lat,double lon)=>new((float)(Math.IEEERemainder(lon-start.Longitude,360)*scale),(float)((lat-start.Latitude)*111320));
            var target=Project(end.Latitude,end.Longitude);
            var lines=new List<Line>();
            var seen=new HashSet<P[]>(new PathEquality());
            foreach(var segment in data)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var points=new List<P>();
                void Flush()
                {
                    if(points.Count>1)
                    {
                        RejectSpikes(points);
                        var path=points.Where((point,i)=>i==0 || point!=points[i-1]).ToArray();
                        if(path.Length>1 && seen.Add(path))lines.Add(new(segment.Id,path));
                    }
                    points.Clear();
                }
                foreach(var pt in segment.Points)
                {
                    var p=Project(pt.Latitude,pt.Longitude);
                    if(!float.IsFinite(p.X+p.Y)){Flush();continue;}
                    if(points.Count>0 && P.Distance(points[^1],p)>500)Flush();
                    if(points.Count==0 || P.Distance(points[^1],p)>=2)points.Add(p);
                }
                Flush();
            }
            if(lines.Count==0)throw new InvalidOperationException("请先在项目或轨迹管理中显示可用轨迹。");
            var (route,description)=Solve(lines,target,cancellationToken);
            return new RoutingResult(route.Select(p=>new GeoCoordinate(start.Latitude+p.Y/111320d,
                Math.IEEERemainder(start.Longitude+p.X/scale,360))).ToArray(),description,"VisibleTracks");
        },cancellationToken);
    }

    private sealed class PathEquality:IEqualityComparer<P[]>
    {
        public int GetHashCode(P[] a)=>HashCode.Combine(a.Length,a[0].GetHashCode()^a[^1].GetHashCode());
        public bool Equals(P[]? a,P[]? b)=>a!=null&&b!=null&&(a.AsSpan().SequenceEqual(b)||a.SequenceEqual(b.Reverse()));
    }

    // Keep local minima at separate visits, including when the whole turn
    // stays within the snap radius. Measure along-track separation in metres.
    private static Hit[] Hits(P[] path,P query,float[] arc)
    {
        var hits=new List<Hit>();
        for(int i=0;i<path.Length-1;i++)
        {
            var v=path[i+1]-path[i];
            float t=Math.Clamp(P.Dot(query-path[i],v)/v.LengthSquared(),0,1);
            var point=path[i]+t*v;
            float d=P.Distance(point,query);
            if(d>Snap)continue;
            if(t==0 && i>0 && P.Dot(query-path[i],path[i-1]-path[i])>0)continue;
            if(t==1 && i+2<path.Length && P.Dot(query-path[i+1],path[i+2]-path[i+1])>0)continue;
            hits.Add(new(i,point,d,arc[i]+v.Length()*t));
        }
        var visits=new List<Hit>();
        foreach(var h in hits.OrderBy(h=>h.Distance))
        {
            if(visits.All(v=>Math.Abs(v.Arc-h.Arc)>12))visits.Add(h);
            if(visits.Count==16)break;
        }
        return visits.ToArray();
    }

    // A stop repeatedly crosses its own trace. Tight stairs can have just as
    // many fixes in a small area, but advance along successive traverses.
    private static List<P> RemoveKnots(List<P> points,List<P> stops)
    {
        static float Side(P v,P w)=>v.X*w.Y-v.Y*w.X;
        var result=new List<P>();
        for(int i=0;i<points.Count;i++)
        {
            var a=points[i];
            result.Add(a);
            int crossings=0,exit=i;
            float travel=0;
            for(int j=i+1;j<points.Count && j<=i+48;j++)
            {
                var b=points[j];
                if(P.Distance(a,b)>24)break;
                var u=points[j-1];
                travel+=P.Distance(u,b);
                for(int k=i;k<j-2 && crossings<3;k++)
                {
                    var c=points[k];var d=points[k+1];
                    if(Side(b-u,c-u)*Side(b-u,d-u)<0 && Side(d-c,u-c)*Side(d-c,b-c)<0)
                        crossings++;
                }
                float gap=P.Distance(a,b);
                if((crossings>=3 || (travel>=45 && gap<=3)) && gap<=12 && travel>Math.Max(32,4*gap))
                    exit=j;
            }
            if(crossings>=2 && travel>60 && exit>=i+4)stops.Add(points[(i+exit)/2]);
            if(exit>i)
            {
                while(exit+1<points.Count && P.Distance(a,points[exit+1])<7)exit++;
                i=exit-1;
            }
        }
        return result;
    }

    // Only erase excursions between user waypoints. Preserve parallel switchbacks:
    // require either a near-identical return or evidence of retracing the same arm.
    private static P[] Clean(List<P> path,List<P>? stops=null)
    {
        stops??=[];
        path=RemoveKnots(path,stops);
        var kept=new List<P>();
        var arc=new List<float>();
        for(int i=0;i<path.Count;i++)
        {
            var p=path[i];
            bool last=i==path.Count-1;
            if(!last && kept.Count>0 && P.Distance(kept[^1],p)<1)continue;
            for(int j=kept.Count-2;j>=0 && j>=kept.Count-512;j--)
            {
                float gap=P.Distance(kept[j],p);
                if(gap>10 || (last && j==0))continue;
                float travel=arc[^1]-arc[j]+P.Distance(kept[^1],p);
                if(travel<Math.Max(14,4*gap))continue;
                if(gap>2 || travel>80)
                {
                    int a=j+1,b=kept.Count-1;
                    while(a<b && P.Distance(kept[a],kept[j])<14)a++;
                    while(b>a && P.Distance(kept[b],p)<14)b--;
                    if(a>=b || P.Distance(kept[a],kept[b])>6)continue;
                }
                kept.RemoveRange(j+1,kept.Count-j-1);
                arc.RemoveRange(j+1,arc.Count-j-1);
                break;
            }
            if(kept.Count>0 && P.Distance(kept[^1],p)<1)
            {
                if(last && kept.Count>1)kept[^1]=p;
                continue;
            }
            arc.Add(kept.Count==0?0:arc[^1]+P.Distance(kept[^1],p));
            kept.Add(p);

        }
        // Repeated stays can leave a few fragments on either side of a long
        // GPS excursion. Collapse only the confirmed knot, after loop removal.
        if(stops.Count>0)
        {
            var nearby=new Dictionary<(int,int),List<P>>();
            foreach(var stop in stops)
            {
                int x=(int)MathF.Floor(stop.X/25), y=(int)MathF.Floor(stop.Y/25);
                for(int u=x-1;u<=x+1;u++)
                for(int v=y-1;v<=y+1;v++)
                {
                    if(!nearby.TryGetValue((u,v),out var list))nearby[(u,v)]=list=[];
                    if(!list.Any(p=>P.Distance(p,stop)<5))list.Add(stop);
                }
            }
            var output=new List<P>();
            for(int i=0;i<kept.Count;i++)
            {
                var p=kept[i];
                output.Add(p);
                if(!nearby.TryGetValue(((int)MathF.Floor(p.X/25),(int)MathF.Floor(p.Y/25)),out var centers))continue;
                if(!centers.Any(c=>P.Distance(p,c)<=25))continue;
                int end=i;
                while(end+1<kept.Count && P.Distance(p,kept[end+1])<=35 &&
                    centers.Any(c=>P.Distance(c,kept[end+1])<=25))end++;
                if(end>i+1)
                {
                    int pieces=(int)Math.Ceiling(P.Distance(p,kept[end])/10);
                    for(int k=1;k<pieces;k++)output.Add(P.Lerp(p,kept[end],(float)k/pieces));
                    i=end-1;
                }
            }
            return TrimSpurs(output);
        }
        return TrimSpurs(kept);
    }

    // Work within one leg. Cut at the actual crossing, never between nearby
    // parallel flights. Keep both user snap positions intact.
    private static P[] TrimSpurs(List<P> points)
    {
        static float Cross(P a,P b)=>a.X*b.Y-a.Y*b.X;
        var result=new List<P>(points.Count);
        foreach(var p in points)
        {
            if(result.Count>=3)
            {
                var u=result[^1];
                var v=p-u;
                float arc=0;
                for(int j=result.Count-3;j>=0;j--)
                {
                    arc+=P.Distance(result[j+1],result[j+2]);
                    if(arc>28)break;
                    var a=result[j];
                    var b=result[j+1]-a;
                    float det=Cross(b,v);
                    if(Math.Abs(det)<.001f)continue;
                    float t=Cross(u-a,v)/det, s=Cross(u-a,b)/det;
                    if(t<0 || t>1 || s<0 || s>1 ||
                       arc+(1-t)*b.Length()+s*v.Length()>28)continue;
                    result.RemoveRange(j+1,result.Count-j-1);
                    var intersection=a+t*b;
                    if(P.Distance(a,intersection)>.1f && P.Distance(intersection,p)>.1f)
                        result.Add(intersection);
                    break;
                }
            }
            if(result.Count>0 && result[^1]==p)continue;
            result.Add(p);
        }
        for(int i=result.Count-2;i>0;i--)
        {
            var a=result[i]-result[i-1];
            var b=result[i+1]-result[i];
            float shortArm=Math.Min(a.Length(),b.Length());
            float product=a.Length()*b.Length();
            if(product>0 && shortArm<=4 && P.Dot(a,b)<-.78f*product &&
                Math.Abs(Cross(a,b))<=1.6f*Math.Max(a.Length(),b.Length()))
                result.RemoveAt(i);
        }
        return result.Count>=2?result.ToArray():points.ToArray();
    }

    // A lone GPS fix hundreds of metres off the path must not be a snap target.
    private static void RejectSpikes(List<P> points)
    {
        for(int i=1;i+1<points.Count;i++)
        {
            var a=points[i-1];
            float jump=P.Distance(a,points[i]);
            if(jump<=30)continue;
            // A receiver may emit several fixes at the false location.
            // Require an abrupt jump back and no recorded walk between them.
            for(int j=i+1;j<points.Count && j<=i+8;j++)
            {
                float back=P.Distance(points[j-1],points[j]);
                if(back>30 && P.Distance(a,points[j])<Math.Min(18,Math.Min(jump,back)*.22f))
                {
                    points.RemoveRange(i,j-i);
                    i=Math.Max(0,i-2);
                    break;
                }
                if(P.Distance(points[i],points[j])>Math.Min(10,jump*.1f))break;
            }
        }
    }

    private static (P[],string) Solve(List<Line> lines,P target,CancellationToken token)
    {
        var candidates=new List<Candidate>();
        foreach(var line in lines)
        {
            token.ThrowIfCancellationRequested();
            var path=line.Points;
            var arc=new float[path.Length];
            for(int i=1;i<path.Length;i++)arc[i]=arc[i-1]+P.Distance(path[i-1],path[i]);
            var ends=Hits(path,target,arc);
            if(ends.Length==0)continue;
            var starts=Hits(path,P.Zero,arc);
            var pairs=from a in starts from b in ends
                      where a.Distance<=starts[0].Distance+10 && b.Distance<=ends[0].Distance+10
                      where P.Distance(a.Point,b.Point)>1
                      let travel=Math.Abs(a.Arc-b.Arc)
                      orderby travel+6*a.Distance+8*b.Distance+12*Math.Max(0,a.Distance-starts[0].Distance-2)+12*Math.Max(0,b.Distance-ends[0].Distance-2)
                      select (a,b);
            var (first,last)=pairs.FirstOrDefault();
            if(first.Point==last.Point)continue;
            var slice=new List<P>{first.Point};
            if(first.Index<=last.Index)
                for(int i=first.Index+1;i<=last.Index;i++)slice.Add(path[i]);
            else for(int i=first.Index;i>last.Index;i--)slice.Add(path[i]);
            slice.Add(last.Point);
            // Include fixes surrounding the snap: the chosen visit may be the
            // last exit from a long stop and contain only a fraction of its drift.
            var stops=new List<P>();
            for(int i=Math.Max(0,Math.Min(first.Index,last.Index)-240);
                i<=Math.Min(path.Length-48,Math.Max(first.Index,last.Index)+192);i+=12)
            {
                var center=P.Zero;
                for(int j=i;j<i+48;j++)center+=path[j];
                center/=48;
                int inside=0,returns=0;
                bool outside=false;
                for(int j=i;j<i+48;j++)
                {
                    float d=P.Distance(center,path[j]);
                    if(d<=12)inside++;
                    if(d>9)outside=true;
                    if(outside && d<6){returns++;outside=false;}
                }
                if(inside>=32 && returns>=2)stops.Add(center);
            }
            var cleaned=Clean(slice,stops);
            if(cleaned.Length<2)continue;
            float cost=Length(cleaned)+6*first.Distance+8*last.Distance;
            candidates.Add(new(line.Id,cleaned,first.Distance,last.Distance,cost));
        }
        if(candidates.Count==0)return (Connect(lines,target,token),"沿可见轨迹交汇处接续");
        float startLimit=Math.Max(12,candidates.Min(c=>c.Start)+10);
        candidates.RemoveAll(c=>c.Start>startLimit);
        var cheapest=candidates.Min(c=>c.Cost);
        // Prefer the destination snap only among reasonably comparable alternatives.
        var ranked=candidates.Where(c=>c.Cost<=cheapest+Math.Clamp(cheapest*.22f,25,150))
            .OrderBy(c=>c.End).ThenBy(c=>c.Start).ThenBy(c=>c.Cost).DistinctBy(c=>c.Id).ToArray();
        var fallback=ranked[0];
        var close=candidates.Where(c=>c.Start<=30 && c.End<=30).OrderBy(c=>c.Cost).DistinctBy(c=>c.Id).ToArray();
        if(close.Length>=5)
        {
            // Compare equal arc-length stations, never pool points from opposite arms of a bend.
            var samples=close.Select(c=>Sample(c.Points,128)).ToArray();
            var best=Array.Empty<int>();
            double cost=double.MaxValue;
            foreach(var i in Enumerable.Range(0,samples.Length))
            {
                token.ThrowIfCancellationRequested();
                var group=new List<int>();
                double sum=0;
                for(int j=0;j<samples.Length;j++)
                {
                    int agree=0;double error=0;
                    for(int k=0;k<=128;k++)
                    {
                        var d=P.Distance(samples[i][k],samples[j][k]);
                        for(int m=Math.Max(0,k-4);m<=Math.Min(128,k+4);m++)
                            d=Math.Min(d,P.Distance(samples[i][k],samples[j][m]));
                        if(d<=24)agree++;
                        error+=Math.Min(d,50);
                    }
                    if(agree>=100){group.Add(j);sum+=error;}
                }
                if(group.Count>best.Length || group.Count==best.Length && sum<cost)
                {
                    best=group.OrderByDescending(j=>j==i).ToArray();
                    cost=sum;
                }
            }
            if(best.Length>=5)
            {
                var basis=close[best[0]].Points;
                int count=Math.Clamp((int)(Length(basis)/2),2,100000);
                var paths=best.Select(j=>Sample(close[j].Points,count)).ToArray();
                var result=new List<P>();
                for(int i=0;i<=count;i++)
                {
                    token.ThrowIfCancellationRequested();
                    var anchor=paths[0][i];
                    var axis=paths[0][Math.Min(count,i+1)]-paths[0][Math.Max(0,i-1)];
                    if(axis.LengthSquared()<.01f){result.Add(anchor);continue;}
                    var normal=P.Normalize(new P(-axis.Y,axis.X));
                    var offsets=new List<float>();
                    foreach(var path in paths)
                    {
                        // Restrict matching to the same direction and local progress window.
                        // The opposite arm of a switchback must never vote.
                        var delta=path[i]-anchor;
                        float nearest=float.PositiveInfinity;
                        int window=Math.Min(16,2+count/30);
                        for(int m=Math.Max(0,i-window);m<=Math.Min(count,i+window);m++)
                        {
                            var tangent=path[Math.Min(count,m+1)]-path[Math.Max(0,m-1)];
                            if(P.Dot(tangent,axis)<=0)continue;
                            float score=P.DistanceSquared(path[m],anchor)+(m-i)*(m-i);
                            if(score<nearest){nearest=score;delta=path[m]-anchor;}
                        }
                        if(!float.IsFinite(nearest))continue;
                        if(delta.Length()<=22)offsets.Add(P.Dot(normal,delta));
                    }
                    offsets.Sort();
                    var shift=offsets.Count>=3?(offsets[(offsets.Count-1)/2]+offsets[offsets.Count/2])/2:0;
                    result.Add(anchor+normal*Math.Clamp(shift,-9,9));
                }
                return (Clean(result),$"沿 {best.Length} 条相近轨迹的中线规划");
            }
        }
        if(fallback.Cost>target.Length()*1.5f+35 || fallback.Start>22 || fallback.End>22)
        {
            var joined=Connect(lines,target,token,optional:true);
            if(joined.Length>=2 && Length(joined)+6*joined[0].Length()+8*P.Distance(joined[^1],target)+25<fallback.Cost
               && joined[0].Length()<=startLimit)
                return (joined,"沿交汇处接续，避开重复绕行");
        }
        return (fallback.Points,"沿最靠近后一途经点的可用轨迹规划");
    }

    private static float Length(P[] p)
    {
        float total=0;
        for(int i=1;i<p.Length;i++)total+=P.Distance(p[i-1],p[i]);
        return total;
    }
    private static P[] Sample(P[] p,int n)
    {
        var output=new P[n+1];
        float length=Length(p),passed=0;
        int j=1;
        for(int i=0;i<n;i++)
        {
            float d=length*i/n;
            while(j<p.Length-1 && passed+P.Distance(p[j-1],p[j])<d)
            {passed+=P.Distance(p[j-1],p[j]);j++;}
            output[i]=P.Lerp(p[j-1],p[j],Math.Clamp((d-passed)/Math.Max(.001f,P.Distance(p[j-1],p[j])),0,1));
        }
        output[n]=p[^1];
        return output;
    }

    // Implicit graph: follow consecutive samples, charge a penalty for changing tracks.
    private static P[] Connect(List<Line> lines,P target,CancellationToken token,bool optional=false)
    {
        var nodes=new List<(P Pos,int Line)>();
        var grid=new Dictionary<(int,int),List<int>>();
        (int,int) Cell(P p)=>((int)Math.Floor(p.X/10),(int)Math.Floor(p.Y/10));
        for(int k=0;k<lines.Count;k++)
        {
            token.ThrowIfCancellationRequested();
            var raw=lines[k].Points;
            foreach(var p in Sample(raw,Math.Clamp((int)Math.Ceiling(Length(raw)/5),1,200000)))
            {
                var key=Cell(p);
                if(!grid.TryGetValue(key,out var list))grid[key]=list=[];
                list.Add(nodes.Count);nodes.Add((p,k));
            }
        }
        var cost=Enumerable.Repeat(float.PositiveInfinity,nodes.Count).ToArray();
        var prev=new int[nodes.Count];
        var queue=new PriorityQueue<int,float>();
        for(int i=0;i<nodes.Count;i++)
        {
            float d=nodes[i].Pos.Length();
            if(d<=Snap){prev[i]=-1;cost[i]=d*6;queue.Enqueue(i,cost[i]);}
        }
        int end=-1;float best=float.PositiveInfinity;
        while(queue.TryDequeue(out var i,out float c))
        {
            token.ThrowIfCancellationRequested();
            if(c>=best)break;
            if(c>cost[i])continue;
            var (p,line)=nodes[i];
            var gap=P.Distance(p,target);
            if(gap<=Snap && c+gap*8<best && prev[i]>=0){best=c+gap*8;end=i;}
            void Visit(int j,bool transfer)
            {
                if(j<0||j>=nodes.Count||(nodes[j].Line!=line)!=transfer)return;
                float d=P.Distance(p,nodes[j].Pos);
                if(transfer && (d>8 || lines[line].Id==lines[nodes[j].Line].Id))return;
                float next=c+d+(transfer?35+3*d:0);
                if(next>=cost[j])return;
                cost[j]=next;prev[j]=i;queue.Enqueue(j,next);
            }
            Visit(i-1,false);Visit(i+1,false);
            var (x,y)=Cell(p);
            for(int a=x-1;a<=x+1;a++)for(int b=y-1;b<=y+1;b++)
                if(grid.TryGetValue((a,b),out var ids))foreach(int j in ids)Visit(j,true);
        }
        if(end<0 && optional)return [];
        if(end<0)throw new InvalidOperationException("两点附近未找到连通的可见轨迹，请显示相连轨迹或将途经点移近轨迹。");
        var route=new List<P>();
        for(int i=end;i>=0;i=prev[i])route.Add(nodes[i].Pos);
        route.Reverse();
        return Clean(route);
    }
}
