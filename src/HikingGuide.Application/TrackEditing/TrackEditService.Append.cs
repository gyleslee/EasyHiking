using HikingGuide.Core.Models;
using HikingGuide.Core.Services;

namespace HikingGuide.Application.TrackEditing;

public sealed partial class TrackEditService
{
    public TrackEditPlan PrepareAppend(HikingProject project, Track track, Track extension,
        CancellationToken token=default)
    {
        if(!project.Tracks.Contains(track)||track.EndPoint is null||extension.StartPoint is null)
            throw new InvalidOperationException("请选择仍属于本项目的有效轨迹。");
        var parts=track.Segments.Select(CopySegment).ToList();
        var lastIndex=parts.FindLastIndex(s=>!s.IsEmpty);
        var last=parts[lastIndex];
        var extensionParts=extension.Segments.Where(part=>!part.IsEmpty).ToArray();
        var start=extensionParts[0].StartPoint!.Coordinate;
        var gap=GeoDistanceCalculator.Instance.CalculateDistance(last.EndPoint!.Coordinate,start);
        // 原终点到规划起点沿用已有的接入提示，后续物理断点保持独立。
        last.Points.AddRange(extensionParts[0].Points.Skip(last.EndPoint.Coordinate==start?1:0));
        var warnings=new List<string>();
        if(gap>0.01)warnings.Add($"原终点至规划路网起点新增直线接入：{gap:F1} 米。");
        foreach(var part in extensionParts.Skip(1))
        {
            token.ThrowIfCancellationRequested();
            parts.Insert(++lastIndex,CopySegment(part));
        }
        if(extensionParts.Length>1)warnings.Add("追加路线保留各路网之间的轨迹断点。");
        return BuildPlan(project,track,"继续规划路线",parts,NoMappings,NoRemovedSegments,false,true,token,
            warnings);
    }
}
