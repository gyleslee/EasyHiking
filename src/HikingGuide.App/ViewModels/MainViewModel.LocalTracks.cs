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
                var result = await Task.Run(() => import.ReadAsync([path], project, cancellationToken: token), token);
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
        public bool CanExecute(object? parameter) => parameter is Track;
        public async void Execute(object? parameter)
        {
            if (parameter is not Track track) return;
            var project = owner._projects.OpenProjects.Select(context => context.Project)
                .FirstOrDefault(item => item.Tracks.Contains(track));
            if (project is null) return;
            Track[] selected = owner._selectedProjectItems.Contains(track)
                ? project.Tracks.Where(owner._selectedProjectItems.Contains).ToArray() : [track];
            var sources = selected.Select(item =>
            {
                var owners = project.Waypoints.Where(point => point.AssociatedTrackId == item.Id).Select(point => point.Id)
                    .Concat(project.GuideNodes.Where(node => node.TrackId == item.Id).Select(node => node.Id)).ToHashSet();
                var source = new TrackImportResult { SourceFile = item.SourceFile };
                source.ExternalMediaReferences.AddRange(project.ExternalMediaReferences.Where(reference => owners.Contains(reference.OwnerId)));
                source.MediaAttachments.AddRange(project.MediaAttachments.Where(reference => owners.Contains(reference.OwnerId)));
                source.MediaBlobs.AddRange(project.MediaBlobs);
                return (item.Name ?? "轨迹", source);
            }).ToArray();
            var projectPath = owner._projects.OpenProjects.FirstOrDefault(context => ReferenceEquals(context.Project, project))?.FilePath;
            try { await LocalTrackOperations.PromptImageExportAsync(sources, _ => Path.GetDirectoryName(projectPath)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            { owner._dialogs.ShowError("下载标注图片失败", ex.Message); }
        }
    }
}
