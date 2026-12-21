using System.IO;
using System.Security.Cryptography;
using System.Text;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Media;
using HikingGuide.Infrastructure.Projects;
using HikingGuide.Infrastructure.TrackFiles;

namespace HikingGuide.App.LocalTracks;

internal static class LocalTrackPhotos
{
    internal sealed record Photo(string Name, MediaBlob? Blob, string? Path, string? Url = null)
    {
        internal async Task<byte[]> ReadAsync(CancellationToken token)
        {
            if (Blob is { } blob) return await new ProjectMediaContentService().ReadOriginalAsync(blob, token);
            if (Path is not { } path) throw new IOException("图片还没有下载。");
            LocalTrackOperations.RequireRealPath(path);
            if (new FileInfo(path).Length > 25L * 1024 * 1024) throw new IOException("图片超过 25 MB。");
            return await File.ReadAllBytesAsync(path, token);
        }
    }

    internal static ILookup<Guid, Photo> Find(TrackImportResult result, IReadOnlyDictionary<string, string>? downloads = null)
    {
        var blobs = result.MediaBlobs.ToDictionary(blob => blob.Id);
        var entries = new List<(Guid Owner, Photo Photo)>();
        foreach (var attachment in result.MediaAttachments.OrderBy(item => item.DisplayOrder))
            if (blobs.TryGetValue(attachment.MediaBlobId, out var blob))
                entries.Add((attachment.OwnerId, new(attachment.OriginalFileName ?? "内嵌图片", blob, null, attachment.SourceReference)));
        foreach (var (id, relative) in result.LocalImageReferences.Distinct())
            if (ResolveRelative(result.SourceFile, relative) is { } path)
                entries.Add((id, new(Path.GetFileName(path), null, path)));
        var linked = entries.Where(item => item.Photo.Url is not null)
            .Select(item => (item.Owner, item.Photo.Url)).ToHashSet();
        var paths = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var reference in result.ExternalMediaReferences.OrderBy(item => item.DisplayOrder))
        {
            if (!linked.Add((reference.OwnerId, reference.Url))) continue;
            if (!paths.TryGetValue(reference.Url, out var path))
            {
                path = downloads?.GetValueOrDefault(reference.Url) ?? ResolveDownload(reference.Url);
                paths.Add(reference.Url, path);
            }
            if (path is not null)
                entries.Add((reference.OwnerId, new(reference.DisplayName ?? Path.GetFileName(path), null, path, reference.Url)));
        }
        return entries.ToLookup(item => item.Owner, item => item.Photo);
    }

    internal static string? ResolveRelative(string? source, string relative)
    {
        try
        {
            if (source is null || Path.IsPathRooted(relative) ||
                Path.GetDirectoryName(source) is not { } parent) return null;
            var path = Path.GetFullPath(Path.Combine(parent, relative));
            if (!LocalTrackIndex.Contains(parent, path) || !File.Exists(path)) return null;
            LocalTrackOperations.RequireRealPath(path);
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static string LinkPath(string url) => Path.Combine(new ApplicationDataPaths().RootDirectory,
        "LocalTrackLibrary", "photo-links", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))) + ".txt");

    internal static string? ResolveDownload(string url)
    {
        try
        {
            var link = LinkPath(url);
            if (!File.Exists(link)) return null;
            var path = File.ReadAllText(link);
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) return null;
            LocalTrackOperations.RequireRealPath(path);
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    internal static async Task BindDownloadAsync(string url, string photoPath, CancellationToken token)
    {
        var link = LinkPath(url);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var temp = link + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, Path.GetFullPath(photoPath), token);
            File.Move(temp, link, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal static async Task AttachToImportAsync(TrackImportResult result, CancellationToken token,
        ICollection<string>? errors = null, IReadOnlyDictionary<string, string>? downloads = null)
    {
        var photos = Find(result, downloads);
        var blobsByHash = result.MediaBlobs.ToLookup(blob => blob.Sha256, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var hashesById = result.MediaBlobs.ToDictionary(blob => blob.Id, blob => blob.Sha256);
        var attachmentsByOwner = result.MediaAttachments.ToLookup(attachment => attachment.OwnerId);
        foreach (var point in result.Waypoints)
        {
            var existing = attachmentsByOwner[point.Id];
            var seen = existing.Select(item => hashesById.GetValueOrDefault(item.MediaBlobId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var index = existing.Select(item => item.DisplayOrder).DefaultIfEmpty(-1).Max() + 1;
            foreach (var photo in photos[point.Id].Where(photo => photo.Blob is null))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var bytes = await photo.ReadAsync(token).ConfigureAwait(false);
                    var hash = Convert.ToHexString(SHA256.HashData(bytes));
                    if (seen.Contains(hash)) continue;
                    if (!blobsByHash.TryGetValue(hash, out var blob))
                    {
                        if (!ProjectImageInspector.TryInspect(bytes, out var mime, out var extension, out var width, out var height) ||
                            !new Services.WpfImageDecodeValidator().CanDecode(bytes))
                            throw new IOException("图片格式无法读取。");
                        blob = new MediaBlob
                        {
                            Sha256 = hash, PendingBytes = bytes, ByteLength = bytes.Length,
                            FileExtension = extension, MimeType = mime, Width = width, Height = height
                        };
                        blob.StoredPath = $"media/originals/{blob.Id:D}{extension}";
                        blobsByHash.Add(hash, blob);
                        result.MediaBlobs.Add(blob);
                    }
                    seen.Add(hash);
                    result.MediaAttachments.Add(new MediaAttachment
                    {
                        OwnerId = point.Id, OwnerType = MediaOwnerType.Waypoint, MediaBlobId = blob.Id,
                        OriginalFileName = photo.Name, DisplayOrder = index++,
                        SourceKind = photo.Url is null ? MediaSourceKind.KmzEmbedded : MediaSourceKind.ExternalUrl,
                        SourceReference = photo.Url
                    });
                }
                catch (Exception error) when (errors is not null && error is (IOException or UnauthorizedAccessException))
                { errors.Add($"{point.Name} / {photo.Name}：{error.Message}"); }
            }
        }
    }

    internal static async Task WriteKmzAsync(TrackImportResult result, string path, CancellationToken token,
        IReadOnlyDictionary<string, string>? downloads = null)
    {
        await AttachToImportAsync(result, token, downloads: downloads);
        var project = new HikingProject { Name = Path.GetFileNameWithoutExtension(result.SourceFile) ?? "轨迹" };
        var selection = new MergedExportSelection { PreferStandardLineStrings = true };
        foreach (var track in result.Tracks)
        { project.Tracks.Add(track); selection.TrackIds.Add(track.Id); }
        foreach (var point in result.Waypoints)
        { project.Waypoints.Add(point); selection.MarkerIds.Add(point.Id); }
        if (result.MediaAttachments.Count == 0) throw new IOException("没有可嵌入的标注图片。");
        foreach (var blob in result.MediaBlobs) project.MediaBlobs.Add(blob);
        foreach (var attachment in result.MediaAttachments) project.MediaAttachments.Add(attachment);
        foreach (var reference in result.ExternalMediaReferences) project.ExternalMediaReferences.Add(reference);
        await new ProjectMergedExportService().ExportAsync(project, selection, TrackFileFormat.Kmz,
            path, overwrite: false, cancellationToken: token, preserveTrackTimestamps: true);
    }

    internal static async Task ReplaceWithKmzAsync(TrackImportResult result, long size, DateTime modified,
        CancellationToken token, IReadOnlyDictionary<string, string>? downloads = null)
    {
        var source = result.SourceFile ?? throw new IOException("缺少原轨迹路径。");
        LocalTrackOperations.RequireRealPath(source);
        var folder = Path.GetDirectoryName(source)!;
        var target = Path.ChangeExtension(source, ".kmz");
        var sameFile = LocalTrackIndex.Paths.Equals(source, target);
        if (!sameFile && File.Exists(target)) throw new IOException("同名 KMZ 已存在，原文件已保留。");
        var staged = Path.Combine(folder, $".{Guid.NewGuid():N}.kmz");
        try
        {
            await WriteKmzAsync(result, staged, token, downloads);
            var verified = await new KmzTrackImporter(imageValidator: new Services.WpfImageDecodeValidator()).ImportAsync(staged, cancellationToken: token);
            if (!verified.IsSuccess || verified.TrackPointCount != result.TrackPointCount ||
                verified.TrackPointsWithTimestamp != result.TrackPointsWithTimestamp ||
                verified.TrackPointsWithElevation != result.TrackPointsWithElevation ||
                verified.Waypoints.Count != result.Waypoints.Count ||
                verified.MediaAttachments.Count != result.MediaAttachments.Count)
                throw new IOException("KMZ 回读校验未通过，原文件已保留。");
            token.ThrowIfCancellationRequested();
            LocalTrackOperations.RequireRealPath(source);
            var current = new FileInfo(source);
            if (current.Length != size || current.LastWriteTimeUtc != modified)
                throw new IOException("下载期间原轨迹已修改，原文件已保留。");
            if (sameFile)
            {
                var backup = LocalTrackOperations.UniquePath(Path.Combine(folder, Path.GetFileName(source) + ".bak"));
                File.Replace(staged, source, backup);
                try { LocalTrackOperations.Recycle(backup); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
                { throw new IOException($"KMZ 已更新，原件备份保留在 {backup}。{error.Message}", error); }
            }
            else
            {
                File.Move(staged, target);
                try { LocalTrackOperations.Recycle(source); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
                { throw new IOException($"已生成 {target}，原文件仍保留。{error.Message}", error); }
            }
        }
        finally { File.Delete(staged); }
    }
}
