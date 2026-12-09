using System.Windows;
using System.Windows.Controls;
using HikingGuide.App.ViewModels;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;

namespace HikingGuide.App;

public partial class MainWindow
{
    private async void OnSearchTrack(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: Track track })
            await ShowTrackSearchAsync(track);
    }

    internal async Task ShowTrackSearchAsync(Track track)
    {
        if (DataContext is not MainViewModel main || main.MapContextProject?.Tracks.Contains(track) != true) return;
        await ShowPlaceSearchAsync();
        await PlaceSearch.OpenTrackAsync(track);
    }

    internal async Task ShowNearbySearchAsync(GeoCoordinate center)
    {
        await ShowPlaceSearchAsync();
        await PlaceSearch.OpenNearbyAsync(center);
    }

    private async Task ShowPlaceSearchAsync()
    {
        if (PropertiesPanel.Visibility != Visibility.Visible)
            await SetPanelVisibilityAsync("Properties", true);
        PropertiesPanel.SelectedItem = PlaceSearchTab;
    }
}
