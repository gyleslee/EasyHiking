using System.IO;
using Microsoft.Web.WebView2.Core;

namespace HikingGuide.App.Services;

public sealed partial class WebViewMapBridge
{
    private DateTime lastMountedWarning;
    private async Task ServeMountedAsync(CoreWebView2WebResourceRequestedEventArgs args,Uri uri,CoreWebView2Deferral deferral)
    {
        void Reply(int status,string reason,string mime,byte[] bytes)
        {
            args.Response=webView.CoreWebView2.Environment.CreateWebResourceResponse(new MemoryStream(bytes,false),status,reason,
                $"Content-Type: {mime}\r\nAccess-Control-Allow-Origin: https://hikingguide.local\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff");
        }
        try
        {
            var parts=uri.AbsolutePath.Trim('/').Split('/');
            if(uri.Scheme!="https"||args.Request.Method!="GET"||parts.Length!=5||
                !Guid.TryParseExact(parts[0],"N",out var id)||parts[1].Length!=64||!parts[1].All(Uri.IsHexDigit)||
                !int.TryParse(parts[2],out int z)||!int.TryParse(parts[3],out int x)||!parts[4].EndsWith(".tile",StringComparison.Ordinal)||
                !int.TryParse(parts[4][..^5],out int y)||((App)System.Windows.Application.Current).MountedTiles is not {} maps)
            {Reply(400,"Invalid request","text/plain",[]);return;}
            var tile=await maps.ReadAsync(id,parts[1],new(z,x,y));
            if(tile is null)Reply(404,"No tile","text/plain",[]);
            else Reply(200,"OK",tile.ContentType,tile.Bytes);
        }
        catch(Exception e) when(e is ArgumentException or OperationCanceledException){Reply(410,"Expired","text/plain",[]);}
        catch(Exception e)
        {
            if(DateTime.UtcNow-lastMountedWarning>TimeSpan.FromSeconds(5))
            {lastMountedWarning=DateTime.UtcNow;log.Error(e,"读取本地离线地图瓦片失败");}
            Reply(503,"Unavailable","text/plain",[]);
        }
        finally{deferral.Complete();}
    }
}
