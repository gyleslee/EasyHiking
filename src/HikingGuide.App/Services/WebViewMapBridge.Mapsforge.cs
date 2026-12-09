using System.IO;
using HikingGuide.Application.Maps;
using Microsoft.Web.WebView2.Core;

namespace HikingGuide.App.Services;

public sealed partial class WebViewMapBridge
{
    private DateTimeOffset lastMapsforgeWarning;
    private async Task ServeMapsforgeAsync(CoreWebView2WebResourceRequestedEventArgs args, Uri uri, CoreWebView2Deferral deferral)
    {
        const string headers = "Content-Type: application/vnd.mapbox-vector-tile\r\nAccess-Control-Allow-Origin: https://hikingguide.local\r\nCache-Control: no-store";
        void Reply(int status, string reason, byte[] bytes) =>
            args.Response = webView.CoreWebView2.Environment.CreateWebResourceResponse(new MemoryStream(bytes, false), status, reason, headers);
        try
        {
            var parts = uri.AbsolutePath.Trim('/').Split('/');
            var app = (App)System.Windows.Application.Current;
            if (uri.Scheme != "https" || args.Request.Method != "GET" || parts.Length != 5 ||
                !Guid.TryParseExact(parts[0], "N", out var id) || parts[1].Length != 64 || !parts[1].All(Uri.IsHexDigit) ||
                !int.TryParse(parts[2], out int z) || !int.TryParse(parts[3], out int x) ||
                !parts[4].EndsWith(".mvt", StringComparison.Ordinal) || !int.TryParse(parts[4][..^4], out int y) ||
                app.MapsforgeTiles is not { } tiles)
            {
                Reply(400, "Bad Request", []);
                return;
            }
            var bytes = await tiles.GetAsync(id, parts[1], new(z, x, y));
            Reply(200, "OK", bytes);
        }
        catch (Exception error) when (error is ArgumentException or OperationCanceledException) { Reply(410, "Gone", []); }
        catch (Exception error)
        {
            if (DateTimeOffset.UtcNow - lastMapsforgeWarning > TimeSpan.FromSeconds(5))
            {
                lastMapsforgeWarning = DateTimeOffset.UtcNow;
                log.Error(error, "MAP 瓦片不可用");
                EventReceived?.Invoke(this, new MapEventMessage(1, "MapError", null, 0,
                    null, null, null, null, null, null, null, null, null, null, null,
                    "MAP 矢量地图：" + error.Message, null));
            }
            Reply(503, "Unavailable", []);
        }
        finally { deferral.Complete(); }
    }
}
