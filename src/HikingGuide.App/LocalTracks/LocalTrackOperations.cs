using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Core.Services;
using HikingGuide.Infrastructure.Media;
using HikingGuide.Infrastructure.Projects;
using HikingGuide.Infrastructure.TrackFiles;
using Microsoft.Win32;

namespace HikingGuide.App.LocalTracks;

internal enum TrackConflict { Skip, Rename, Replace }

internal static class LocalTrackOperations
{
    private static string? _lastImageDirectory;

    internal static void RequireRealPath(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("路径包含目录联接或符号链接。");
    }

    internal static void Recycle(string path)
    {
        RequireRealPath(path);
        var root = Path.GetPathRoot(path)!;
        if (LocalTrackIndex.Paths.Equals(path, root) || new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new IOException("此位置无法确认支持 Windows 回收站。");
        foreach (var folder in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.System })
        {
            var protectedPath = Environment.GetFolderPath(folder);
            if (protectedPath.Length != 0 && (LocalTrackIndex.Contains(protectedPath, path) ||
                LocalTrackIndex.Contains(path, protectedPath))) throw new IOException("该路径包含受保护的系统目录。");
        }
        MountedMapRemoval.MoveToRecycleBin(path);
    }

    internal static async Task<bool> TransferAsync(string source, string folder, bool copy, TrackConflict conflict, CancellationToken token)
    {
        RequireRealPath(source);
        RequireRealPath(folder);
        var target = Path.Combine(folder, Path.GetFileName(source));
        if (LocalTrackIndex.Paths.Equals(source, target)) return false;
        if (File.Exists(target))
        {
            if (conflict == TrackConflict.Skip) return false;
            RequireRealPath(target);
            if (conflict == TrackConflict.Rename) target = UniquePath(target);
        }
        var temp = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            long length;
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true))
            {
                length = input.Length;
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    await input.CopyToAsync(output, token).ConfigureAwait(false);
                    await output.FlushAsync(token).ConfigureAwait(false);
                    if (output.Length != length) throw new IOException("复制结果长度不一致。");
                }
                File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(source));
            }
            token.ThrowIfCancellationRequested();
            if (File.Exists(target) && conflict == TrackConflict.Replace)
            {
                RequireRealPath(target);
                // Keep the previous contents in an independently named backup.
                File.Replace(temp, target, UniquePath(target + ".bak"), ignoreMetadataErrors: true);
            }
            else File.Move(temp, target);
            if (!copy)
            {
                // Once the destination commits, retain it if removing the source fails.
                try { File.Delete(source); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw new IOException($"已复制到 {target}，源文件未移除。{ex.Message}", ex); }
            }
            return true;
        }
        finally { File.Delete(temp); }
    }

    internal static string UniquePath(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        var next = path;
        for (var i = 2; File.Exists(next) || Directory.Exists(next); i++)
            next = Path.Combine(directory, $"{stem} ({i}){extension}");
        return next;
    }

    internal static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var result = new string(name.Select(c => invalid.Contains(c) ? '_' : c).Take(85).ToArray()).Trim(' ', '.');
        return result.Length == 0 ? "轨迹" : result;
    }

    internal static async Task<string> HashAsync(string path, CancellationToken token)
    {
        RequireRealPath(path);
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
    }

    internal static double Similarity(TrackIndexStats a, TrackIndexStats b)
    {
        if (a.Shape.Length < 2 || b.Shape.Length < 2 || a.Distance is not > 0 || b.Distance is not > 0 ||
            Math.Min(a.Distance.Value, b.Distance.Value) / Math.Max(a.Distance.Value, b.Distance.Value) < 0.9)
            return 0;
        static double Coverage(TrackIndexStats left, TrackIndexStats right)
        {
            var distance = GeoDistanceCalculator.Instance;
            const double tolerance = 75;
            var south = right.Shape.Min(point => point.Latitude) - 0.001;
            var north = right.Shape.Max(point => point.Latitude) + 0.001;
            return left.Shape.Count(point => point.Latitude >= south && point.Latitude <= north &&
                right.Shape.Any(other => distance.CalculateDistance(point, other) <= tolerance)) / (double)left.Shape.Length;
        }
        return Math.Min(Coverage(a, b), Coverage(b, a));
    }

    internal static async Task PromptImageExportAsync(IEnumerable<(string Name, TrackImportResult Result)> sources,
        Func<(string Name, TrackImportResult Result), string?>? defaultDirectory = null,
        string? automationDirectory = null, Func<Window, Task>? capture = null,
        CancellationToken token = default, bool automationReplace = false, Action<string>? onReplaced = null)
    {
        var owner = System.Windows.Application.Current.MainWindow;
        var list = sources.ToArray();
        if (list.Length == 0) return;
        var replace = automationDirectory is not null && automationReplace;
        if (automationDirectory is null)
        {
            var choice = MessageBox.Show(owner,
                "是否将选中的轨迹替换为内嵌标注图片的 KMZ？\n是：在原位置生成 KMZ，校验后将原文件移到回收站。\n否：将图片保存到选定的文件夹，并与原轨迹关联。",
                "下载标注图片", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
            if (choice == MessageBoxResult.Cancel) return;
            replace = choice == MessageBoxResult.Yes;
        }
        var preference = Path.Combine(new ApplicationDataPaths().RootDirectory, "LocalTrackLibrary", "image-directory.txt");
        try { if (_lastImageDirectory is null && File.Exists(preference)) _lastImageDirectory = File.ReadAllText(preference); }
        catch (IOException) { }
        var suggestedDirectory = _lastImageDirectory ?? defaultDirectory?.Invoke(list[0]);
        var picker = new OpenFolderDialog { Title = "选择标注图片保存目录" };
        if (suggestedDirectory is not null && Directory.Exists(suggestedDirectory)) picker.InitialDirectory = suggestedDirectory;
        if (!replace && automationDirectory is null && picker.ShowDialog(owner) != true) return;
        var outputRoot = automationDirectory ?? picker.FolderName;
        if (!replace)
        {
            _lastImageDirectory = outputRoot;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(preference)!);
                File.WriteAllText(preference, outputRoot);
            }
            catch (IOException) { }
        }
        var includeLocal = !replace && list.Any(item => item.Result.LocalImageReferences.Count > 0) && (automationDirectory is not null ||
            MessageBox.Show(owner, "同时复制轨迹所在目录下引用的本地图片？", "本地图片", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var status = new TextBlock { Width = 420, TextWrapping = TextWrapping.Wrap, Text = "正在处理标注图片…", Margin = new Thickness(12) };
        var stop = new Button { Content = "取消", Margin = new Thickness(12), HorizontalAlignment = HorizontalAlignment.Right };
        var content = new StackPanel();
        var bar = new ProgressBar { Height = 7, Margin = new Thickness(12,0,12,0) };
        content.Children.Add(status); content.Children.Add(bar); content.Children.Add(stop);
        int trackNumber = 0;
        void Report(string name, int count, int total)
        {
            status.Text = $"轨迹 {trackNumber}/{list.Length}  {name}\n图片处理进度  {count}/{total} 张";
            bar.Maximum = Math.Max(1,total);
            bar.Value = count;
        }
        var window = new Window { Owner = owner, Title = "下载标注图片", Content = content, SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = 300, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        stop.Click += (_, _) => cancel.Cancel();
        var closed = false;
        window.Closed += (_, _) => { closed = true; cancel.Cancel(); };
        window.Show();
        var successes = 0;
        var skipped = 0;
        var replaced = 0;
        var failures = new List<string>();
        try
        {
            if (capture is not null) await capture(window);
            var downloader = ((App)System.Windows.Application.Current).FavoriteImageDownloader;
            var media = new ProjectMediaContentService();
            foreach (var (name, result) in list)
            {
                trackNumber++;
                cancel.Token.ThrowIfCancellationRequested();
                if (replace)
                {
                    try
                    {
                        var source = new FileInfo(result.SourceFile ?? throw new IOException("缺少原轨迹路径。"));
                        var length = source.Length;
                        var modified = source.LastWriteTimeUtc;
                        var downloaded = new Dictionary<string, string>(StringComparer.Ordinal);
                        var embedded = result.MediaAttachments.Select(item => (item.OwnerId, item.SourceReference)).ToHashSet();
                        var urls = result.ExternalMediaReferences
                            .Where(item => !embedded.Contains((item.OwnerId, item.Url))).Select(item => item.Url).Distinct().ToArray();
                        Report(name,0,urls.Length);
                        foreach (var url in urls)
                        {
                            cancel.Token.ThrowIfCancellationRequested();
                            Report(name,downloaded.Count,urls.Length);
                            downloaded[url] = LocalTrackPhotos.ResolveDownload(url) ??
                                (await downloader.DownloadAsync(url, cancellationToken: cancel.Token)).CachePath;
                        }
                        Report(name,downloaded.Count,urls.Length);
                        status.Text += "  正在写入 KMZ…";
                        await LocalTrackPhotos.ReplaceWithKmzAsync(result, length, modified, cancel.Token, downloaded);
                        replaced++;
                        onReplaced?.Invoke(source.FullName);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    { failures.Add($"{name}：{error.Message}"); }
                    continue;
                }
                var folder = Path.Combine(outputRoot, SafeName(name) + "_标注图片");
                var saved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var items = result.ExternalMediaReferences.Select(item => (item.Url, Blob: (Core.Models.MediaBlob?)null, Local: false))
                    .DistinctBy(item => item.Url)
                    .Concat(result.MediaAttachments.Select(item => ("", Blob: result.MediaBlobs.FirstOrDefault(blob => blob.Id == item.MediaBlobId), Local: false)))
                    .Concat(includeLocal ? result.LocalImageReferences.Select(item => (item.RelativePath, Blob: (Core.Models.MediaBlob?)null, Local: true)) : [])
                    .Take(1000).ToArray();
                var number = 0;
                var processed = 0;
                Report(name,0,items.Length);
                foreach (var (url, blob, local) in items)
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    
                    try
                    {
                        byte[] bytes;
                        string extension, hash;
                        if (blob is not null && blob.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        {
                            bytes = await media.ReadOriginalAsync(blob, cancel.Token);
                            extension = blob.FileExtension;
                            hash = blob.Sha256;
                        }
                        else if (local)
                        {
                            var sourceFolder = Path.GetDirectoryName(result.SourceFile) ??
                                throw new IOException("轨迹缺少可读取的原始目录。");
                            if (Path.IsPathRooted(url)) throw new IOException("本地图片引用不是相对路径。");
                            var source = Path.GetFullPath(Path.Combine(sourceFolder, url));
                            if (!LocalTrackIndex.Contains(sourceFolder, source))
                                throw new IOException("本地图片引用超出轨迹所在目录。");
                            RequireRealPath(source);
                            if (new FileInfo(source).Length > 25L * 1024 * 1024) throw new IOException("图片超过 25 MB。");
                            bytes = await File.ReadAllBytesAsync(source, cancel.Token);
                            if (!ProjectImageInspector.TryInspect(bytes, out _, out extension, out _, out _) ||
                                !new Services.WpfImageDecodeValidator().CanDecode(bytes))
                                throw new IOException("本地文件不是有效图片。");
                            hash = Convert.ToHexString(SHA256.HashData(bytes));
                        }
                        else
                        {
                            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                            { skipped++; continue; }
                            if (LocalTrackPhotos.ResolveDownload(url) is not null) { skipped++; continue; }
                            var response = await downloader.DownloadAsync(url, cancellationToken: cancel.Token);
                            bytes = await File.ReadAllBytesAsync(response.CachePath, cancel.Token);
                            extension = response.Extension;
                            hash = response.Sha256;
                        }
                        if (saved.TryGetValue(hash, out var existing))
                        {
                            if (blob is null && !local) await LocalTrackPhotos.BindDownloadAsync(url, existing, cancel.Token);
                            skipped++;
                            continue;
                        }
                        extension = extension.TrimStart('.').ToLowerInvariant() switch
                        {
                            "png" => ".png", "webp" => ".webp", "gif" => ".gif", "bmp" => ".bmp", "tiff" => ".tiff", _ => ".jpg"
                        };
                        RequireRealPath(outputRoot);
                        Directory.CreateDirectory(folder);
                        RequireRealPath(folder);
                        var path = UniquePath(Path.Combine(folder, $"{++number:000}{extension}"));
                        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            await File.WriteAllBytesAsync(temp, bytes, cancel.Token);
                            File.Move(temp, path);
                        }
                        finally { File.Delete(temp); }
                        saved.Add(hash, path);
                        if (blob is null && !local) await LocalTrackPhotos.BindDownloadAsync(url, path, cancel.Token);
                        successes++;
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    { failures.Add($"{name} 图片 {processed + 1}：{error.Message}"); }
                    finally { if (!cancel.IsCancellationRequested) Report(name,++processed,items.Length); }
                }
            }
        }
        catch (OperationCanceledException) { }
        finally { if (!closed) window.Close(); }
        if (automationDirectory is null)
            MessageBox.Show(owner, (replace
                ? $"已替换 {replaced} 个轨迹文件，未完成 {list.Length - replaced} 个。"
                : $"已保存 {successes} 张，跳过 {skipped} 张，失败 {failures.Count} 张。") +
                (failures.Count == 0 ? "" : "\n" + string.Join("\n", failures.Take(30))), "标注图片结果");
        else if (failures.Count > 0) throw new IOException(string.Join("\n", failures));
    }
}
