using System.Xml.Linq;
using HikingGuide.Application.Routing;
using HikingGuide.Core.Models;
using HikingGuide.Core.Geometry;
using Xunit;

public class VisibleTrackRouterTests
{
    static GeoCoordinate At(double x,double y)=>new(y/111320,x/111320);
    static Track PathOf(params (double x,double y)[] points)=>new(){Segments=[new(){Points=points.Select(p=>new TrackPoint{Latitude=p.y/111320,Longitude=p.x/111320}).ToList()}]};
    [Fact] public async Task SparseFollowsDestinationEvenWhenReversed()
    {
        var r=new VisibleTrackRouter(()=>[PathOf((0,0),(100,10)),PathOf((100,0),(0,9)),PathOf((0,2),(100,5))]);
        var path=await r.RouteFootShortestAsync(At(0,0),At(100,0));
        Assert.True(path.Geometry[0].Latitude*111320>8);
        Assert.True(path.Geometry[^1].Longitude*111320>99);
    }
    [Fact] public async Task DensePreservesHairpinsAndIgnoresShortcut()
    {
        var tracks=Enumerable.Range(-3,7).Select(y=>PathOf((0,y),(100,y),(100,20+y),(0,20+y),(0,40+y),(100,40+y))).Append(PathOf((0,0),(100,40))).ToArray();
        var plan=new RoutePlanService(Guid.NewGuid(),RoutePlanningMode.VisibleTracks,new VisibleTrackRouter(()=>tracks));
        await plan.AddPointAsync(At(0,0));await plan.AddPointAsync(At(100,40));
        Assert.InRange(plan.Plan.Legs.Single().DistanceMeters,325,350);
        Assert.True(plan.UndoLastPoint());Assert.True(plan.RedoLastPoint());
        Assert.Equal("VisibleTracks",plan.BuildTrack("test").Metadata["RoutingSource"]);
    }
    [Fact] public async Task JoinsAdjacentTracksButNotDistantGaps()
    {
        Track[] tracks=[PathOf((0,0),(100,0)),PathOf((100,0),(100,100))];
        var r=new VisibleTrackRouter(()=>tracks);
        var path=await r.RouteFootShortestAsync(At(0,0),At(100,100));
        Assert.Contains(path.Geometry,p=>p.Longitude*111320>97&&p.Latitude*111320<3);
        tracks=[tracks[0],PathOf((100,50),(100,100))];
        await Assert.ThrowsAsync<InvalidOperationException>(()=>r.RouteFootShortestAsync(At(0,0),At(100,100)));
    }
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public async Task NarrowStairTurnsStayInSequence(int n)
    {
        var tracks=Enumerable.Range(0,n).Select(i=>PathOf(Enumerable.Range(0,9)
            .SelectMany(j=>Enumerable.Range(0,7).Select(k=>((j%2==0?k:6-k)*2d+i*.15,j*5d))).ToArray())).ToArray();
        var path=await new VisibleTrackRouter(()=>tracks).RouteFootShortestAsync(At(0,0),At(12,40));
        for(int j=0;j<9;j++)
            Assert.Contains(path.Geometry,p=>Math.Abs(p.Latitude*111320-j*5)<2.6 &&
                Math.Abs(p.Longitude*111320-(j%2==0?12:0))<2.6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TinySpurAndCrossedJunctionAreTrimmed(bool reverse)
    {
        var track=PathOf((0,0),(0,12),(3,13),(1.6,11),(-2,10),(-5,11),(-3,16),
            (-3,35),(-11,38),(-11,35),(-6,37),(-3,36),(0,45),(0,60));
        var r=new VisibleTrackRouter(()=>[track]);
        var route=await r.RouteFootShortestAsync(At(0,reverse?60:0),At(0,reverse?0:60));
        Assert.All(route.Geometry,p=>Assert.InRange(p.Longitude*111320,-6.1,2.0));
        Assert.Contains(route.Geometry,p=>p.Longitude*111320 < -4 && p.Latitude*111320<15);
    }

    [Fact] public async Task RestDriftIsNotDensity()
    {
        var rest=Enumerable.Range(0,500).Select(i=>(50+3*Math.Cos(i),3*Math.Sin(i))).Prepend((0d,0d)).Append((100d,0d)).ToArray();
        var path=await new VisibleTrackRouter(()=>[PathOf(rest)]).RouteFootShortestAsync(At(0,0),At(100,0));
        Assert.InRange(path.Geometry.Count,2,5);
    }
    private sealed class FixedRouter(string name):IRoutingProvider
    {
        public Task<RoutingResult> RouteFootShortestAsync(GeoCoordinate start,GeoCoordinate end,CancellationToken cancellationToken=default)
            => Task.FromResult(new RoutingResult([start,end],name,name));
    }
    [Fact] public async Task MixedRoutesUseTheirOwnProviders()
    {
        var plan=new RoutePlanService(Guid.NewGuid(),RoutePlanningMode.Mixed,new FixedRouter("BRouter"),
            golProvider:new FixedRouter("GOL"),trackProvider:new VisibleTrackRouter(()=>[PathOf((0,0),(300,0),(600,0))]));
        await plan.AddPointAsync(At(0,0));
        int x=0;
        foreach(var mode in new[]{RouteLegMode.Manual,RouteLegMode.VisibleTracks,RouteLegMode.Gol,
            RouteLegMode.VisibleTracks,RouteLegMode.BRouter,RouteLegMode.VisibleTracks,RouteLegMode.Manual})
        {
            plan.SetNextLegMode(mode);
            var leg=await plan.AddPointAsync(At(x+=70,0));
            Assert.Equal(mode,leg!.Mode);
            if(mode==RouteLegMode.VisibleTracks)Assert.Equal("VisibleTracks",leg.BRouterRequestMetadata!.Provider);
        }
        Assert.Single(plan.BuildTrack("混合").Segments);
    }
    [Fact] public async Task ReceiverJumpAndSideTripDoNotBecomeRoute()
    {
        var r=new VisibleTrackRouter(()=>[PathOf((0,0),(15,0),(27,0),(370,150),(372,149),(29,2),(40,0),
            (50,0),(50,12),(51,30),(51,55),(52,32),(51,13),(51,1),(70,0),(100,0))]);
        var path=await r.RouteFootShortestAsync(At(0,0),At(100,0));
        Assert.All(path.Geometry,p=>Assert.InRange(Math.Abs(p.Latitude*111320),0,3));
    }
    [Fact] public async Task RepeatedJunctionUsesLocalVisitNotWholeTour()
    {
        var r=new VisibleTrackRouter(()=>[PathOf((0,0),(50,0),(100,2),(150,10),(160,200),
            (300,300),(360,100),(300,50),(100,0))]);
        var path=await r.RouteFootShortestAsync(At(0,0),At(100,0));
        Assert.All(path.Geometry,p=>Assert.InRange(p.Longitude*111320,0,101));
    }
    [Fact] public async Task LocalGpxReplay()
    {
        if(Environment.GetEnvironmentVariable("EASY_ROUTE_FIXTURES") is not {} root)return;
        var tracks=Directory.GetFiles(root,"*.gpx").Order().Select(f=>new Track{Segments=XDocument.Load(f).Descendants().Where(n=>n.Name.LocalName=="trkseg").Select(seg=>new TrackSegment{Points=seg.Elements().Where(n=>n.Name.LocalName=="trkpt").Select(p=>new TrackPoint{Latitude=(double)p.Attribute("lat")!,Longitude=(double)p.Attribute("lon")!}).ToList()}).ToList()}).ToArray();
        var report=new List<string>();
        var router=new VisibleTrackRouter(()=>tracks);
        var audit=new List<string>();
        // Local metre offsets around the Phoenix Mountain trailhead.
        GeoCoordinate Local(double x,double y)=>new(23.199+y/111320,113.399+x/102400);
        foreach(var (x,y,u,v) in new[]{(-28,-244,-23,-18),(173,296,180,415),(180,415,15,465),(-27,440,-220,405),(-245,410,-260,280)})
        {
            var a=Local(x,y);var b=Local(u,v);
            var path=await router.RouteFootShortestAsync(a,b);
            var points=path.Geometry.Select(p=>new System.Numerics.Vector2((float)((p.Longitude-113.399)*102400),(float)((p.Latitude-23.199)*111320))).ToArray();
            var steps=points.Zip(points.Skip(1),System.Numerics.Vector2.Distance).ToArray();
            Assert.True(steps.Sum()<Math.Sqrt((u-x)*(u-x)+(v-y)*(v-y))*3);
            Assert.True(steps.Max()<20);
            Assert.True(System.Numerics.Vector2.Distance(points[0],new(x,y))<22);
            audit.Add($"{x},{y} -> {u},{v}: length={steps.Sum():F1} maxStep={steps.Max():F1} bounds={points.Min(p=>p.X):F0}..{points.Max(p=>p.X):F0},{points.Min(p=>p.Y):F0}..{points.Max(p=>p.Y):F0} {path.Profile}");
            File.WriteAllLines(System.IO.Path.Combine(System.IO.Path.GetTempPath(),"audit.txt"),audit);
        }
        var stair=new VisibleTrackRouter(()=>[tracks.Single(t=>t.Segments.Sum(s=>s.Points.Count)==22554)]);
        var metrics=new List<string>();
        float stopLength=0;
        foreach(var (ax,ay,bx,by) in new[]{(820,1101,816,1234),(816,1234,820,1101),(589,711,745,822),(-28,-244,-23,-18),(-19,-205,-15,-109),(819,1101,816,1234),(-210,-440,-52,-384)})
        {
            var path=await (ax is 820 or 816 or -19 or -210?stair:router).RouteFootShortestAsync(Local(ax,ay),Local(bx,by));
            var pts=path.Geometry.Select(p=>new System.Numerics.Vector2((float)((p.Longitude-113.399)*102400),(float)((p.Latitude-23.199)*111320))).ToArray();
            var travel=pts.Zip(pts.Skip(1),System.Numerics.Vector2.Distance).Sum();
            if(ax>800)
            {
                var ordered=ax==816?pts.Reverse().ToArray():pts;
                int cursor=0;
                foreach(var (x,y) in new[]{(818,1157),(808,1170),(818,1176),(810,1186),(823,1188),(813,1197),
                    (828,1199),(819,1207),(828,1211),(820,1220),(834,1223),(816,1232)})
                {
                    cursor=Array.FindIndex(ordered,cursor,p=>System.Numerics.Vector2.Distance(p,new(x,y))<3);
                    Assert.True(cursor>=0,$"Missing turn {x},{y}");
                    cursor++;
                }
                Assert.InRange(travel,225,245);
            }
            if(ax==589)Assert.True(pts.Min(p=>p.Y)>680);
            if(ax==-19)stopLength=travel;
            if(ax==-210)Assert.True(travel<220);
            metrics.Add($"{ax} length={travel:F1} minY={pts.Min(p=>p.Y):F1} {path.Profile}");
            metrics.Add(string.Join(" ",pts.Select(p=>$"{p.X:F0},{p.Y:F0}")));
        }
        File.WriteAllLines(System.IO.Path.Combine(System.IO.Path.GetTempPath(),"stairs.txt"),metrics);
        Assert.True(stopLength is >0 and <115);
        foreach(var t in tracks)
        {
            var pts=t.Segments.MaxBy(s=>s.Points.Count)!.Points;
            GeoCoordinate Pick(int i)=>new(pts[i].Latitude,pts[i].Longitude);
            var plan=new RoutePlanService(Guid.NewGuid(),RoutePlanningMode.VisibleTracks,router);
            for(int j=1;j<=7;j++)await plan.AddPointAsync(Pick(pts.Count*j/8));
            Assert.Single(plan.BuildTrack("凤凰山").Segments);
            for(int j=1;j<=6;j++)
            {
                var a=Pick(pts.Count*j/8);var b=Pick(pts.Count*(j+1)/8);
                var route=await router.RouteFootShortestAsync(a,b);
                Assert.True(route.Geometry.Count>1);
                report.Add($"{pts.Count} {j} {route.Geometry.Count} {route.Profile}");
            }
        }
        File.WriteAllLines(System.IO.Path.Combine(System.IO.Path.GetTempPath(),"phoenix.txt"),report);
        Assert.NotEmpty(report);
    }
}
