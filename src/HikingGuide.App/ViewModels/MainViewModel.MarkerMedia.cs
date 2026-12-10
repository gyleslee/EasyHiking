using System.IO;
using HikingGuide.Application.Maps;
using HikingGuide.App.Services;
using HikingGuide.App.LocalTracks;
using HikingGuide.Core.Models;
namespace HikingGuide.App.ViewModels;
public sealed partial class MainViewModel
{
    internal HikingGuide.Application.Media.IExternalMediaDownloadService? MarkerDownloaderForAutomation {get;set;}
    internal void OpenMarkerMediaForAutomation()=>_=OpenMarkerImageViewerAsync();
    private readonly SemaphoreSlim _localMarkerThumbnails = new(3,3);
    private readonly SemaphoreSlim _networkMarkerThumbnails = new(4,4);
    private CancellationTokenSource _markerThumbnailLifetime = new();
    private Guid? _markerThumbnailProject;
    private long _markerThumbnailRevision;
    private readonly Dictionary<string,byte[]> _markerThumbnailBytes = [];
    private async Task PrepareMarkerThumbnailAsync(MapEventMessage request)
    {
        var project = CurrentProject;
        var id = request.WaypointId ?? request.GuideNodeId;
        if (project is null || project.Id != request.ProjectId || id is null) return;
        if (_markerThumbnailProject != project.Id) _markerThumbnailBytes.Clear();
        if (_markerThumbnailProject != project.Id || _markerThumbnailRevision != request.Revision ||
            _markerThumbnailLifetime.IsCancellationRequested)
        {
            _markerThumbnailLifetime.Cancel();
            _markerThumbnailLifetime.Dispose();
            _markerThumbnailLifetime = new();
            _markerThumbnailProject = project.Id;
            _markerThumbnailRevision = request.Revision;
        }

        var token = _markerThumbnailLifetime.Token;
        var blobs = project.MediaAttachments.Where(a => a.OwnerId == id).OrderBy(a => a.DisplayOrder)
            .Select(a => project.MediaBlobs.FirstOrDefault(b => b.Id == a.MediaBlobId)).OfType<MediaBlob>().ToArray();
        var references = project.ExternalMediaReferences.Where(a => a.OwnerId == id).OrderBy(a => a.DisplayOrder)
            .Select(a => a.Url).Distinct().ToArray();
        try
        {
            var linkedPath = references.Length == 0 ? null :
                await Task.Run(() => references.Select(LocalTrackPhotos.ResolveDownload).FirstOrDefault(path => path is not null), token);
            var key = $"{project.Id}/{id}/{blobs.FirstOrDefault()?.Id}/{linkedPath}/{references.FirstOrDefault()}";
            if (!_markerThumbnailBytes.TryGetValue(key, out var bytes))
            {
                bytes = await ReadLocalMarkerThumbnailAsync(project, blobs, linkedPath, token);
                if (bytes is null && references.FirstOrDefault() is { } url)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    if (request.RequestId == 0) timeout.CancelAfter(TimeSpan.FromSeconds(9));
                    await _networkMarkerThumbnails.WaitAsync(timeout.Token);
                    try
                    {
                        var downloader = MarkerDownloaderForAutomation ?? _externalMediaDownloader;
                        var download = await Task.Run(() => downloader.DownloadAsync(url, cancellationToken: timeout.Token), timeout.Token);
                        bytes = await _thumbnails.GetDownloadedThumbnailAsync(download, timeout.Token);
                    }
                    finally { _networkMarkerThumbnails.Release(); }
                }
                token.ThrowIfCancellationRequested();
                if (bytes is null)
                {
                    await Map.SetMarkerPopupErrorAsync(project.Id, request.Revision, id.Value, "没有可读取的标注图片。");
                    return;
                }
                if (_markerThumbnailBytes.Count >= 256) _markerThumbnailBytes.Remove(_markerThumbnailBytes.Keys.First());
                _markerThumbnailBytes[key] = bytes;
            }
            if (!token.IsCancellationRequested && ReferenceEquals(CurrentProject, project))
                await Map.SetMarkerPopupThumbnailAsync(project.Id, request.Revision, id.Value, bytes);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            _log.Warning($"标注缩略图暂不可用：{error.GetType().Name}");
            await Map.SetMarkerPopupErrorAsync(project.Id, request.Revision, id.Value, "缩略图暂不可用，点击下载并查看可重试。");
        }
    }

    private async Task<byte[]?> ReadLocalMarkerThumbnailAsync(HikingProject project, MediaBlob[] blobs,
        string? linkedPath, CancellationToken token)
    {
        if (blobs.Length == 0 && linkedPath is null) return null;
        await _localMarkerThumbnails.WaitAsync(token);
        try
        {
            foreach (var blob in blobs)
            {
                try { return await _thumbnails.GetInternalThumbnailAsync(project, blob, token); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
                { _log.Warning($"项目标注缩略图无法读取：{error.GetType().Name}"); }
            }
            if (linkedPath is not null)
            {
                try { return await _thumbnails.GetExternalThumbnailAsync(linkedPath, token); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
                { _log.Warning($"外置标注缩略图无法读取：{error.GetType().Name}"); }
            }
            return null;
        }
        finally { _localMarkerThumbnails.Release(); }
    }

    private bool _markerViewerActive;
    private async Task OpenMarkerImageViewerAsync()
    {
        if(_markerViewerActive||CurrentProject is not {} project||SelectedMarker is not {} marker)return;
        _markerViewerActive=true;
        try
        {
            StatusText="正在准备同轨迹图片标注顺序…";
            var album=await Task.Run(()=>new HikingGuide.Application.Media.MarkerPhotoNavigation().Build(project,marker));
            if(!ReferenceEquals(CurrentProject,project)||_applicationClosePending)return;
            var index=album.ToList().FindIndex(m=>m.Id==marker.Id);var saved=false;
            IReadOnlyList<FavoriteImageViewItem> Items(MapMarkerBase owner)=>BuildMarkerImageItems(project,owner,()=>saved=true);
            bool CanMove(int step)=>ReferenceEquals(CurrentProject,project)&&index>=0&&index+step>=0&&index+step<album.Count;
            ImageViewerGroup? Navigate(int step)
            {
                if(!CanMove(step))return null;index+=step;var next=album[index];
                if(_mapNodes.TryGetValue(next.Id,out var node))SelectNavigationNode(node,false);
                _ = Map.SetPhotoViewerMarkerAsync(next);
                return new($"{next.Name??"标注"}｜图片",Items(next));
            }
            var items=Items(marker);if(items.Count==0){StatusText="该标注没有图片。";return;}
            var viewer=new FavoriteImageViewerWindow(items,title:$"{marker.Name??"标注"}｜图片",navigate:Navigate,canNavigate:CanMove){Owner=System.Windows.Application.Current.MainWindow};
            await Map.SetPhotoViewerMarkerAsync(marker);
            try { StatusText="同轨迹有图片标注已就绪。"; viewer.ShowDialog(); }
            finally { await Map.SetPhotoViewerMarkerAsync(null); }
            if(saved)RefreshProjectView();
        }
        catch(Exception error){_log.Error(error,"打开标注图片失败");_dialogs.ShowError("打开图片失败",error.Message);}
        finally{_markerViewerActive=false;}
    }
    private IReadOnlyList<FavoriteImageViewItem> BuildMarkerImageItems(HikingProject project,MapMarkerBase marker,Action saved)
    {
        var items=new List<FavoriteImageViewItem>();
        foreach(var attachment in project.MediaAttachments.Where(a=>a.OwnerId==marker.Id).OrderBy(a=>a.DisplayOrder))
        {
            var blob=project.MediaBlobs.First(b=>b.Id==attachment.MediaBlobId);
            items.Add(new(attachment.OriginalFileName??"项目图片",async token=>{var bytes=await Task.Run(()=>_projectMedia.ReadOriginalAsync(blob,token),token);return await Task.Run(()=>ProjectPhotoDecoder.Decode(bytes),token);},attachment.DisplayOrder));
        }
        foreach(var reference in project.ExternalMediaReferences.Where(r=>r.OwnerId==marker.Id&&!project.MediaAttachments.Any(a=>a.OwnerId==marker.Id&&a.SourceReference==r.Url)).OrderBy(r=>r.DisplayOrder))
            items.Add(new(reference.DisplayName??"网络图片",async token=>{var result=await Task.Run(()=>(MarkerDownloaderForAutomation??_externalMediaDownloader).DownloadAsync(reference.Url,cancellationToken:token),token);token.ThrowIfCancellationRequested();await SaveExternalToProjectAsync(project,reference,result);saved();return await Task.Run(async()=>ProjectPhotoDecoder.Decode(await File.ReadAllBytesAsync(result.CachePath,token)),token);},reference.DisplayOrder));
        return items;
    }
}
