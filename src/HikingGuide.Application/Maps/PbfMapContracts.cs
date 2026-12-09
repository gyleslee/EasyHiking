namespace HikingGuide.Application.Maps;

public sealed record VectorCoverage(double West, double South, double East, double North)
{
    public override string ToString() => FormattableString.Invariant(
        $"{West:F5}, {South:F5} — {East:F5}, {North:F5}");
}

public sealed record PbfMapSource(Guid Id, string DisplayName, string? SourcePath, long SourceBytes)
{
    public string SourceType => SourcePath is null ? "GeoDesk GOL" : "OSM PBF";
    public string? DatabasePath { get; init; }
    public string? PreviousDatabasePath { get; init; }
    public string? SourceFingerprint { get; init; }
    public string? DatabaseVersion { get; init; }
    public VectorCoverage? Coverage { get; init; }
    public long DatabaseBytes { get; init; }
    public DateTimeOffset? BuildTime { get; init; }
    public DateTimeOffset? LastVerifiedTime { get; init; }
    public string? BuildLog { get; init; }
    public string BuildStatus { get; init; } = "待构建";
}

public sealed record VectorMapMember(Guid SourceId, int Priority, bool Enabled = true);
public sealed record VectorMapConfiguration(Guid Id, string Name, IReadOnlyList<VectorMapMember> Members,
    Guid? ThemeId = null, string? ThemeModeId = null, string OverlapPolicy = "priority");
public sealed record GeoDeskFeatureEvidence(string Query, long Count, string? Example);
public sealed record GeoDeskProgress(string Stage, string Message);
