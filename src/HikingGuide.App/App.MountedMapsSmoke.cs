using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.App.ViewModels;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.OfflineTiles;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Maps.Mapsforge;
using HikingGuide.Infrastructure.Projects;
using Microsoft.Web.WebView2.Wpf;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunMountedMapsSmokeAsync(MainWindow window,MainViewModel main,string output)
    {
        var checks=new Dictionary<string,bool>();
        var samples=new Dictionary<string,JsonElement>();
        string? error=null;
        var folder=Path.GetDirectoryName(output)!;
        async Task Wait(Func<Task<bool>> condition,string reason)
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(50));
            try{while(!await condition())await Task.Delay(200,timeout.Token);}
            catch(OperationCanceledException){throw new TimeoutException(reason);}
        }
        try
        {
            await Wait(()=>Task.FromResult(main.Map.IsReady),"地图未初始化");
            var work=Environment.GetEnvironmentVariable("HIKINGGUIDE_G6_HOME")!;
            var input=Environment.GetEnvironmentVariable("HIKINGGUIDE_G6_MAPS")!;
            var vector=Environment.GetEnvironmentVariable("HIKINGGUIDE_G6_VECTOR")!;
            var rasterPm=Directory.GetFiles(input,"22222*.pmtiles").Single();
            var webp=Path.Combine(input,"广东X.mbtiles");
            var png=Path.Combine(input,"RD25SW-17.mbtiles");
            var xyzWebp=Path.Combine(work,"实景 XYZ WebP");
            var xyzPng=Path.Combine(work,"实景 XYZ PNG");
            var xyzMvt=Path.Combine(work,"实景 XYZ MVT");
            var mvtMb=Path.Combine(vector,"liechtenstein.mbtiles");
            var mvtPm=Path.Combine(vector,"protomaps(vector)ODbL_firenze.pmtiles");
            var manager=new MapSourceManagerWindow(GlobalSettingsService,MapSourceTestService,MapSourceTemplateService){Owner=window};
            manager.Show();
            var tabs=T10ManualField<TabControl>(manager,"LibraryTabs");
            tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(t=>t.Header?.ToString()=="离线地图");
            await T10ManualLayoutAsync(manager);
            var panel=T10ManualField<MountedMapsPanel>(manager,"MountedPanel");
            await panel.ImportAsync([rasterPm,webp,png,xyzWebp,xyzPng,xyzMvt,mvtMb,mvtPm]);
            var manifest=MountedCatalog.Read();
            checks["管理面板实读 8 个来源"]=manifest.Sources.Length==8;
            if(!checks["管理面板实读 8 个来源"])
                throw new InvalidDataException(string.Join(", ",manifest.Sources.Select(s=>s.Info.Name+" "+s.Info.Format)));
            var settings=GlobalSettingsService.Current;
            Guid Config(string path)
            {
                var file=manifest.Sources.Single(f=>f.Path.Equals(Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase));
                return file.Id;
            }
            Guid Source(string path)=>settings.MapSources.Single(s=>s.OfflineCollectionId==Config(path)).Id;
            checks["有效瓦片直接进入图源库"]=settings.MapSources.Count(s=>s.OfflineCollectionId.HasValue&&s.ManagedMountedFile)==8;
            await CaptureT10ClientAsync(manager,Path.Combine(folder,"01-离线地图管理.png"));
            manager.Close();
            var view=FavoritesPanel.Descendants<WebView2>(window).First(w=>w.Source?.Host=="hikingguide.local");
            async Task<JsonElement> Js(string expression)=>JsonSerializer.Deserialize<JsonElement>(await view.CoreWebView2.ExecuteScriptAsync(expression));
            Task<JsonElement> State()=>Js("window.hikingGuideMountedTest.inspect()");
            async Task Capture(string name)
            {
                GlobalSettingsService.NotifyMapSettingsChanged();
                await Task.Delay(400);
                samples[name]=await State();
                await CaptureT10ClientAsync(window,Path.Combine(folder,name+".png"));
            }
            async Task<bool> Ready(string prefix,string type)=> (await State()).GetProperty("sources").EnumerateArray().Any(s=>
                s.GetProperty("id").GetString()!.StartsWith(prefix)&&s.GetProperty("type").GetString()==type&&s.GetProperty("readyTiles").GetInt32()>0);

            settings.OsmRoads.Enabled=false;
            settings.OfflineTerrain=new(){ContoursVisible=false,HillshadeVisible=false};
            settings.Terrain3D=new();
            var clock=Stopwatch.StartNew();
            await Js("window.hikingGuideGeoDeskTest.camera([113.293,23.185],15.5);true");
            settings.MapLayerStack=new(){BaseSourceId=Source(rasterPm),Overlay1SourceId=Source(webp),Overlay1Visible=true,
                Overlay1Opacity=.5,Overlay2SourceId=Source(xyzWebp),Overlay2Visible=false};
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await Wait(async()=>await Ready("mounted-base","raster")&&await Ready("mounted-overlay1","raster"),"PMTiles 底图或透明 WebP 专题未绘制");
            checks["栅格 PMTiles 与透明 WebP MBTiles 同屏"]=true;
            samples["广州首幅图耗时毫秒"]=JsonSerializer.SerializeToElement(clock.ElapsedMilliseconds);
            await Capture("02-PMTiles底图与WebP透明MBTiles");
            await Js("window.hikingGuideMountedTest.pixels('overlay1',15,26696,14213);true");
            await Wait(async()=> (await Js("window.hikingGuideMountedTest.pixelResult")).ValueKind==JsonValueKind.Object,"WebP 像素验证超时");
            var pixels=await Js("window.hikingGuideMountedTest.pixelResult");
            samples["WebP Alpha 像素级数据"]=pixels;
            checks["WebP 完全透明与半透明像素保留"]=pixels.TryGetProperty("transparent",out var zero)&&zero.GetInt32()>0&&
                pixels.GetProperty("untouched").GetInt32()==zero.GetInt32()&&pixels.GetProperty("partial").GetInt32()>0&&
                pixels.GetProperty("mismatch").GetInt32()==0;

            settings.MapLayerStack=settings.MapLayerStack with{Overlay2Visible=true,Overlay2Opacity=.38};
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await Wait(()=>Ready("mounted-overlay2","raster"),"XYZ WebP 未绘制");
            checks["三个槽位含两层透明栅格"]=true;
            await Capture("03-三个槽位透明叠加");

            if(DemCatalog.Databases.FirstOrDefault(d=>d.Name.Contains("Fathom",StringComparison.OrdinalIgnoreCase)) is {} dem)
            {
                async Task<bool> GpuReady()
                {
                    var gpu=await Js("window.hikingGuideGpuTest.inspect()");
                    return gpu.TryGetProperty("tiles",out var tiles)&&tiles.GetInt32()>0;
                }
                settings.OfflineTerrain=new(){DemDatabaseId=dem.Id,ContoursVisible=true,HillshadeVisible=true};
                settings.Terrain3D=new(){TerrainDemDatabaseId=dem.Id};
                await main.Map.ApplyGlobalMapLayersAsync(true);
                await Wait(async()=>await GpuReady()&&await Ready("mounted-overlay1","raster"),"2D 动态等高线与离线透明层未能同屏");
                checks["2D GPU 等高线与离线专题共存"]=true;
                await Capture("03B-二维透明层与GPU等高线");
                settings.Terrain3D=new(){TerrainDemDatabaseId=dem.Id,Enabled=true};
                await main.Map.ApplyGlobalMapLayersAsync(true);
                await Js("window.hikingGuideGeoDeskTest.camera([113.293,23.185],15.5,50,25);true");
                await Wait(async()=> (await State()).GetProperty("terrain").GetBoolean()&&await Ready("mounted-overlay1","raster")&&await GpuReady(),
                    "透明离线瓦片未能与 3D 地形同时显示");
                checks["真实 3D Terrain 与透明栅格同屏"]=true;
                await Capture("04-透明离线栅格3D");
                settings.Terrain3D=settings.Terrain3D with{Enabled=false};
                settings.OfflineTerrain=new(){ContoursVisible=false,HillshadeVisible=false};
            }
            settings.MapLayerStack=new(){BaseSourceId=Source(mvtPm)};
            await Js("window.hikingGuideGeoDeskTest.camera([11.254,43.766],12.6,0,0);true");
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await Wait(async()=>await Ready("mounted-base","vector")&&(await State()).GetProperty("rendered").GetInt32()>8,"佛罗伦萨 PMTiles MVT 未绘制");
            checks["真实 PMTiles MVT 矢量绘制"]=true;
            await Capture("05-佛罗伦萨PMTiles-MVT");
            settings.MapLayerStack=new(){BaseSourceId=Source(mvtMb)};
            await Js("window.hikingGuideGeoDeskTest.camera([9.521,47.140],12,0,0);true");
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await Wait(async()=>await Ready("mounted-base","vector")&&(await State()).GetProperty("rendered").GetInt32()>8,"列支敦士登 MBTiles MVT 未绘制");
            checks["真实 MBTiles MVT 矢量绘制"]=true;
            await Capture("06-列支敦士登MBTiles-MVT");
            var external=new MountedTileCollection(Guid.NewGuid(),"OpenMapTiles 验收映射",[new(Config(mvtMb),0)]);
            var adapted=external with{
                Schema=new(){["transportation"]="roads",["building"]="buildings",["place"]="places",["waterway"]="waterways"},
                Fields=new(){["highway"]="class",["name"]="name:latin"}};
            MountedCatalog.Save(manifest with{Collections=[..manifest.Collections,adapted]});
            var mappedSource = new MapSourceDefinition {Name=adapted.Name, OfflineCollectionId=adapted.Id, OfflineHasVector=true};
            settings.MapSources.Add(mappedSource);
            settings.MapLayerStack=new(){BaseSourceId=mappedSource.Id};
            var elevate=VectorThemes.Themes.FirstOrDefault(t=>t.Name=="Elevate");
            if(elevate is not null)VectorThemes.SetBinding(external.Id,new(elevate.Id,elevate.DefaultMode,[]));
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await Wait(async()=> (await State()).GetProperty("layers").EnumerateArray().Any(l=>l.GetProperty("id").GetString()!.Contains("-xml-")),
                "外部 MVT Schema 映射后未命中 G4 主题");
            checks["OpenMapTiles Schema 映射命中 G4 主题"]=true;
            await Capture("06B-外部MVT Schema主题映射");

            settings.MapLayerStack=new(){BaseSourceId=Source(xyzMvt)};
            static (double Lon,double Lat) Coordinates(int zoom,int x,int y)
            {
                var size=1<<zoom;
                return ((x+.5)/size*360-180,Math.Atan(Math.Sinh(Math.PI*(1-2*(y+.5)/size)))*180/Math.PI);
            }
            var xyzPosition=Coordinates(12,2155,1440);
            await Js(FormattableString.Invariant($"window.hikingGuideGeoDeskTest.camera([{xyzPosition.Lon},{xyzPosition.Lat}],12,0,0);true"));
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await Wait(async()=>await Ready("mounted-base","vector")&&(await State()).GetProperty("rendered").GetInt32()>3,"XYZ MVT 未绘制");
            checks["真实 XYZ MVT 矢量瓦片"]=true;
            await Capture("06C-实际地物XYZ-MVT");

            settings.MapLayerStack=new(){BaseSourceId=Source(png),Overlay1SourceId=Source(xyzPng),Overlay1Visible=true,Overlay1Opacity=.5};
            var (lon,lat)=Coordinates(15,26254,14372);
            await Js(FormattableString.Invariant($"window.hikingGuideGeoDeskTest.camera([{lon},{lat}],16.5);true"));
            await main.Map.ApplyGlobalMapLayersAsync(true);
            await Wait(async()=>await Ready("mounted-base","raster")&&await Ready("mounted-overlay1","raster"),"真实 PNG MBTiles 或 XYZ 瓦片未绘制");
            checks["真实 PNG MBTiles 与 XYZ PNG 瓦片"]=true;
            await Js("window.hikingGuideMountedTest.pixels('overlay1',15,26254,14372);true");
            await Wait(async()=> (await Js("window.hikingGuideMountedTest.pixelResult")).ValueKind==JsonValueKind.Object,"PNG 像素验证超时");
            var pngPixels=await Js("window.hikingGuideMountedTest.pixelResult");
            samples["PNG Alpha 像素级数据"]=pngPixels;
            checks["调色板 PNG 当前样本保留 Alpha"]=pngPixels.TryGetProperty("transparent",out var empty)&&empty.GetInt32()>0&&
                pngPixels.GetProperty("untouched").GetInt32()==empty.GetInt32()&&pngPixels.GetProperty("opaque").GetInt32()>0&&
                pngPixels.GetProperty("mismatch").GetInt32()==0;
            await Capture("07-PNG-MBTiles和XYZ");
            var data=new ApplicationDataPaths().RootDirectory;
            var maps=new MapsforgeCatalog(data).Read();
            var mapBase=maps.Combinations.FirstOrDefault(c=>c.Name=="广东底图");
            var golBase=new PbfMapCatalog(Path.Combine(data,"pbf-map-catalog.json"),new GeoDeskTool(GeoDeskTool.DefaultPath))
                .Read().Configurations.FirstOrDefault(c=>c.Name=="广东广西海南");
            foreach(var (id,name,isGol) in new[]
            {
                (mapBase?.Id,"08-MAP底图与透明MBTiles",false),
                (golBase?.Id,"09-GOL底图与透明XYZ",true)
            })
            {
                if(id is not Guid known)continue;
                var original=new MapSourceDefinition{Name=name,Usage=MapSourceUsage.Both,MaxZoom=isGol?14:21};
                if(isGol)original.GeoDeskConfigurationId=known;else original.MapsforgeConfigurationId=known;
                settings.MapSources.Add(original);
                settings.MapLayerStack=new(){BaseSourceId=original.Id,
                    Overlay1SourceId=Source(isGol?xyzWebp:webp),Overlay1Visible=true,Overlay1Opacity=.43};
                await Js("window.hikingGuideGeoDeskTest.camera([113.293,23.185],15.5,0,0);true");
                await main.Map.ApplyGlobalMapLayersAsync(true);
                await Wait(async()=>await Ready("mounted-overlay1","raster")&&
                    (await Js("window.hikingGuideGeoDeskTest.inspect()")).GetProperty("rendered").GetInt32()>0,
                    $"{name} 未完成同屏绘制");
                checks[name]=true;
                await Capture(name);
            }
            var satelliteJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            satelliteJson.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            if(Environment.GetEnvironmentVariable("HIKINGGUIDE_G6_SATELLITE") is {} satelliteFile&&File.Exists(satelliteFile)&&
                JsonSerializer.Deserialize<MapSourceDefinition>(await File.ReadAllTextAsync(satelliteFile),satelliteJson) is {} satellite)
            {
                settings.MapSources.Add(satellite);
                foreach(var test in new[]{(Path:xyzPng,Lon:lon,Lat:lat,Name:"10-卫星底图与透明PNG"),
                    (Path:xyzWebp,Lon:113.293,Lat:23.185,Name:"11-卫星底图与透明WebP")})
                {
                    settings.MapLayerStack=new(){BaseSourceId=satellite.Id,Overlay1SourceId=Source(test.Path),Overlay1Visible=true,Overlay1Opacity=.5};
                    await Js(FormattableString.Invariant($"window.hikingGuideGeoDeskTest.camera([{test.Lon},{test.Lat}],16.5,0,0);true"));
                    await main.Map.ApplyGlobalMapLayersAsync(true);
                    try
                    {
                        await Wait(async()=>await Ready("mounted-overlay1","raster")&&
                            (await State()).GetProperty("baseRasterReady").GetInt32()>0,"卫星源或透明专题未加载");
                        checks[test.Name]=true;
                        await Capture(test.Name);
                    }
                    catch(TimeoutException unavailable){samples[test.Name]=JsonSerializer.SerializeToElement(unavailable.Message);}
                }
            }
            samples["读服务指标"]=JsonSerializer.SerializeToElement(MountedTiles.Metrics);
            await GlobalSettingsService.SaveAsync();
        }
        catch(Exception e){error=e.ToString();}
        bool passed=checks.Count>=9&&checks.Values.All(value=>value)&&error is null;
        await File.WriteAllTextAsync(output,JsonSerializer.Serialize(new{Passed=passed,Checks=checks,Samples=samples,Error=error},
            new JsonSerializerOptions{WriteIndented=true}));
        return passed;
    }
}
