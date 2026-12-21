using HikingGuide.Application.TrackEditing;
using HikingGuide.Core.Models;
using Xunit;

namespace HikingGuide.Application.Tests;

public class TrackCopyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CopyIsIndependentAndReversible(bool markers)
    {
        var project = new HikingProject();
        var source = new Track { Name = "山路", DisplayColor = "#AA0011", Segments = [new() { Points = [new() { Latitude = 23 }, new() { Latitude = 24 }] }] };
        project.AddTrack(source, false);
        var marker = new Waypoint { Name = "路口", AssociatedTrackId = source.Id };
        project.Waypoints.Add(marker);
        project.MediaAttachments.Add(new() { OwnerId = marker.Id, OwnerType = MediaOwnerType.Waypoint });
        var edit = TrackEditService.PrepareCopy(project, source, markers);
        edit.Apply();
        Assert.True(Maps.TrackDisplayColor.IsValid(edit.Copy.DisplayColor));
        Assert.NotEqual(source.DisplayColor, edit.Copy.DisplayColor);
        Assert.Equal("#AA0011", source.DisplayColor);
        Assert.NotEqual(source.Id,edit.Copy.Id);
        Assert.NotEqual(source.Segments[0].Id,edit.Copy.Segments[0].Id);
        var point = edit.Copy.Segments[0].Points[0];
        Assert.NotEqual(source.Segments[0].Points[0].Id,point.Id);
        point.Latitude = 25;
        Assert.Equal(23,source.Segments[0].Points[0].Latitude);
        Assert.Equal(markers ? 2 : 1, project.Waypoints.Count);
        Assert.Equal(markers ? 2 : 1, project.MediaAttachments.Count);
        if (markers)
        {
            var cloned = project.Waypoints.Last();
            Assert.NotEqual(marker.Id,cloned.Id);
            Assert.Equal(edit.Copy.Id,cloned.AssociatedTrackId);
            Assert.Equal(cloned.Id,project.MediaAttachments.Last().OwnerId);
        }
        Assert.Equal("山路 - 副本 2",TrackEditService.PrepareCopy(project,source,false).Copy.Name);
        edit.Undo();
        Assert.Single(project.Tracks);
        Assert.Single(project.Waypoints);
        Assert.Single(project.MediaAttachments);
        edit.Apply();
        Assert.Same(edit.Copy,project.Tracks.Last());
    }
}
