using System.Windows;
using System.Windows.Controls;
using HikingGuide.Core.Models;

namespace HikingGuide.App;

public partial class MainWindow
{
    private void OnProjectAreaModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OsmHikingRoutes is null || !ReferenceEquals(e.Source, ProjectPanel)) return;
        if (ProjectPanel.SelectedIndex == 1) OsmHikingRoutes.RefreshLibrary();
        else OsmHikingRoutes.SuspendPreview();
    }

    internal async Task ShowOsmTrackSearchAsync(Track track)
    {
        await ShowPlaceSearchAsync();
        await PlaceSearch.OpenExternalTrackAsync(track);
    }

    internal async Task RevealLocalTracksAsync()
    {
        if (_localTracksTab.Visibility != Visibility.Visible)
            await SetPanelVisibilityAsync("LocalTracks", true);
        BottomTabs.SelectedItem = _localTracksTab;
    }

    internal async Task ShowObjectPropertiesAsync(CancellationToken token)
    {
        if (PropertiesPanel.Visibility != Visibility.Visible)
            await SetPanelVisibilityAsync("Properties", true);
        if (!token.IsCancellationRequested) PropertiesPanel.SelectedItem = ObjectPropertiesTab;
    }

    internal void ShowProjectTree() => ProjectPanel.SelectedIndex = 0;
}
