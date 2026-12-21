using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Maps;
using HikingGuide.Infrastructure.Maps;
using SkiaSharp;

namespace HikingGuide.App.Services;

/// <summary>在线图片解码/编码适配器；几何转换及重采样在Core中独立测试。</summary>
internal sealed class RasterTileReprojectionService(MapTileDiskCache cache)
{
    private readonly SemaphoreSlim _gate=new(4,4);
    public Task<CachedMapTile> GetAsync(RasterReprojectionRequest request,Func<HttpRequestMessage,Task<CachedMapTile>> download,CancellationToken token,bool allowPartial=false)
    {
        var source=request.Source;var capacity=(long)source.CacheCapacityMb*1024*1024;
        var key=$"{RasterTileReprojection.AlgorithmVersion}/{source.TileSize}/{source.CoordinateSystem}/{request.RawCacheIdentity}/{request.Zoom}/{request.X}/{request.Y}";
        // Offline exports must never join an in-flight preview that may contain gaps.
        if (!allowPartial) key += "/export";
        return cache.GetAsync(source.Id,key,capacity,async()=>
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var plan=new RasterTileReprojection(request.Zoom,request.X,request.Y,source.CoordinateSystem,token,source.TileSize);
                async Task<(RasterTileAddress Address, RasterTileImage Image, CachedMapTile Metadata)> ReadTile(RasterTileAddress address)
                {
                    var rawKey=$"{request.RawCacheIdentity}/{address.Zoom}/{address.X}/{address.Y}";
                    var tile=await cache.GetAsync(source.Id,rawKey,capacity,async()=>
                    {
                        using var message=MapTileRequestRegistry.CreateRequest(source,MapTileTemplateParser.BuildTileUrl(request.Template,address.Zoom,address.X,address.Y));
                        try { return await download(message).ConfigureAwait(false); }
                        catch (HttpRequestException ex) when ((ex.StatusCode is null or System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.GatewayTimeout) && !token.IsCancellationRequested && allowPartial)
                        {
                            var servers = MapTileTemplateParser.Parse(source.UrlTemplate).NormalizedTemplates.ToList();
                            if (!servers.Contains(request.Template)) throw;
                            if (servers.Count == 1) await Task.Delay(250,token).ConfigureAwait(false);
                            var next = servers[(servers.IndexOf(request.Template) + 1) % servers.Count];
                            using var retry = MapTileRequestRegistry.CreateRequest(source,
                                MapTileTemplateParser.BuildTileUrl(next,address.Zoom,address.X,address.Y));
                            return await download(retry).ConfigureAwait(false);
                        }
                    },token).ConfigureAwait(false);
                    return (Address:address,Image:Decode(tile.Bytes),Metadata:tile);
                }

                // Preserve the geographic position of every sample. Missing neighbours
                // contribute transparent pixels, never a stretched or uncorrected image.
                var missing = new RasterTileImage(1,1,new byte[4]);
                var noCache = new CachedMapTile([], "image/png", DateTimeOffset.MinValue, false);
                HttpRequestException? failed = null;
                var images=await Task.WhenAll(plan.RequiredTiles.Select(async address =>
                {
                    try { return await ReadTile(address).ConfigureAwait(false); }
                    catch (Exception ex) when (allowPartial && !token.IsCancellationRequested &&
                        ex is HttpRequestException or IOException or InvalidDataException)
                    {
                        if (ex is HttpRequestException http) Interlocked.CompareExchange(ref failed, http, null);
                        return (Address:address, Image:missing, Metadata:noCache);
                    }
                })).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (images.All(v => v.Image == missing))
                {
                    if (failed != null) throw failed;
                    throw new InvalidDataException("纠偏区域的全部原始瓦片均不可用。");
                }
                var rgba=plan.Render(images.ToDictionary(v=>v.Address,v=>v.Image),token);
                if (images.Any(v => v.Image == missing) && !HasVisiblePixels(rgba))
                    throw new InvalidDataException("当前区域没有可用的纠偏像素。");
                using var bitmap=new SKBitmap(new SKImageInfo(source.TileSize,source.TileSize,SKColorType.Rgba8888,SKAlphaType.Premul));
                Marshal.Copy(rgba,0,bitmap.GetPixels(),rgba.Length);
                using var encoded=bitmap.Encode(SKEncodedImageFormat.Png,100);
                return new CachedMapTile(encoded.ToArray(),"image/png",images.Min(v=>v.Metadata.ExpiresAt),images.All(v=>v.Metadata.CanCache));
            }
            finally{_gate.Release();}
        },token);
    }
    private static bool HasVisiblePixels(byte[] rgba)
    {
        for (int i=3;i<rgba.Length;i+=4) if (rgba[i]!=0) return true;
        return false;
    }

    internal static RasterTileImage Decode(byte[] bytes)
    {
        using var image=SKImage.FromEncodedData(bytes)??throw new InvalidDataException("图源返回的内容不是有效地图图片。");
        if(image.Width is <1 or >2048||image.Height is <1 or >2048)throw new InvalidDataException("图源瓦片图片尺寸超出支持范围。");
        using var bitmap=new SKBitmap(new SKImageInfo(image.Width,image.Height,SKColorType.Rgba8888,SKAlphaType.Premul));
        if(!image.ReadPixels(bitmap.Info,bitmap.GetPixels(),bitmap.RowBytes,0,0))throw new InvalidDataException("地图图片解码失败。");
        var pixels=new byte[image.Width*image.Height*4];Marshal.Copy(bitmap.GetPixels(),pixels,0,pixels.Length);
        return new(image.Width,image.Height,pixels);
    }
}
