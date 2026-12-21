using System.Windows;
using System.Windows.Input;
using HikingGuide.Application.TrackEditing;
using HikingGuide.Core.Models;

namespace HikingGuide.App.ViewModels;

public sealed partial class MainViewModel
{
    private void ConfirmCopyTrack(Track? track)
    {
        if (track is null || !_copyTrackCommand.CanExecute(track)) return;
        var result = MessageBox.Show(System.Windows.Application.Current.MainWindow, $"复制“{track.Name}”时是否同时复制标注点及关联图片？\n选择“否”仅复制轨迹。",
            "复制轨迹", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (result is MessageBoxResult.Yes or MessageBoxResult.No)
            CopyProjectTrack(track, result == MessageBoxResult.Yes);
    }

    internal void CopyProjectTrack(Track track, bool markers)
    {
        if (IsBusy || CurrentProject is not {} project || !project.Tracks.Contains(track) || GuideEditsCommit?.Invoke() == false) return;
        var edit = TrackEditService.PrepareCopy(project, track, markers);
        _history.Execute("复制轨迹", edit.Apply, edit.Undo);
        RefreshProjectView();
        var node = VisibleSelectableNodes().FirstOrDefault(n => ReferenceEquals(n.Model, edit.Copy));
        if (node != null)
        {
            node.IsSelected = true;
            UpdateProjectItemSelection(node, ModifierKeys.None, focusOnMap: false);
        }
        StatusText = $"已复制轨迹：{edit.Copy.Name}";
    }

    internal bool SelectDraggedRange(object start, NavigationNode end)
    {
        if (CurrentProject is not {} project || !(start is Track ? end.IsTrack : end.IsMarker)) return false;
        var rows = VisibleSelectableNodes().SkipWhile(n => !ReferenceEquals(n.Model, project)).Skip(1)
            .TakeWhile(n => !n.IsProject).Where(n => (start is Track ? n.IsTrack : n.IsMarker) && !string.IsNullOrEmpty(n.SelectionKey)).ToArray();
        int a = Array.FindIndex(rows, n => ReferenceEquals(n.Model, start));
        int b = Array.FindIndex(rows, n => ReferenceEquals(n.Model, end.Model));
        if (a < 0 || b < 0) return false;
        _selectedNavigationKeys.Clear();
        _primaryCandidateKeys.Clear();
        _cancelledPrimaryKey = null;
        _selectionAnchorKey = rows[a].SelectionKey;
        for (int i = Math.Min(a,b); i <= Math.Max(a,b); i++)
            _selectedNavigationKeys.Add(rows[i].SelectionKey);
        SyncNavigationSelection();
        _primaryCandidateKeys.Add(end.SelectionKey);
        SelectNavigationNode(end, false, true);
        return true;
    }
}
