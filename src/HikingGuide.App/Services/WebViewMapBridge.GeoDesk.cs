using System.IO;
using HikingGuide.Application.Maps;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using Microsoft.Web.WebView2.Core;

namespace HikingGuide.App.Services;

public sealed partial class WebViewMapBridge
{
    private DateTimeOffset _lastGeoDeskFailure;
    private async Task ServeGeoDeskAsync(CoreWebView2WebResourceRequestedEventArgs args, Uri uri, CoreWebView2Deferral deferral)
    {
        const string headers = "Access-Control-Allow-Origin: https://hikingguide.local\r\nCache-Control: no-store";
        void Reply(int status, string reason, byte[] bytes) =>
            args.Response = webView.CoreWebView2.Environment.CreateWebResourceResponse(new MemoryStream(bytes, false), status, reason,
                "Content-Type: application/vnd.mapbox-vector-tile\r\n" + headers);
        try
        {
            var path = uri.AbsolutePath.Trim('/').Split('/');
            if (uri.Scheme != "https" || args.Request.Method != "GET" || path.Length != 5 ||
                !Guid.TryParseExact(path[0], "N", out var id) || path[1].Length != 64 || !path[1].All(Uri.IsHexDigit) ||
                !path[4].EndsWith(".mvt", StringComparison.Ordinal) ||
                !int.TryParse(path[2], out var z) || !int.TryParse(path[3], out var x) ||
                !int.TryParse(path[4][..^4], out var y) ||
                ((App)System.Windows.Application.Current).GeoDeskTiles is not { } tiles)
            {
                Reply(400, "Bad Request", []);
                return;
            }
            var bytes = await tiles.GetAsync(id, path[1], new(z, x, y));
            if (tiles.TakePartialWarning() is { } partial && DateTimeOffset.UtcNow - _lastGeoDeskFailure > TimeSpan.FromSeconds(5))
            {
                _lastGeoDeskFailure = DateTimeOffset.UtcNow;
                log.Warning(partial);
                EventReceived?.Invoke(this, new MapEventMessage(1, "MapError", null, 0,
                    null, null, null, null, null, null, null, null, null, null, null, partial, null));
            }
            Reply(200, "OK", bytes);
        }
        catch (ArgumentException) { Reply(410, "Gone", []); }
        catch (OperationCanceledException) { Reply(410, "Gone", []); }
        catch (Exception error)
        {
            if (DateTimeOffset.UtcNow - _lastGeoDeskFailure > TimeSpan.FromSeconds(5))
            {
                _lastGeoDeskFailure = DateTimeOffset.UtcNow;
                log.Error(error, "GOL 矢量瓦片生成失败");
                EventReceived?.Invoke(this, new MapEventMessage(1, "MapError", null, 0,
                    null, null, null, null, null, null, null, null, null, null, null,
                    "GOL 矢量地图：" + error.Message, null));
            }
            Reply(503, "Unavailable", []);
        }
        finally { deferral.Complete(); }
    }
}
