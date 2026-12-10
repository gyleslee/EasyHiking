using System.IO;
using System.Windows;
using System.Windows.Input;
using HikingGuide.App.LocalTracks;
using HikingGuide.Application.Guides;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Core.Models;

namespace HikingGuide.App.ViewModels;

public sealed partial class MainViewModel
{
    internal ITrackFileService LocalTrackFiles => _trackFiles;

    internal sealed record LocalTrackProjectTarget(Guid Id, string Label, bool Current);

    internal LocalTrackProjectTarget[] LocalTrackProjectTargets() => _projects.OpenProjects.Select(item =>
    {
        var current = ReferenceEquals(item.Project, CurrentProject);
        var location = string.IsNullOrEmpty(item.FilePath) ? "尚未保存" : item.FilePath;
        return new LocalTrackProjectTarget(item.ContextId,
            $"{item.Project.Name} · {location}{(current ? "（当前）" : "")}", current);
    }).ToArray();

    internal async Task<string> ImportLibraryTracksAsync(string[] paths, Guid? projectId, CancellationToken token)
    {
        var project = projectId is { } id
            ? _projects.OpenProjects.FirstOrDefault(item => item.ContextId == id)?.Project : CurrentProject;
        if (project is null) return projectId.HasValue
            ? "所选项目已关闭，请重新选择已打开的项目。" : "请先打开或新建项目。";
        var import = new ProjectImportBatch(_trackFiles);
        var service = new ProjectImportService();
        var successes = 0;
        var canRefreshInPlace = true;
        var errors = new List<string>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (project.Tracks.Any(track => LocalTrackIndex.Paths.Equals(track.SourceFile, path)))
                {
                    var choice = MessageBox.Show(System.Windows.Application.Current.MainWindow,
                        $"项目里已有来自同一文件的轨迹。继续导入独立副本？\n{Path.GetFileName(path)}",
                        "重复导入", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
                    if (choice == MessageBoxResult.Cancel) break;
                    if (choice == MessageBoxResult.No) { errors.Add($"{Path.GetFileName(path)}：已跳过重复导入。"); continue; }
                }
                var result = await Task.Run(() => import.ReadAsync([path], project, cancellationToken: token,
                    prepareFile: (file, ct) => LocalTrackPhotos.AttachToImportAsync(file, ct, errors)), token);
                if (!result.IsSuccess)
                {
                    errors.AddRange(result.Errors.Select(error => error.Message));
                    continue;
                }
                var session = ProjectImportSession.Create(result, path, project);
                var plan = await Task.Run(() => service.Prepare(session, project), token);
                if (plan.Tracks.Count + plan.Waypoints.Count + plan.GuideNodes.Count == 0)
                {
                    errors.Add($"{Path.GetFileName(path)}：没有可导入内容。");
                    continue;
                }
                if (plan.GuideNodes.Any(node => node.DistanceToTrack > project.Settings.GuideSnap.AutoSnapWarningDistanceMeters) &&
                    MessageBox.Show(System.Windows.Application.Current.MainWindow, "有攻略节点距轨迹较远，仍要导入这个文件吗？",
                        "确认导入", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    errors.Add($"{Path.GetFileName(path)}：已跳过。");
                    continue;
                }
                if (!_projects.OpenProjects.Any(item => ReferenceEquals(item.Project, project)))
                    throw new InvalidOperationException("目标项目已关闭。");
                canRefreshInPlace &= plan.GuideNodes.Count == 0 && plan.GuideTrackId == project.MainGuideTrackId;
                service.Apply(plan, project, true);
                successes++;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
            { errors.Add($"{Path.GetFileName(path)}：{ex.Message}"); }
        }
        if (successes > 0)
        {
            RefreshAfterTrackImport(project, canRefreshInPlace);
        }
        return $"已导入 {successes} 个文件，未导入 {paths.Length - successes} 个。" +
            (errors.Count == 0 ? "" : "\n" + string.Join("\n", errors));
    }

    private void RefreshAfterTrackImport(HikingProject project, bool geometryOnlyAppended)
    {
        // Wait for a pause in consecutive imports before writing another whole-project recovery archive.
        QueueGuideAutoSave(project, TimeSpan.FromSeconds(8));
        if (!ReferenceEquals(project, CurrentProject))
        {
            RefreshProjectView(refreshMap: false);
            return;
        }
        var refreshInPlace = geometryOnlyAppended && !IsTrackEditActive && Map.IsReady && _mapRefreshTask.IsCompleted;
        RefreshProjectView(refreshMap: !refreshInPlace);
        if (refreshInPlace) _mapRefreshTask = Map.RefreshVisibilityAsync();
    }

    public ICommand DownloadTrackLibraryImagesCommand => new TrackLibraryImageCommand(this);

    private sealed class TrackLibraryImageCommand(MainViewModel owner) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => parameter is Track && !owner.IsBusy;
        public async void Execute(object? parameter)
        {
            if (parameter is not Track track || !CanExecute(track) ||
                owner._projects.OpenProjects.FirstOrDefault(item => item.Project.Tracks.Contains(track))?.Project
                    is not { } project) return;
            Track[] selected = owner._selectedProjectItems.Contains(track)
                ? project.Tracks.Where(owner._selectedProjectItems.Contains).ToArray() : [track];
            await owner.RunTrackOperationAsync("正在下载标注图片…", async (progress, token) =>
            {
                owner.StatusText = await owner.DownloadProjectTrackPhotosAsync(project, selected, token, progress);
                MessageBox.Show(System.Windows.Application.Current.MainWindow, owner.StatusText, "下载标注图片");
            });
        }
    }

    internal async Task<string> DownloadProjectTrackPhotosAsync(HikingProject project, IReadOnlyList<Track> tracks,
        CancellationToken token, IProgress<TrackOperationProgress>? progress = null)
    {
        var ids = tracks.Select(track => track.Id).ToHashSet();
        var owners = project.Waypoints.Where(point => point.AssociatedTrackId is Guid id && ids.Contains(id))
            .Select(point => point.Id).Concat(project.GuideNodes.Where(node =>
                node.TrackId is Guid trackId && ids.Contains(trackId) ||
                node.SourceTrackId is Guid sourceId && ids.Contains(sourceId))
                .Select(node => node.Id)).ToHashSet();
        var already = project.MediaAttachments.Where(item => item.SourceKind == MediaSourceKind.ExternalUrl)
            .Select(item => (item.OwnerId, item.SourceReference)).ToHashSet();
        var references = project.ExternalMediaReferences.Where(item => owners.Contains(item.OwnerId))
            .DistinctBy(item => (item.OwnerId, item.Url)).ToArray();
        var pending = references.Where(item => !already.Contains((item.OwnerId, item.Url))).ToArray();
        var done = 0;
        var errors = new List<string>();
        try
        {
            foreach (var reference in pending)
            {
                token.ThrowIfCancellationRequested();
                if (!_projects.OpenProjects.Any(item => ReferenceEquals(item.Project, project))) break;
                progress?.Report(new($"正在处理标注图片 {done + errors.Count + 1}/{pending.Length}…"));
                try
                {
                    var result = await (MarkerDownloaderForAutomation ?? _externalMediaDownloader)
                        .DownloadAsync(reference.Url, cancellationToken: token);
                    token.ThrowIfCancellationRequested();
                    await SaveExternalToProjectAsync(project, reference, result, token, allowInactive: true);
                    done++;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    errors.Add($"{reference.DisplayName ?? "标注图片"}：{error.Message}");
                }
            }
        }
        finally
        {
            if (done > 0)
            {
                QueueGuideAutoSave(project);
                RefreshProjectView(refreshMap: false);
                if (ReferenceEquals(CurrentProject, project)) await Map.RefreshVisibilityAsync();
            }
        }
        return $"已存入项目 {done} 张，已有 {references.Length - pending.Length} 张，失败 {errors.Count} 张。" +
            (errors.Count == 0 ? "" : "\n" + string.Join("\n", errors.Take(15)));
    }
}
