using System.Text.Json.Serialization;
using HikingGuide.Core.Geometry;

namespace HikingGuide.Core.Models;

public sealed class TrackPoint
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public double Latitude { get; set; }

    public double Longitude { get; set; }

    public double? SourceElevation { get; set; }

    /// <summary>写入轨迹高程的数值取自 DEM 采样。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SourceElevationFromDem { get; set; }

    public double? DemElevation { get; set; }

    /// <summary>本点由项目内轨迹编辑创建，而不是来源文件中的记录。</summary>
    public bool IsInsertedByEditor { get; set; }

    /// <summary>当前位置已不同于来源记录；旧源海拔不得作为此位置的导出海拔。</summary>
    public bool IsCoordinateEdited { get; set; }

    public DateTimeOffset? Timestamp { get; set; }

    /// <summary>沿整条轨迹方向距起点的累计距离，单位：米。</summary>
    public double DistanceFromStart { get; set; }

    // Most points only contain coordinates, elevation and time. Keep mutable metadata local to each point.
    private Dictionary<string, string?>? _attributes;

    [JsonIgnore, System.Diagnostics.CodeAnalysis.AllowNull]
    public Dictionary<string, string?> OriginalAttributes
    {
        get => _attributes ??= [];
        set => _attributes = value;
    }

    [JsonIgnore]
    public bool HasOriginalAttributes => _attributes is { Count: > 0 };

    // Avoid materializing an empty dictionary during save or retaining one from older archives.
    [JsonInclude, JsonPropertyName("originalAttributes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private Dictionary<string, string?>? SerializedAttributes
    {
        get => HasOriginalAttributes ? _attributes : null;
        set => _attributes = value is { Count: > 0 } ? value : null;
    }

    [JsonIgnore]
    public GeoCoordinate Coordinate => new(Latitude, Longitude);
}
