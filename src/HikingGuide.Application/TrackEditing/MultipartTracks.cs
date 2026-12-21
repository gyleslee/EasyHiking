using HikingGuide.Application.Guides;
using HikingGuide.Application.Maps;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Core.Models;
using HikingGuide.Core.Services;
using HikingGuide.Core.Geometry;

namespace HikingGuide.Application.TrackEditing;

public static class MultipartTracks
{
    public static bool CanSplit(Track t) => t.Segments.Count(s=>s.Points.Count>0)>1;

    // The input is always a detached import or a deep copy, never the live source.
    private static Track[] Parts(Track source, IEnumerable<Waypoint> markers, IEnumerable<Track> existing)
    {
        var used = existing.ToList();
        var snap = new TrackSnapService();
        var parts = new Dictionary<Guid,Track>();
        var segments = source.Segments.Where(s=>s.Points.Count>0).ToArray();
        if (segments.Length<2) throw new InvalidOperationException("至少需要两个非空轨迹段。");
        var singles = segments.Where(s=>s.Points.Count==1).ToArray();
        foreach (var s in segments)
        {
            var t = new Track { Metadata = new(source.Metadata), SourceFile = source.SourceFile,
                SourceFormat = source.SourceFormat, Description = source.Description,
                Name = $"{(string.IsNullOrWhiteSpace(source.Name)?"未命名轨迹":source.Name)}（{parts.Count+1}）",
                DisplayColor = TrackDisplayColor.NextUnique(used) };
            t.Segments.Add(s);
            t.RecalculateDistances();
            t.Metadata["hg:trackKey"] = t.Id.ToString();
            used.Add(t);
            parts.Add(s.Id,t);
        }
        foreach (var p in markers)
        {
            var pos = p.PreferredTrackPosition;
            if(pos?.TrackId!=source.Id || !parts.ContainsKey(pos.TrackSegmentId)) pos=null;
            var id=pos?.TrackSegmentId;
            if(id is null)
            {
                var nearest=singles.Length==segments.Length?null:snap.Snap(source,p.Coordinate).Position;
                id=nearest?.TrackSegmentId;
                var distance=nearest?.DistanceToTrack??double.MaxValue;
                foreach(var s in singles)
                {
                    var d=GeoDistanceCalculator.Instance.CalculateDistance(s.Points[0].Coordinate,p.Coordinate);
                    if(d<distance){id=s.Id;distance=d;}
                }
            }
            var owner=parts[id??throw new InvalidOperationException("无法确定标注所属段。")];
            p.AssociatedTrackId=owner.Id;
            p.OriginalAttributes["hg:relatedTrackKey"]=owner.Id.ToString();
            p.PreferredTrackPosition=pos is null?null:pos with {TrackId=owner.Id,SegmentIndex=0,
                DistanceFromTrackStart=pos.DistanceFromSegmentStart,TrackGeometryFingerprint=snap.GetGeometryFingerprint(owner)};
        }
        return parts.Values.ToArray();
    }

    public static void KeepTogether(Track source)
    {
        // A single logical section preserves the original physical breaks on project reopen.
        var section=Guid.NewGuid();
        foreach(var part in source.Segments)
        {
            part.SplitSectionId=section;
            part.SplitSectionName=source.Name;
        }
    }

    public static void SplitImport(TrackImportResult result, Track source, HikingProject project)
    {
        var parts=Parts(source,result.Waypoints.Where(p=>p.AssociatedTrackId==source.Id),project.Tracks.Concat(result.Tracks));
        int index=result.Tracks.IndexOf(source);
        result.Tracks.RemoveAt(index);
        result.Tracks.InsertRange(index,parts);
    }

    public static (Track First,Action Apply,Action Undo) Prepare(HikingProject project,Track source,bool remove)
    {
        Track[] parts=[];
        var copy=TrackEditService.PrepareCopy(project,source,true,(track,points)=>{
            track.Name=source.Name;
            return parts=Parts(track,points,project.Tracks);
        });
        var deletion=remove?new TrackManagementService().PrepareDeletion(project,source.Id):null;
        var ids=project.Waypoints.Where(p=>p.AssociatedTrackId==source.Id).Select(p=>p.Id)
            .Concat(project.GuideNodes.Where(g=>g.TrackId==source.Id).Select(g=>g.Id)).ToHashSet();
        var markers=remove?new RelatedMarkerDeletion(project,ids):null;
        void Apply()
        {
            copy.Apply();
            try
            {
                deletion?.Execute();
                try { markers?.Apply(); } catch { deletion?.Undo(); throw; }
            }
            catch { copy.Undo(); throw; }
        }
        void Undo(){markers?.Undo();deletion?.Undo();copy.Undo();}
        return (parts[0],Apply,Undo);
    }
}
