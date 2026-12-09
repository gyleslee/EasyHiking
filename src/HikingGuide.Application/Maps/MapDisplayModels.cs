using HikingGuide.Core.Models;

namespace HikingGuide.Application.Maps;

public readonly record struct MapCoordinate(double Longitude, double Latitude);

public sealed record MapTrackFeature(
    Guid TrackId,
    string Name,
    bool IsActive,
    IReadOnlyList<IReadOnlyList<MapCoordinate>> Segments,
    int OriginalPointCount,
    int DisplayPointCount,
    string? DisplayColor = null)
{
    public long GeometryRevision { get; init; }
    public IReadOnlyList<MapRenderPiece>? RenderPieces { get; init; }
}

public sealed record MapRenderPiece(Guid SplitSectionId, Guid? GuideSegmentId, IReadOnlyList<MapCoordinate> Coordinates);

public sealed record MapWaypointFeature(
    Guid WaypointId,
    string Name,
    WaypointType Type,
    MapCoordinate Coordinate);

public sealed record MapDisplayData(
    Guid ProjectId,
    long Revision,
    double Zoom,
    IReadOnlyList<MapTrackFeature> Tracks,
    IReadOnlyList<MapWaypointFeature> Waypoints);

public readonly record struct MapBounds(double West, double South, double East, double North)
{
    public static MapBounds? FromCoordinates(IEnumerable<MapCoordinate> coordinates)
    {
        using var values = coordinates.GetEnumerator();
        if (!values.MoveNext()) return null;
        var west = values.Current.Longitude;
        var east = west;
        var south = values.Current.Latitude;
        var north = south;
        while (values.MoveNext())
        {
            var point = values.Current;
            west = Math.Min(west, point.Longitude);
            east = Math.Max(east, point.Longitude);
            south = Math.Min(south, point.Latitude);
            north = Math.Max(north, point.Latitude);
        }
        return new MapBounds(west, south, east, north);
    }
}

public sealed record MapViewState(
    double CenterLatitude,
    double CenterLongitude,
    double Zoom,
    double Bearing = 0,
    double Pitch = 0);

public enum MapSelectionKind
{
    None,
    Track,
    Waypoint,
    GuideNode,
    GuideSegment
}

public sealed record MapSelection(MapSelectionKind Kind, Guid? ObjectId, bool CtrlKey = false)
{
    public static MapSelection None { get; } = new(MapSelectionKind.None, null);
}
