using HikingGuide.Application.Maps;
using HikingGuide.Core.Models;

namespace HikingGuide.Application.Tests;

public sealed class MapCoordinateSystemTests
{
    [Theory]
    [InlineData("x={x}&y={y}&z={z}")]
    [InlineData("x={$x}&y={$y}&z={$z}")]
    public void ExplicitNumberedServers(string variables)
    {
        var url="https://maps{switch:1,2,3,4}.example.com/vt?lyrs=y&hl=zh-CN&gl=CN&"+variables+"&scale=2";
        var parsed=MapTileTemplateParser.Parse(url);
        Assert.Equal(new[]{"1","2","3","4"},parsed.ServerTokens);
        Assert.Equal("https://maps4.example.com/vt?lyrs=y&hl=zh-CN&gl=CN&x=53940&y=26421&z=16&scale=2",
            MapTileTemplateParser.BuildTileUrl(parsed.NormalizedTemplates[3],16,53940,26421));
        var source=new MapSourceDefinition{UrlTemplate=url,TileSize=512,CoordinateSystem=MapSourceCoordinateSystem.Gcj02};
        var copy=source.DeepCopy();
        Assert.Equal(512,copy.TileSize);
        copy.TileSize=256;
        Assert.NotEqual(OfflineMapSourceIdentity.Fingerprint(source),OfflineMapSourceIdentity.Fingerprint(copy));
    }

    [Fact]public void UserAutonaviTemplateExpandsFourServersAndPreservesRaw()
    {
        const string raw="http://webst{$s}.is.autonavi.com/appmaptile?x={x}&y={y}&z={z}&lang=zh_cn&size=1&scale=1&style=8";
        var parsed=MapTileTemplateParser.Parse(raw);
        Assert.Equal(raw,parsed.RawTemplate);Assert.Equal(new[]{"01","02","03","04"},parsed.ServerTokens);
        Assert.Contains("webst04.is.autonavi.com",parsed.NormalizedTemplates[3]);Assert.DoesNotContain("{$s}",parsed.NormalizedTemplates[0]);
    }
    [Fact]public void CoordinateChangesInvalidateVirtualUrlsButKeepRawCacheReusable()
    {
        var source=new MapSourceDefinition{UrlTemplate="https://tiles.example/{z}/{x}/{y}",CoordinateSystem=MapSourceCoordinateSystem.Wgs84};
        var registry=new MapTileRequestRegistry();
        Uri Register()=>new(MapTileTemplateParser.BuildTileUrl(registry.Register(MapLayerStackService.Build(new(){BaseSourceId=source.Id},[source]))[0].Templates[0],16,53940,26421));
        var old=Register();using var normal=registry.Resolve(old)!;
        Assert.False(normal.Options.TryGetValue(MapTileRequestRegistry.ReprojectionRequestKey,out _));
        Assert.True(normal.Options.TryGetValue(MapTileRequestRegistry.CacheRequestKey,out var raw));
        source.CoordinateSystem=MapSourceCoordinateSystem.Gcj02;var updated=Register();Assert.NotEqual(old,updated);Assert.Null(registry.Resolve(old));
        using var gcj=registry.Resolve(updated)!;Assert.True(gcj.Options.TryGetValue(MapTileRequestRegistry.ReprojectionRequestKey,out var correction));
        Assert.Equal(MapSourceCoordinateSystem.Gcj02,correction!.Source.CoordinateSystem);
        gcj.Options.TryGetValue(MapTileRequestRegistry.CacheRequestKey,out var sharedRaw);Assert.Equal(raw,sharedRaw);
        source.Headers["Authorization"]="new";Assert.False(correction.Source.Headers.ContainsKey("Authorization"));
    }
    [Fact]public void UnknownCoordinateSystemRejectedAndCopyPreservesIt()
    {
        var source=new MapSourceDefinition{UrlTemplate="https://tiles.example/{z}/{x}/{y}",CoordinateSystem=MapSourceCoordinateSystem.Bd09};
        Assert.Equal(MapSourceCoordinateSystem.Bd09,source.DeepCopy().CoordinateSystem);
        source.CoordinateSystem=(MapSourceCoordinateSystem)99;Assert.False(new MapSourceTemplateService().Validate(source).IsValid);
    }
}
