using System.Text.Json;
using HikingGuide.Core.Models;
using HikingGuide.Core.Services;

namespace HikingGuide.Application.TrackEditing;

public sealed partial class TrackEditService
{
    public static (Track Copy, Action Apply, Action Undo) PrepareCopy(HikingProject project, Track source, bool markers,
        Func<Track,IReadOnlyList<Waypoint>,Track[]>? partition = null)
    {
        if (!project.Tracks.Contains(source)) throw new ArgumentException("轨迹不属于当前项目。");
        var stem = (string.IsNullOrWhiteSpace(source.Name) ? "未命名轨迹" : source.Name) + " - 副本";
        var name = stem;
        var names = project.Tracks.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; names.Contains(name); i++) name = $"{stem} {i}";
        var copy = new Track { Name = name, DisplayColor = Maps.TrackDisplayColor.NextUnique(project.Tracks), Description = source.Description,
            SourceFormat = source.SourceFormat, SourceFile = source.SourceFile, Metadata = new(source.Metadata) };
        var ids = new Dictionary<Guid, Guid>();
        Guid NewId(Guid original)
        {
            if (!ids.TryGetValue(original, out var id)) ids[original] = id = Guid.NewGuid();
            return id;
        }
        foreach (var part in source.Segments)
        {
            var segment = CopySegment(part);
            segment.Id = NewId(part.Id);
            if (part.SplitSectionId is Guid section) segment.SplitSectionId = NewId(section);
            if (part.RouteProvenance is { } provenance) segment.RouteProvenance = Clone(provenance);
            for (int i = 0; i < segment.Points.Count; i++)
            {
                var point = CopyPoint(part.Points[i]);
                point.Id = Guid.NewGuid();
                segment.Points[i] = point;
            }
            copy.Segments.Add(segment);
        }

        var points = new List<Waypoint>();
        var owners = new Dictionary<(MediaOwnerType, Guid), Guid>();
        string? fingerprint = null;
        void Attach(Waypoint point, MediaOwnerType kind, TrackPosition? position)
        {
            var id = Guid.NewGuid();
            owners.Add((kind, point.Id), id);
            point.Id = id;
            point.AssociatedTrackId = copy.Id;
            point.PreferredTrackPosition = position?.TrackId == source.Id && ids.TryGetValue(position.TrackSegmentId, out var segment)
                ? position with { TrackId = copy.Id, TrackSegmentId = segment,
                    TrackGeometryFingerprint = fingerprint ??= new TrackSnapService().GetGeometryFingerprint(copy) } : null;
            points.Add(point);
        }
        if (markers)
        {
            foreach (var point in project.Waypoints.Where(p => p.AssociatedTrackId == source.Id))
                Attach(Clone(point), MediaOwnerType.Waypoint, point.PreferredTrackPosition);
            foreach (var node in project.GuideNodes.Where(n => n.TrackId == source.Id))
                Attach(node.ToWaypoint(), MediaOwnerType.GuideNode, node.ExactPosition);
        }
        var images = project.MediaAttachments.Where(a => owners.ContainsKey((a.OwnerType,a.OwnerId))).Select(a =>
        {
            var item = Clone(a);
            item.Id = Guid.NewGuid();
            item.OwnerId = owners[(a.OwnerType,a.OwnerId)];
            item.OwnerType = MediaOwnerType.Waypoint;
            return item;
        }).ToArray();
        var links = project.ExternalMediaReferences.Where(a => owners.ContainsKey((a.OwnerType,a.OwnerId))).Select(a =>
        {
            var item = Clone(a);
            item.Id = Guid.NewGuid();
            item.OwnerId = owners[(a.OwnerType,a.OwnerId)];
            item.OwnerType = MediaOwnerType.Waypoint;
            return item;
        }).ToArray();
        Track[] additions = partition?.Invoke(copy,points) ?? [copy];
        var index = project.Tracks.IndexOf(source) + 1;
        return (copy, () => project.ExecuteAtomicUpdate(p =>
        {
            for(int i=0;i<additions.Length;i++)p.Tracks.Insert(index+i, additions[i]);
            foreach (var point in points) p.Waypoints.Add(point);
            foreach (var image in images) p.MediaAttachments.Add(image);
            foreach (var link in links) p.ExternalMediaReferences.Add(link);
        }), () => project.ExecuteAtomicUpdate(p =>
        {
            foreach (var link in links) p.ExternalMediaReferences.Remove(link);
            foreach (var image in images) p.MediaAttachments.Remove(image);
            foreach (var point in points) p.Waypoints.Remove(point);
            foreach(var track in additions)p.Tracks.Remove(track);
        }));

        static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    }
}
