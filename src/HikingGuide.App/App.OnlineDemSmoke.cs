using System.IO;
using System.Text.Json;
using HikingGuide.App.Services;
using HikingGuide.App.ViewModels;
using HikingGuide.Core.Models;
using HikingGuide.Core.Geometry;
using HikingGuide.Infrastructure.Elevation;
namespace HikingGuide.App;
public partial class App{
    async Task<bool> TestOnlineDem(MainWindow window,MainViewModel vm,string dir){
        var o=DemCatalog.Online!;
        if(!Path.GetFullPath(dir).StartsWith(@"F:\Codex\Temp\dem210\",StringComparison.OrdinalIgnoreCase)||!Path.GetFullPath(o.FileName).StartsWith(Path.GetFullPath(dir)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))return false;
        var log=Path.Combine(dir,"checks.txt");
        void Log(object s)=>File.AppendAllText(log,s+"\n");
        void Check(bool b,string text){if(!b)throw new IOException(text);Log("OK "+text);}
        try{
            var provider=DemProvider!;
            if(Path.GetFullPath(dir).StartsWith(@"F:\Codex\Temp\dem210\stress\case-",StringComparison.OrdinalIgnoreCase)){
                var panel=new DemDatabaseWindow(DemCatalog){Owner=window};
                panel.Show();panel.pages.SelectedIndex=2;
                try{await panel.StressDem(dir,Log);}finally{panel.Close();}
                Log("PASS");return true;
            }
            if(File.Exists(Path.Combine(dir,"ebc.hikeproj"))){
                await vm.OpenForAutomationAsync(Path.Combine(dir,"ebc.hikeproj"));
                for(int tick=0;tick<600&&!vm.Map.IsReady;tick++)await Task.Delay(100);
                Check(vm.Map.IsReady,"Map ready");await Task.Delay(3000);
                var project=vm.MapContextProject??throw new IOException("project");
                var track=project.MainGuideTrack??project.Tracks.MaxBy(t=>t.Segments.Sum(s=>s.Points.Count))!;
                var points=track.Segments.SelectMany(s=>s.Points).Select(p=>p.Coordinate).ToArray();
                var center=points[points.Length/2];
                Log($"{project.Name} {track.Name} {points.Length} {center.Latitude} {center.Longitude}");
                var service=new ElevationAnalysisCoordinator(DemCatalog,provider);
                var selection=ElevationAnalysisCoordinator.ForTrack(project,track);
                foreach(var id in o.Order){
                    var tag=id==OnlineDem.Map?"Mapterhorn":"AWS";
                    o.Save(new(Mode:3,AwsFirst:id==OnlineDem.Aws));
                    var sample=await Task.Run(()=>provider.SampleDetailed(OnlineDem.Auto,center));
                    Check(sample.DemDatabaseId==id&&sample.ElevationMeters!=null,tag+" auto "+sample.ElevationMeters);
                    var start=o.NetworkCount;
                    var result=await service.AnalyzeDemAsync(project,selection,id,new(),forceRefresh:true);
                    Log(tag+" "+JsonSerializer.Serialize(result.Summary)+" HTTP "+(o.NetworkCount-start));
                    var (u,v)=OnlineDem.XY(center.Latitude,center.Longitude,14);
                    using var hill=new DemTerrainTiles(DemCatalog,DemTerrainTiles.CacheRoot);
                    var signature=JsonSerializer.SerializeToElement(hill.Configure(new OfflineTerrainSettings{DemDatabaseId=OnlineDem.Auto,HillshadeVisible=true})).GetProperty("hillshadeSignature").GetString();
                    var image=await hill.GetAsync(new($"https://hikingguide-terrain.local/{signature}/hillshade/14/{(int)u}/{(int)v}.png"));
                    File.WriteAllBytes(Path.Combine(dir,tag+"-shade.png"),image);
                    Log(tag+" shade "+image.Length);
                    var gpu=TerrainTiles!.SurfaceGeneratedTiles;var count=TerrainTiles.GeneratedTiles;
                    await window.WeatherMap.WeatherScript("weatherView",new{center=new[]{center.Longitude,center.Latitude},zoom=15});
                    foreach(var enabled in new[]{false,true}){
                        GlobalSettingsService.Current.OfflineTerrain=new(){DemDatabaseId=OnlineDem.Auto,ContoursVisible=true,HillshadeVisible=true,ContourOpacity=.8};
                        GlobalSettingsService.Current.Terrain3D=new(){Enabled=enabled,TerrainDemDatabaseId=OnlineDem.Auto,DefaultPitch=50};
                        await vm.Map.ApplyGlobalMapLayersAsync(true);
                        async Task Position(){
                            await window.WeatherMap.WeatherScript("weatherView",new{center=new[]{center.Longitude,center.Latitude},zoom=15});
                            await vm.Map.ShowDemProbe(OnlineDem.Auto,enabled);
                        }
                        await Position();
                        var expected=enabled?"[true,true]":"[false,true]";
                        for(int wait=0;wait<60;wait++){
                            if(wait==18)await Position();await Task.Delay(750);
                            if(await window.WeatherMap.MapWebView.ExecuteScriptAsync("[!!window.hikingGuide3DTest.inspect().effective,!!window.hikingGuideGpuTest.inspect().active]")==expected&&TerrainTiles.SurfaceGeneratedTiles>gpu&&(!enabled||TerrainTiles.GeneratedTiles>count))break;
                        }
                        await Task.Delay(3500);
                        await window.WeatherMap.CaptureWeather(Path.Combine(dir,tag+(enabled?"-3d.png":"-2d.png")));
                        var actual=await window.WeatherMap.MapWebView.ExecuteScriptAsync("[!!window.hikingGuide3DTest.inspect().effective,!!window.hikingGuideGpuTest.inspect().active]");
                        Check(actual==expected,tag+" [3D,contours] "+actual);
                    }
                    Log(tag+" GPU "+(TerrainTiles.SurfaceGeneratedTiles-gpu)+" terrain "+(TerrainTiles.GeneratedTiles-count));
                }
                var offlineDir=Directory.CreateDirectory(Path.Combine(dir,"aws-only")).FullName;
                var awsTiles=o.Files(false).Where(f=>f.Extension==".png").ToArray();
                o.Save(new(Mode:3,Offline:true,Folder:offlineDir));
                foreach(var f in awsTiles)OnlineDem.Write(Path.Combine(o.Cache,"offline",f.Name),File.ReadAllBytes(f.FullName));
                Log($"isolated AWS {awsTiles.Length} Mapterhorn {o.Files(true).Count(f=>f.Extension==".webp")}");
                try{
                    var back=await Task.Run(()=>provider.SampleDetailed(OnlineDem.Auto,center));
                    Check(back.DemDatabaseId==OnlineDem.Aws,"offline auto fallback AWS "+back.ElevationMeters);
                    var series=await service.AnalyzeDemAsync(project,selection,OnlineDem.Auto,new(),forceRefresh:true);
                    Log("fallback "+JsonSerializer.Serialize(series.Summary));
                }finally{o.Save(new(Mode:3,Offline:true));}
                o.ClearMemory();
                Check((await Task.Run(()=>provider.SampleDetailed(OnlineDem.Auto,center))).DemDatabaseId==OnlineDem.Map,"primary restored");
                o.Save(new(Mode:3));
                Log(await Task.Run(()=>DemDatabaseWindow.CompareRoute(this,selection,Path.Combine(dir,"profile.csv"),default)));
                var xy=OnlineDem.XY(center.Latitude,center.Longitude,12);
                var at=new OnlineDem.Tile(OnlineDem.Map,12,(int)xy.X,(int)xy.Y);
                var archive=new OnlineDem.Archive(o);
                await Task.Run(()=>archive.Pin(at,default));
                Check(DemDatabaseWindow.DecodeTile(File.ReadAllBytes(o.PathOf(at,true)),512).SequenceEqual(DemDatabaseWindow.DecodeTile(File.ReadAllBytes(o.PathOf(at,false)),512)),"PMTiles matches XYZ");
                var win2=new DemDatabaseWindow(DemCatalog){Owner=window,Width=1040,Height=600};win2.Show();win2.pages.SelectedIndex=1;await win2.Compare(center.Latitude,center.Longitude,false);
                await Task.Delay(300);await CaptureT10ClientAsync(win2,Path.Combine(dir,"compare.png"));win2.pages.SelectedIndex=2;
                await win2.CheckQueue(at);Log("OK queue");await win2.CheckStats();await Task.Delay(500);await CaptureT10ClientAsync(win2,Path.Combine(dir,"download.png"));win2.Close();
                Log("PASS");return true;
            }
            Check(OnlineDem.Decode(128,0,0)==0&&OnlineDem.Decode(127,255,0)==-1&&OnlineDem.Decode(130,1,128)==513.5,"Terrarium");
            try{DemDatabaseWindow.DecodeTile(new byte[99],256);return false;}catch(InvalidDataException){Log("bad rejected");}
            try{OnlineDem.XY(89,0,12);return false;}catch(ArgumentException){Log("pole rejected");}
            var win=new DemDatabaseWindow(DemCatalog){Owner=window,Width=1030,Height=600};win.Show();
            async Task Shot(int i,string name){win.pages.SelectedIndex=i;await Task.Delay(550);await CaptureT10ClientAsync(win,Path.Combine(dir,name+".png"));}
            await Shot(0,"local");await win.Compare(23.13,113.26,false);await Shot(1,"online");
            var gz=new GeoCoordinate(23.13,113.26);
            foreach(var db in DemCatalog.Databases)Log(db.Name+" "+await provider.SampleAsync(db.Id,gz));
            foreach(var id in o.Order){
                var z=o.Level(id);
                foreach(var p in new GeoCoordinate[]{gz,new(24.42,113.32),new(27.345,100.11),new(28,86.85),new(45.83,6.865),new(23,113),new(23.13,3337*360d/4096-180)}){
                    var (x,y)=OnlineDem.XY(p.Latitude,p.Longitude,z);var tile=new OnlineDem.Tile(id,z,(int)x,(int)y);
                    var timer=System.Diagnostics.Stopwatch.StartNew();
                    var h=await Task.Run(()=>provider.SampleDetailed(id,p));
                    Log($"{p.Latitude},{p.Longitude} {tile.Address} {h.ElevationMeters}m {timer.ElapsedMilliseconds}ms {h.QualityFlag}");
                    if(p==gz){Check(h.ElevationMeters!=null,"sample "+id);await o.Pin(tile,default);}
                }
            }
            await win.CheckStats();await Shot(2,"downloads");win.Close();
            var n=o.NetworkCount;
            await Task.Run(async()=>{
                var series=provider.ForSeries(OnlineDem.Map,new[]{gz},default);
                for(var i=0;i<1000;i++)if(await series.SampleAsync(OnlineDem.Map,new(23.13+i/1000000d,113.26))==null)throw new IOException("series");
                Check(o.NetworkCount==n,"1000 point series");
            });
            o.Save(new(Offline:true,Mode:3));
            var mp=OnlineDem.XY(23.13,113.26,12);
            var pin=o.PathOf(new(OnlineDem.Map,12,(int)mp.X,(int)mp.Y),true);
            var saved=File.ReadAllBytes(pin);
            o.Trim(true);
            try{
                File.WriteAllBytes(pin,[1,2,3]);
                Check((await Task.Run(()=>provider.SampleDetailed(OnlineDem.Auto,gz))).DemDatabaseId==OnlineDem.Aws,"broken primary fallback");
            }finally{OnlineDem.Write(pin,saved);}
            o.Save(new(Offline:true,Mode:3));o.Trim(true);
            foreach(var id in o.Order)Check(await provider.SampleAsync(id,gz)!=null,"pinned "+id);
            Check(await provider.SampleAsync(OnlineDem.Map,new(12,80))==null&&o.NetworkCount==n,"offline zero requests");
            Check(new OnlineDem(Path.GetDirectoryName(o.FileName)!,DemDatabaseWindow.DecodeTile).Policy.Offline,"reload");
            o.Save(new(Mode:3,AwsFirst:true));
            var site=await Weather.Providers.Elevate(new("广州",23.13,113.26),default);
            Check(site.Height!=null&&site.Origin.Contains("AWS"),"weather "+site.Origin);
            o.Save(new(Mode:3,Map:false));Check((await Task.Run(()=>provider.SampleDetailed(OnlineDem.Auto,gz))).DemDatabaseId==OnlineDem.Aws,"AWS only");
            o.Save(new(Mode:3));
            var dem=OnlineDem.Map;var (tx,ty)=OnlineDem.XY(24.42,113.32,13);
            using var shade=new DemTerrainTiles(DemCatalog,DemTerrainTiles.CacheRoot);
            var sig=JsonSerializer.SerializeToElement(shade.Configure(new OfflineTerrainSettings{DemDatabaseId=dem,HillshadeVisible=true})).GetProperty("hillshadeSignature").GetString();
            var png=await shade.GetAsync(new($"https://hikingguide-terrain.local/{sig}/hillshade/13/{(int)tx}/{(int)ty}.png"));
            File.WriteAllBytes(Path.Combine(dir,"hillshade.png"),png);Log("shade "+png.Length);
            var sampler=TerrainTiles!.Sampler;
            await Task.Run(()=>{
                var pixels=sampler.SampleSurface(dem,12,(int)tx/2,(int)ty/2);Log("surface "+pixels.Length);
                var rgb=sampler.Sample(dem,12,(int)tx/2,(int)ty/2);Log("3d "+rgb.Length);
            });
            await window.WeatherMap.WeatherScript("weatherView",new{center=new[]{113.32,24.42},zoom=14});
            foreach(var enable in new[]{false,true}){
                await vm.Map.ShowDemProbe(dem,enable);await Task.Delay(16500);
                await window.WeatherMap.CaptureWeather(Path.Combine(dir,enable?"terrain.png":"contours.png"));
                Log($"GPU {TerrainTiles.SurfaceGeneratedTiles} 3D {TerrainTiles.GeneratedTiles}");
            }
            Check(TerrainTiles.SurfaceGeneratedTiles>0&&TerrainTiles.GeneratedTiles>0,"GPU terrain");
            Log("PASS");return true;
        }catch(Exception ex){Log(ex);return false;}
    }
}
