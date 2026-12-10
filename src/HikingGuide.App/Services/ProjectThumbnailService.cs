using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HikingGuide.Core.Models;
using HikingGuide.Application.Media;
using HikingGuide.Infrastructure.Media;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App.Services;

public sealed class ThumbnailProfile
{
    public int MaximumSidePixels { get; init; } = 320;
}

/// <summary>只在用户请求时解码一张图，缓存中仅保存派生 PNG，原图字节保持不变。</summary>
public sealed class ProjectThumbnailService(ApplicationDataPaths paths, ThumbnailProfile? profile = null)
{
    private readonly ThumbnailProfile _profile = profile ?? new ThumbnailProfile();
    private readonly ProjectMediaContentService _content = new();

    public Task<byte[]> GetInternalThumbnailAsync(HikingProject project, MediaBlob blob,
        CancellationToken cancellationToken = default) =>
        ReadOrCreateAsync(project.Id.ToString("D"), blob.Id.ToString("D"),
            token => _content.ReadOriginalAsync(blob, token), cancellationToken);

    internal Task<byte[]> GetDownloadedThumbnailAsync(ExternalMediaDownloadResult download,
        CancellationToken token) =>
        ReadOrCreateAsync("downloads", download.Sha256,
            ct => File.ReadAllBytesAsync(download.CachePath, ct), token);

    private async Task<byte[]> ReadOrCreateAsync(string cacheGroup, string cacheKey,
        Func<CancellationToken, Task<byte[]>> load, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(paths.RootDirectory, "MediaCache", cacheGroup);
        var path = Path.Combine(directory, cacheKey + ".png");
        if (File.Exists(path)) return await File.ReadAllBytesAsync(path, cancellationToken);
        var bytes = await Task.Run(async () => Generate(await load(cancellationToken)), cancellationToken);
        Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
            try { File.Move(temp, path); }
            catch (IOException) when (File.Exists(path)) { }
            return bytes;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public Task<byte[]> GetExternalThumbnailAsync(string cachePath, CancellationToken cancellationToken = default) =>
        Task.Run(async () => Generate(await File.ReadAllBytesAsync(cachePath, cancellationToken)), cancellationToken);

    internal Task<byte[]> GetThumbnailAsync(byte[] bytes, CancellationToken token) =>
        Task.Run(() => Generate(bytes), token);

    private byte[] Generate(byte[] original)
    {
        using var input = new MemoryStream(original, writable: false);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource image = ImageOrientationSupport.Apply(decoder.Frames[0]);
        var ratio = Math.Min(1d, (double)_profile.MaximumSidePixels / Math.Max(image.PixelWidth, image.PixelHeight));
        if (ratio < 1) image = new TransformedBitmap(image, new ScaleTransform(ratio, ratio));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

}
