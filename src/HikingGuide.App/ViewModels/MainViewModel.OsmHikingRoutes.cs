using HikingGuide.Core.Models;
using HikingGuide.Application.Maps;

namespace HikingGuide.App.ViewModels;

public sealed partial class MainViewModel
{
    private PropertyRow[]? _osmRouteProperties;

    public IEnumerable<PropertyRow> DisplayedProperties => _osmRouteProperties is { } route ? route : SelectedProperties;
    public bool IsShowingOsmRouteProperties => _osmRouteProperties is not null;

    internal void SetOsmRouteProperties(PropertyRow[]? rows)
    {
        if (rows is null && _osmRouteProperties is null) return;
        _osmRouteProperties = rows;
        OnPropertyChanged(nameof(DisplayedProperties));
        OnPropertyChanged(nameof(IsShowingOsmRouteProperties));
    }

    internal async Task<bool> AddOsmHikingTracksAsync(Track[] tracks)
    {
        if (CurrentProject is not { } project)
        {
            _dialogs.ShowInformation("加入当前项目", "请先创建或打开项目。");
            return false;
        }
        if (IsBusy || tracks.Length == 0) return false;
        _history.Execute("加入 OSM 徒步路线", () => project.ExecuteAtomicUpdate(target =>
        {
            foreach (var track in tracks)
            {
                track.DisplayColor ??= TrackDisplayColor.NextUnique(target.Tracks);
                target.AddTrack(track, false);
            }
        }), () => project.ExecuteAtomicUpdate(target =>
        {
            foreach (var track in tracks) target.RemoveTrack(track.Id);
        }));
        RefreshProjectView();
        await Map.NotifyProjectDataChangedAsync();
        return true;
    }
}
