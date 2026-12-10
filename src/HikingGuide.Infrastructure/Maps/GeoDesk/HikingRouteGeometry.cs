using System.Text.Json;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;
using HikingGuide.Core.Services;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public sealed record HikingRouteMember(string Type, long Id, string Role, long StartNode = 0, long EndNode = 0,
    GeoCoordinate[]? Coordinates = null, Dictionary<string, string>? Tags = null, HikingRouteMember[]? Children = null);

public sealed record HikingRoutePart(string Role, GeoCoordinate[][] Segments)
{
    public bool IsMain => Role.Length == 0;
    public double Length => Segments.Sum(segment => segment.Zip(segment.Skip(1), GeoDistanceCalculator.Instance.CalculateDistance).Sum());
}

public sealed record HikingRouteGeometry(HikingRoutePart[] Parts, HikingRouteMember[] Nodes, bool MissingMembers,
    bool HasBranches, bool CoordinateJoins, bool Noncontinuous, string[] UnknownRoles)
{
    internal bool UsesMemberTopology { get; init; }
    public double RetracedMeters { get; init; }

    public string State => string.Join("、", new[] { MissingMembers ? "存在缺失成员" : null,
        Noncontinuous ? "存在多个独立路段" : null, HasBranches ? "包含分支" : null,
        CoordinateJoins ? "部分端点按坐标核对" : null,
        RetracedMeters > 0 ? $"拼接含 {RetracedMeters:F0} 米原路折返" : null,
        UnknownRoles.Length > 0 ? "存在未识别角色" : null }
        .OfType<string>().DefaultIfEmpty("当前可用成员连续"));

    public Track[] ToTracks(string name, string source, long id, IEnumerable<string> roles)
    {
        var selected = roles.ToHashSet(StringComparer.Ordinal);
        return Parts.Where(part => selected.Contains(part.Role)).OrderByDescending(part => part.IsMain).Select(part =>
        {
            // One logical section can have several physically disconnected GPX
            // parts. The project tree only splits different logical sections.
            var logicalSection = Guid.NewGuid();
            var track = new Track
            {
                Name = part.IsMain ? name : $"{name} · {HikingRouteGeometryBuilder.RoleName(part.Role)}",
                SourceFormat = TrackSourceFormat.Unknown,
                Description = $"OpenStreetMap 路线关系 {id} · {State}\n© OpenStreetMap contributors · https://www.openstreetmap.org/copyright",
                Metadata = new()
                {
                    ["osm:relation"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["osm:source"] = source, ["osm:completeness"] = State,
                    ["osm:imported"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["gpx:src"] = "OpenStreetMap contributors", ["gpx:type"] = "OSM 徒步路线"
                },
                Segments = part.Segments.Select(segment => new TrackSegment
                {
                    SplitSectionId = logicalSection,
                    Points = segment.Select(point => new TrackPoint { Latitude = point.Latitude, Longitude = point.Longitude }).ToList()
                }).ToList()
            };
            track.RecalculateDistances();
            return track;
        }).ToArray();
    }

    public Track[] ToExportTracks(string name, string source, long id, IEnumerable<string> roles)
    {
        if (UsesMemberTopology) return ToTracks(name, source, id, roles);
        var selected = roles.ToHashSet(StringComparer.Ordinal);
        var exported = new List<HikingRoutePart>();
        foreach (var part in Parts.Where(part => selected.Contains(part.Role)).OrderByDescending(part => part.IsMain))
        {
            var joined = JoinOverlappingSegments(JoinExportSegments(part.Segments));
            if (!part.IsMain || joined.Length <= 1)
            {
                exported.Add(part with { Segments = joined });
                continue;
            }
            var (main, remaining) = OrderMainSegments(joined);
            exported.Add(new("", main));
            if (remaining.Length > 0) exported.Add(new("supplement", remaining));
        }
        return (this with { Parts = exported.ToArray() }).ToTracks(name, source, id, exported.Select(part => part.Role));
    }

    private static GeoCoordinate[][] JoinOverlappingSegments(GeoCoordinate[][] segments)
    {
        if (segments.Length < 2) return segments;
        var vertices = new Dictionary<GeoCoordinate, List<(int Segment, int Position)>>();
        for (int i = 0; i < segments.Length; i++)
            for (int j = 0; j < segments[i].Length; j++)
            {
                if (!vertices.TryGetValue(segments[i][j], out var occurrences)) vertices[segments[i][j]] = occurrences = [];
                occurrences.Add((i, j));
            }
        var used = new bool[segments.Length];
        var joined = new List<GeoCoordinate[]>();
        for (int i = 0; i < segments.Length; i++)
        {
            if (used[i]) continue;
            used[i] = true;
            var points = segments[i].ToList();
            Extend(points);
            points.Reverse();
            Extend(points);
            points.Reverse();
            joined.Add(points.ToArray());
        }
        return joined.OrderByDescending(LineLength).ToArray();

        void Extend(List<GeoCoordinate> points)
        {
            while (vertices.TryGetValue(points[^1], out var occurrences))
            {
                bool extended = false;
                foreach (var (index, position) in occurrences)
                {
                    if (used[index]) continue;
                    var other = segments[index];
                    if (Append(other, position, reverse: false) || Append(other, other.Length - position - 1, reverse: true))
                    {
                        used[index] = true;
                        extended = true;
                        break;
                    }
                }
                if (!extended) break;
            }

            bool Append(GeoCoordinate[] other, int overlapEnd, bool reverse)
            {
                int length = overlapEnd + 1;
                if (length < 2 || points.Count < length) return false;
                GeoCoordinate At(int i) => reverse ? other[^(i + 1)] : other[i];
                for (int i = length - 1; i >= 0; i--)
                    if (points[points.Count - length + i] != At(i)) return false;
                for (int i = length; i < other.Length; i++) points.Add(At(i));
                return true;
            }
        }
    }

    internal static (GeoCoordinate[][] Main, GeoCoordinate[][] Remaining) OrderMainSegments(GeoCoordinate[][] joined,
        double maximumStageGap = 25)
    {
        // Closely spaced stages can belong to the same track. Keep separate
        // GPX segments across actual gaps so no straight line is invented.
        var ends = new STRtree<(int Index, bool First)>();
        for (int i = 1; i < joined.Length; i++)
        {
            var points = joined[i];
            if (points[0] == points[^1] || LineLength(points) < 2 * maximumStageGap) continue;
            ends.Insert(EnvelopeAt(points[0]), (i, true));
            ends.Insert(EnvelopeAt(points[^1]), (i, false));
        }
        var used = new bool[joined.Length];
        used[0] = true;
        var right = Extend(joined[0][^1]);
        var left = Extend(joined[0][0]);
        return (left.AsEnumerable().Reverse().Select(line => line.Reverse().ToArray())
            .Append(joined[0]).Concat(right).ToArray(), joined.Where((_, index) => !used[index]).ToArray());

        List<GeoCoordinate[]> Extend(GeoCoordinate point)
        {
            var lines = new List<GeoCoordinate[]>();
            while (true)
            {
                var box = EnvelopeAt(point);
                double latitude = maximumStageGap / 110_000;
                double longitude = latitude / Math.Max(.00001, Math.Cos(point.Latitude * Math.PI / 180));
                box.ExpandBy(longitude, latitude);
                var next = ends.Query(box).Where(end => !used[end.Index])
                    .Select(end => (end.Index, end.First, Distance: GeoDistanceCalculator.Instance.CalculateDistance(point,
                        end.First ? joined[end.Index][0] : joined[end.Index][^1])))
                    .Where(end => end.Distance <= maximumStageGap)
                    .OrderBy(end => end.Distance).ThenBy(end => end.Index).FirstOrDefault();
                if (next.Index == 0) return lines;
                used[next.Index] = true;
                var line = next.First ? joined[next.Index] : joined[next.Index].Reverse().ToArray();
                lines.Add(line);
                point = line[^1];
            }
        }

        static Envelope EnvelopeAt(GeoCoordinate point) =>
            new(point.Longitude, point.Longitude, point.Latitude, point.Latitude);
    }

    internal static double LineLength(GeoCoordinate[] line) =>
        line.Zip(line.Skip(1), GeoDistanceCalculator.Instance.CalculateDistance).Sum();

    private static GeoCoordinate[][] JoinExportSegments(GeoCoordinate[][] segments)
    {
        if (segments.Length < 2) return segments;
        var ends = new Dictionary<GeoCoordinate, List<int>>();
        for (int i = 0; i < segments.Length; i++)
        {
            Add(segments[i][0], i);
            if (segments[i][^1] != segments[i][0]) Add(segments[i][^1], i);
        }
        var used = new bool[segments.Length];
        var joined = new List<(GeoCoordinate[] Points, double Length)>();
        for (int seed = 0; seed < segments.Length; seed++)
        {
            if (used[seed]) continue;
            used[seed] = true;
            var right = Extend(segments[seed][^1], seed);
            var left = Extend(segments[seed][0], seed);
            var line = left.AsEnumerable().Reverse().Concat(segments[seed]).Concat(right).ToArray();
            joined.Add((line, LineLength(line)));
        }
        return joined.OrderByDescending(item => item.Length).Select(item => item.Points).ToArray();

        void Add(GeoCoordinate point, int index)
        {
            if (!ends.TryGetValue(point, out var candidates)) ends[point] = candidates = [];
            candidates.Add(index);
        }

        List<GeoCoordinate> Extend(GeoCoordinate point, int previous)
        {
            var result = new List<GeoCoordinate>();
            while (ends.TryGetValue(point, out var candidates))
            {
                int next = -1;
                // Keep the source sequence as the tie-breaker at a junction.
                foreach (int index in candidates)
                    if (!used[index] && (next < 0 || Math.Abs(index - previous) < Math.Abs(next - previous)))
                        next = index;
                if (next < 0) break;
                used[next] = true;
                var points = segments[next];
                bool forward = points[0] == point;
                for (int i = 1; i < points.Length; i++)
                    result.Add(forward ? points[i] : points[^(i + 1)]);
                point = result[^1];
                previous = next;
            }
            return result;
        }
    }
}

public static class HikingRouteGeometryBuilder
{
    public static HikingRouteMember[] ReadMembers(JsonElement array) => array.EnumerateArray().Select(item =>
    {
        var type = item.GetProperty("type").GetString() ?? "";
        var id = item.GetProperty("id").GetInt64();
        var role = item.GetProperty("role").GetString() ?? "";
        if (item.TryGetProperty("members", out var members))
            return new HikingRouteMember(type, id, role, Children: ReadMembers(members));
        if (!item.TryGetProperty("feature", out var feature) || !feature.TryGetProperty("geometry", out var geometry) ||
            !geometry.TryGetProperty("coordinates", out var coordinates))
            return new HikingRouteMember(type, id, role);
        static GeoCoordinate Coordinate(JsonElement item) => new(item[1].GetDouble(), item[0].GetDouble());
        GeoCoordinate[] points = geometry.GetProperty("type").GetString() switch
        {
            "Point" => [Coordinate(coordinates)],
            "LineString" => coordinates.EnumerateArray().Select(Coordinate).ToArray(),
            "Polygon" when type == "way" && coordinates.GetArrayLength() == 1 =>
                coordinates[0].EnumerateArray().Select(Coordinate).ToArray(),
            _ => []
        };
        long start = item.TryGetProperty("startNode", out var startNode) ? startNode.GetInt64() : 0;
        long end = item.TryGetProperty("endNode", out var endNode) ? endNode.GetInt64() : 0;
        return new HikingRouteMember(type, id, role, start, end, points,
            type == "node" ? ReadTags(feature.GetProperty("properties")) : null);
    }).ToArray();

    internal static Dictionary<string, string> ReadTags(JsonElement properties) =>
        properties.EnumerateObject().ToDictionary(tag => tag.Name, tag => tag.Value.ToString(), StringComparer.Ordinal);

    internal static (string? Type, HikingRouteMember[] Members) InferWalkingMembers(HikingRouteMember[] members,
        IReadOnlyDictionary<long, string> walkingTypes)
    {
        string? type = null;
        var walking = new List<HikingRouteMember>();
        foreach (var member in members)
        {
            if (member.Type != "relation")
            {
                walking.Add(member);
                continue;
            }
            if (walkingTypes.TryGetValue(member.Id, out var explicitType))
            {
                type = type == "hiking" ? type : explicitType;
                walking.Add(member);
                continue;
            }
            if (member.Children is not { Length: > 0 } children) continue;
            var nested = InferWalkingMembers(children, walkingTypes);
            if (nested.Type is null) continue;
            type = type == "hiking" ? type : nested.Type;
            walking.Add(member with { Children = nested.Members });
        }
        return (type, walking.ToArray());
    }

    public static HikingRouteGeometry Build(IReadOnlyList<HikingRouteMember> members, bool incomplete) =>
        Build(members, incomplete, preserveRoundtrip: false);

    internal static HikingRouteGeometry Build(IReadOnlyList<HikingRouteMember> members, bool incomplete, bool preserveRoundtrip) =>
        Build(members, incomplete, useMemberTopology: true, preserveRoundtrip);

    internal static HikingRouteGeometry BuildForIndex(IReadOnlyList<HikingRouteMember> members, bool incomplete) =>
        Build(members, incomplete, useMemberTopology: false);

    private static HikingRouteGeometry Build(IReadOnlyList<HikingRouteMember> members, bool incomplete,
        bool useMemberTopology, bool preserveRoundtrip = false)
    {
        var ways = new Dictionary<string, List<(HikingRouteMember? Way, string Direction)>>(StringComparer.Ordinal);
        var nodes = new List<HikingRouteMember>();
        var unknown = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<long>();
        int count = 0;
        var topologyBranches = false;
        var inferredBranches = new List<GeoCoordinate[]>();
        double retracedMeters = 0;
        bool coordinateJoins = false;
        Visit(members, "", false, 0);
        var branches = new Dictionary<GeoCoordinate, int>();
        foreach (var way in ways.GetValueOrDefault("")?.Select(item => item.Way).OfType<HikingRouteMember>()
            .DistinctBy(item => item.Id) ?? [])
        {
            var points = way.Coordinates!;
            branches[points[0]] = branches.GetValueOrDefault(points[0]) + 1;
            branches[points[^1]] = branches.GetValueOrDefault(points[^1]) + 1;
        }
        var parts = ways.Select(entry => new HikingRoutePart(entry.Key, Join(entry.Value, entry.Key.Length == 0)))
            .Where(part => part.Segments.Length > 0).ToList();
        if (inferredBranches.Count > 0)
        {
            var index = parts.FindIndex(part => part.Role == "spur");
            if (index < 0) parts.Add(new("spur", inferredBranches.ToArray()));
            else parts[index] = new("spur", [.. parts[index].Segments, .. inferredBranches]);
        }
        return new(parts.ToArray(), nodes.ToArray(), incomplete || parts.Count == 0, parts.Any(part => !part.IsMain) ||
            topologyBranches || branches.Values.Any(degree => degree > 2), coordinateJoins,
            parts.Any(part => part.Segments.Length > 1), unknown.Order().ToArray())
        {
            UsesMemberTopology = useMemberTopology,
            RetracedMeters = retracedMeters
        };

        void Visit(IReadOnlyList<HikingRouteMember> children, string inherited, bool reversed, int depth)
        {
            if (depth > 24) { Split(inherited); return; }
            foreach (var member in reversed ? children.Reverse() : children)
            {
                if (++count > 30_000) { Split(inherited); break; }
                string role = member.Role.Trim().ToLowerInvariant();
                bool stage = member.Type == "relation" && (role is "route" or "stage" ||
                    (role.Length > 0 && role.All(char.IsAsciiDigit)) ||
                    (role.StartsWith("stage", StringComparison.Ordinal) && role[5..].TrimStart(' ', '-', '_').All(char.IsAsciiDigit)));
                string group = stage || role is "" or "main" or "forward" or "backward" ? inherited : role;
                if (group.Length > 0 && group is not ("alternative" or "approach" or "excursion" or "connection" or "link" or "spur"))
                    unknown.Add(group);
                if (member.Type == "node")
                {
                    if (member.Coordinates is { Length: 1 }) nodes.Add(member);
                    else incomplete = true;
                    continue;
                }
                if (member.Type == "relation")
                {
                    if (member.Children is not { Length: > 0 } || !active.Add(member.Id)) { Split(group); continue; }
                    Visit(member.Children, group, reversed ^ (role == "backward"), depth + 1);
                    active.Remove(member.Id);
                    continue;
                }
                if (member.Type != "way" || member.Coordinates is not { Length: > 1 })
                { Split(group); continue; }
                var direction = role is "forward" or "backward" ? (reversed ^ (role == "backward") ? "backward" : "forward") : "";
                Group(group).Add((member, direction));
            }
        }

        List<(HikingRouteMember? Way, string Direction)> Group(string role)
        {
            if (!ways.TryGetValue(role, out var rows)) ways.Add(role, rows = []);
            return rows;
        }

        void Split(string role) { incomplete = true; Group(role).Add((null, "")); }

        GeoCoordinate[][] Join(List<(HikingRouteMember? Way, string Direction)> rows, bool isMain)
        {
            if (!useMemberTopology) return JoinInOrder(rows);
            var lines = new List<GeoCoordinate[]>();
            var block = new List<(HikingRouteMember? Way, string Direction)>();
            foreach (var row in rows)
            {
                if (row.Way is not null) block.Add(row);
                else FlushBlock();
            }
            FlushBlock();
            return lines.ToArray();

            void FlushBlock()
            {
                if (block.Count == 0) return;
                var ordered = JoinInOrder(block);
                var extractAlternatives = isMain && !preserveRoundtrip;
                var mayAlreadyContainADetour = extractAlternatives && ordered.Length == 1 &&
                    ordered[0].Distinct().Count() < ordered[0].Length;
                if ((ordered.Length > 1 || mayAlreadyContainADetour) && block.All(row => row.Direction.Length == 0))
                {
                    var members = block.Select(row => row.Way!).ToArray();
                    var result = HikingRouteStitcher.Join(members, extractAlternatives);
                    topologyBranches |= result.HasBranches;
                    inferredBranches.AddRange(result.Alternatives);
                    if (ordered.Length == 1 && result.Alternatives.Length == 0)
                    {
                        lines.Add(ordered[0]);
                        block.Clear();
                        return;
                    }
                    retracedMeters += result.RetracedMeters;
                    coordinateJoins |= members.Any(way => way.StartNode == 0 || way.EndNode == 0) &&
                        result.Segments.Length < ordered.Length;
                    ordered = result.Segments.OrderByDescending(HikingRouteGeometry.LineLength).ToArray();
                    if (ordered.Length > 1)
                    {
                        // Associate nearby stages in sequence, but preserve each
                        // distinct segment and its original coordinates in GPX.
                        var (nearby, remaining) = HikingRouteGeometry.OrderMainSegments(ordered, maximumStageGap: 30);
                        ordered = [.. nearby, .. remaining];
                    }
                }
                lines.AddRange(ordered);
                block.Clear();
            }
        }

        GeoCoordinate[][] JoinInOrder(List<(HikingRouteMember? Way, string Direction)> rows)
        {
            var output = new List<GeoCoordinate[]>();
            var current = new List<GeoCoordinate>();
            long previousId = 0;
            for (int index = 0; index < rows.Count; index++)
            {
                var (way, direction) = rows[index];
                if (way is null) { Flush(); continue; }
                var points = way.Coordinates!;
                bool reverse = direction == "backward";
                if (direction.Length == 0 && current.Count > 0)
                    reverse = !Connects(current[^1], previousId, points[0], way.StartNode) &&
                        Connects(current[^1], previousId, points[^1], way.EndNode);
                else if (direction.Length == 0 && index + 1 < rows.Count && rows[index + 1].Way is { } next)
                {
                    var nextPoints = next.Coordinates!;
                    var nextDirection = rows[index + 1].Direction;
                    bool Joins(GeoCoordinate p, long id) =>
                        nextDirection != "backward" && Connects(p, id, nextPoints[0], next.StartNode) ||
                        nextDirection != "forward" && Connects(p, id, nextPoints[^1], next.EndNode);
                    reverse = !Joins(points[^1], way.EndNode) && Joins(points[0], way.StartNode);
                }
                if (reverse) points = points.Reverse().ToArray();
                long first = reverse ? way.EndNode : way.StartNode;
                if (current.Count > 0 && !Connects(current[^1], previousId, points[0], first)) Flush();
                if (current.Count > 0 && (previousId == 0 || first == 0)) coordinateJoins = true;
                current.AddRange(current.Count == 0 ? points : points.Skip(1));
                previousId = reverse ? way.StartNode : way.EndNode;
            }
            Flush();
            return output.ToArray();

            void Flush()
            {
                if (current.Count > 1) output.Add(current.ToArray());
                current.Clear();
            }
        }
    }

    private static bool Connects(GeoCoordinate a, long first, GeoCoordinate b, long second) =>
        a == b && (first == 0 || second == 0 || first == second);

    public static string RoleName(string role) => role switch
    {
        "" => "主线", "alternative" => "替代路线", "approach" => "接近路线", "excursion" => "往返支线",
        "connection" or "link" => "接驳路线", "spur" => "支线", "supplement" => "补充路段", _ => role
    };
}
