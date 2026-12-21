using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HikingGuide.App.ViewModels;
using HikingGuide.Core.Models;

namespace HikingGuide.App;

public partial class MainWindow
{
    private object? _dragStart, _dragEnd;
    private double _dragY;

    private void OnProjectTrackMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || DataContext is not MainViewModel vm) return;
        var target = (menu.PlacementTarget as FrameworkElement)?.DataContext as NavigationNode;
        // Only separate groups that contain visible commands.
        Separator? pending = null;
        bool hasItem = false;
        foreach (var entry in menu.Items)
        {
            if (entry is Separator separator)
            {
                separator.Visibility = Visibility.Collapsed;
                pending = separator;
            }
            else if (entry is MenuItem { Visibility: Visibility.Visible })
            {
                if (hasItem && pending != null) pending.Visibility=Visibility.Visible;
                pending=null;
                hasItem=true;
            }
        }
        foreach (var item in menu.Items.OfType<MenuItem>().Where(m => m.Tag is "TrackPointEdit"))
            item.IsEnabled = target?.Model is Track track && vm.IsEditingTrack(track);
    }

    private void EndProjectDrag()
    {
        if (_dragStart == null) return;
        _dragStart = _dragEnd = null;
        if (ProjectTree.IsMouseCaptured) ProjectTree.ReleaseMouseCapture();
    }

    private void OnProjectCaptureLost(object sender, MouseEventArgs e)
    {
        if (e.OriginalSource == ProjectTree) _dragStart = _dragEnd = null;
    }

    private void OnProjectDrag(object sender, MouseEventArgs e)
    {
        if (_dragStart == null || DataContext is not MainViewModel vm) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndProjectDrag(); return; }
        var p = e.GetPosition(ProjectTree);
        if (!ProjectTree.IsMouseCaptured)
        {
            if (Math.Abs(p.Y - _dragY) < SystemParameters.MinimumVerticalDragDistance || !ProjectTree.CaptureMouse()) return;
            ++_navigationSelectionVersion;
        }
        e.Handled = true;
        var bottom = ProjectTree.ActualHeight - (_projectTreeHorizontalBar?.IsVisible == true ? _projectTreeHorizontalBar.ActualHeight : 0);
        if (p.Y < 10) _projectTreeScroll?.LineUp();
        if (p.Y > bottom - 10) _projectTreeScroll?.LineDown();
        p.Y = Math.Clamp(p.Y, 3, Math.Max(3, bottom - 3));
        foreach (var x in new[] { p.X, 96, 60 })
        {
            var hit = ProjectTree.InputHitTest(new Point(x, p.Y)) as DependencyObject;
            if (FindAncestor<TreeViewItem>(hit)?.DataContext is not NavigationNode node) continue;
            if (!ReferenceEquals(node.Model, _dragEnd) && vm.SelectDraggedRange(_dragStart, node))
                _dragEnd = node.Model;
            break;
        }
    }
}
