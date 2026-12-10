using System.Numerics;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Services;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

internal static class HikingRouteStitcher
{
    private const int ExactMatchingLimit = 20;
    private const int DistanceSearchLimit = 64;
    private const double MaximumRetraceFraction = 1d / 3;

    internal sealed record Result(GeoCoordinate[][] Segments, GeoCoordinate[][] Alternatives, bool HasBranches, double RetracedMeters);
    private readonly record struct Vertex(GeoCoordinate Coordinate, long Node);
    private sealed record Edge(int From, int To, GeoCoordinate[]? Points, double Length, long WayId = 0, bool IsMain = false)
    {
        public int Other(int vertex) => From == vertex ? To : From;
    }

    public static Result Join(IReadOnlyList<HikingRouteMember> ways, bool extractAlternatives)
    {
        var endpointIds = ways.SelectMany(way => new[]
            {
                (Point: way.Coordinates![0], Id: way.StartNode),
                (Point: way.Coordinates![^1], Id: way.EndNode)
            })
            .ToLookup(end => end.Point, end => end.Id);
        var endpoints = endpointIds.ToDictionary(group => group.Key, group =>
        {
            var known = group.Where(id => id != 0).Distinct().Take(2).ToArray();
            return known.Length == 1 ? known[0] : 0;
        });

        var vertices = new Dictionary<Vertex, int>();
        var graph = new List<List<int>>();
        var edges = new List<Edge>();
        foreach (var way in ways)
        {
            var line = way.Coordinates!;
            var from = FindVertex(line[0], way.StartNode);
            var start = 0;
            for (var i = 1; i < line.Length; i++)
            {
                if (i != line.Length - 1 && !endpoints.ContainsKey(line[i])) continue;
                var to = FindVertex(line[i], i == line.Length - 1 ? way.EndNode : 0);
                var part = start == 0 && i == line.Length - 1 ? line : line[start..(i + 1)];
                var length = 0d;
                for (var j = 1; j < part.Length; j++)
                    length += GeoDistanceCalculator.Instance.CalculateDistance(part[j - 1], part[j]);
                graph[from].Add(edges.Count);
                graph[to].Add(edges.Count);
                edges.Add(new Edge(from, to, part, length, way.Id,
                    string.Equals(way.Role.Trim(), "main", StringComparison.OrdinalIgnoreCase)));
                (from, start) = (to, i);
            }
        }

        var hasBranches = graph.Any(links => links.Count > 2);
        var alternatives = extractAlternatives && hasBranches ? SeparateAlternatives(graph, edges) : [];
        var visited = new bool[vertices.Count];
        var segments = new List<GeoCoordinate[]>();
        var retraced = 0d;
        for (var vertex = 0; vertex < visited.Length; vertex++)
        {
            if (visited[vertex] || graph[vertex].Count == 0) continue;
            var component = new HashSet<int>();
            var pending = new Stack<int>();
            var odd = new List<int>();
            pending.Push(vertex);
            visited[vertex] = true;
            while (pending.TryPop(out var current))
            {
                if (graph[current].Count % 2 != 0) odd.Add(current);
                foreach (var id in graph[current])
                {
                    component.Add(id);
                    var next = edges[id].Other(current);
                    if (visited[next]) continue;
                    visited[next] = true;
                    pending.Push(next);
                }
            }

            odd.Sort();
            var local = component.Order().Select(id => edges[id]).ToList();
            var start = odd.Count > 0 ? odd[0] : vertex;
            if (odd.Count > 2)
            {
                var completion = PlanRetraces(odd, graph, edges);
                if (completion is { } plan && plan.Meters <= local.Sum(edge => edge.Length) * MaximumRetraceFraction)
                {
                    start = plan.Start;
                    local.AddRange(plan.Extra.Select(id => edges[id]));
                    retraced += plan.Meters;
                }
                else
                {
                    // Complete a circuit with temporary links, then cut at every link.
                    // This retains every OSM edge exactly once when a single walk would
                    // require substantial backtracking.
                    for (var i = 0; i < odd.Count; i += 2)
                        local.Add(new Edge(odd[i], odd[i + 1], null, 0));
                }
            }
            segments.AddRange(Walk(local, start));
        }
        return new(segments.ToArray(), alternatives, hasBranches, retraced);

        int FindVertex(GeoCoordinate coordinate, long id)
        {
            // Only shared member endpoints can split the interior of another way.
            // An explicit, different OSM node id at the same coordinate stays separate.
            var key = new Vertex(coordinate, id == 0 ? endpoints[coordinate] : id);
            if (vertices.TryGetValue(key, out var existing)) return existing;
            var index = graph.Count;
            vertices.Add(key, index);
            graph.Add([]);
            return index;
        }
    }

    private static GeoCoordinate[][] SeparateAlternatives(List<List<int>> graph, List<Edge> edges)
    {
        // Follow each degree-two chain from a junction. Only parallel chains
        // with another connection at both ends are alternate through routes.
        var corridors = new Dictionary<(int From, int To), List<List<int>>>();
        var walked = new bool[edges.Count];
        for (var start = 0; start < graph.Count; start++)
        {
            if (graph[start].Count < 3) continue;
            foreach (var first in graph[start])
            {
                if (walked[first]) continue;
                var chain = new List<int>();
                var id = first;
                var at = start;
                do
                {
                    chain.Add(id);
                    walked[id] = true;
                    at = edges[id].Other(at);
                    if (graph[at].Count != 2) break;
                    var next = graph[at][0] == id ? graph[at][1] : graph[at][0];
                    if (walked[next]) break;
                    id = next;
                } while (true);
                if (start == at || graph[at].Count < 3) continue;
                var key = (Math.Min(start, at), Math.Max(start, at));
                if (!corridors.TryGetValue(key, out var parallel)) corridors.Add(key, parallel = []);
                parallel.Add(chain);
            }
        }

        var alternatives = new List<GeoCoordinate[]>();
        var excluded = new List<int>();
        foreach (var ((start, end), parallel) in corridors)
        {
            if (parallel.Count < 2 || graph[start].Count <= parallel.Count || graph[end].Count <= parallel.Count) continue;
            // Reused relation members and geometrically overlapping paths may
            // encode a deliberate repeat. Only separate distinct corridors.
            var wayOwners = new Dictionary<long, int>();
            var traversals = new HashSet<(GeoCoordinate, GeoCoordinate)>();
            var lines = new GeoCoordinate[parallel.Count][];
            var distinct = true;
            for (var i = 0; i < parallel.Count && distinct; i++)
            {
                foreach (var id in parallel[i])
                {
                    var way = edges[id].WayId;
                    if (wayOwners.TryGetValue(way, out var previous) && previous != i) { distinct = false; break; }
                    wayOwners[way] = i;
                }
                var line = Walk(parallel[i].Select(id => edges[id]).ToList(), start).Single();
                lines[i] = line;
                for (var j = 1; j < line.Length; j++)
                {
                    var a = line[j - 1];
                    var b = line[j];
                    if (a == b) continue;
                    if (!traversals.Add((a, b)) || traversals.Contains((b, a))) { distinct = false; break; }
                }
            }
            if (!distinct) continue;
            var primary = Enumerable.Range(0, parallel.Count)
                .OrderByDescending(i => parallel[i].Any(id => edges[id].IsMain))
                .ThenBy(i => parallel[i].Sum(id => edges[id].Length))
                .ThenBy(i => parallel[i].Min()).First();
            for (var i = 0; i < parallel.Count; i++)
            {
                if (i == primary) continue;
                alternatives.Add(lines[i]);
                excluded.AddRange(parallel[i]);
            }
        }

        foreach (var id in excluded)
        {
            graph[edges[id].From].Remove(id);
            graph[edges[id].To].Remove(id);
        }
        return alternatives.ToArray();
    }

    private sealed record RetracePlan(int Start, List<int> Extra, double Meters);

    private static RetracePlan? PlanRetraces(List<int> odd, List<List<int>> graph, List<Edge> edges)
    {
        var count = odd.Count;
        if (count > DistanceSearchLimit) return null;
        var distances = new double[count, count];
        for (var i = 0; i < count; i++)
        {
            var paths = ShortestPaths(odd[i], graph, edges);
            for (var j = i + 1; j < count; j++)
                distances[i, j] = distances[j, i] = paths[odd[j]].Distance;
        }

        var endpoints = Enumerable.Range(0, count).Where(i => graph[odd[i]].Count == 1).ToArray();
        if (endpoints.Length < 2) endpoints = Enumerable.Range(0, count).ToArray();
        var pairs = new List<(int From, int To)>();
        int start, end;
        if (count <= ExactMatchingLimit)
        {
            var full = (1 << count) - 1;
            var minimum = new Dictionary<int, (double Length, int Partner)> { [0] = (0, -1) };
            start = endpoints[0];
            end = endpoints[1];
            var best = double.PositiveInfinity;
            for (var a = 0; a < endpoints.Length - 1; a++)
                for (var b = a + 1; b < endpoints.Length; b++)
                {
                    var first = endpoints[a];
                    var last = endpoints[b];
                    var length = Match(full ^ (1 << first) ^ (1 << last));
                    if (length < best || length == best && distances[first, last] > distances[start, end])
                        (start, end, best) = (first, last, length);
                }
            for (var mask = full ^ (1 << start) ^ (1 << end); mask != 0;)
            {
                var first = BitOperations.TrailingZeroCount((uint)mask);
                var partner = minimum[mask].Partner;
                pairs.Add((first, partner));
                mask ^= (1 << first) | (1 << partner);
            }

            double Match(int mask)
            {
                if (minimum.TryGetValue(mask, out var known)) return known.Length;
                var first = BitOperations.TrailingZeroCount((uint)mask);
                var rest = mask ^ (1 << first);
                var bestLength = double.PositiveInfinity;
                var bestPartner = -1;
                for (var remaining = rest; remaining != 0; remaining &= remaining - 1)
                {
                    var partner = BitOperations.TrailingZeroCount((uint)remaining);
                    var length = distances[first, partner] + Match(rest ^ (1 << partner));
                    if (length < bestLength) (bestLength, bestPartner) = (length, partner);
                }
                minimum[mask] = (bestLength, bestPartner);
                return bestLength;
            }
        }
        else
        {
            (start, end) = (endpoints[0], endpoints[1]);
            foreach (var first in endpoints)
                foreach (var last in endpoints)
                    if (distances[first, last] > distances[start, end]) (start, end) = (first, last);
            var remaining = Enumerable.Range(0, count).Where(i => i != start && i != end).ToList();
            while (remaining.Count > 0)
            {
                var first = remaining[0];
                remaining.RemoveAt(0);
                var partner = remaining.MinBy(i => distances[first, i]);
                pairs.Add((first, partner));
                remaining.Remove(partner);
            }
        }

        var extra = new List<int>();
        var lengthMeters = 0d;
        foreach (var (from, to) in pairs)
        {
            var source = odd[from];
            var destination = odd[to];
            var paths = ShortestPaths(source, graph, edges, destination);
            lengthMeters += paths[destination].Distance;
            while (destination != source)
            {
                var edge = paths[destination].Via;
                extra.Add(edge);
                destination = edges[edge].Other(destination);
            }
        }
        return new(odd[start], extra, lengthMeters);
    }

    private static Dictionary<int, (double Distance, int Via)> ShortestPaths(int start,
        List<List<int>> graph, List<Edge> edges, int? target = null)
    {
        var paths = new Dictionary<int, (double Distance, int Via)> { [start] = (0, -1) };
        var queue = new PriorityQueue<int, (double Distance, int Vertex)>();
        queue.Enqueue(start, (0, start));
        while (queue.TryDequeue(out var vertex, out var priority))
        {
            if (priority.Distance != paths[vertex].Distance) continue;
            if (vertex == target) break;
            foreach (var id in graph[vertex])
            {
                var edge = edges[id];
                var next = edge.Other(vertex);
                var distance = priority.Distance + edge.Length;
                if (paths.TryGetValue(next, out var previous) && previous.Distance <= distance) continue;
                paths[next] = (distance, id);
                queue.Enqueue(next, (distance, next));
            }
        }
        return paths;
    }

    private static IEnumerable<GeoCoordinate[]> Walk(List<Edge> edges, int start)
    {
        var links = new Dictionary<int, List<int>>();
        for (var i = edges.Count - 1; i >= 0; i--)
        {
            var edge = edges[i];
            if (!links.TryGetValue(edge.From, out var from)) links.Add(edge.From, from = []);
            if (!links.TryGetValue(edge.To, out var to)) links.Add(edge.To, to = []);
            from.Add(i);
            to.Add(i);
        }
        var used = new bool[edges.Count];
        var stack = new Stack<(int At, int Via)>();
        var route = new List<(Edge Edge, bool Forward)>();
        stack.Push((start, -1));
        while (stack.TryPeek(out var item))
        {
            var candidates = links[item.At];
            while (candidates.Count > 0 && used[candidates[^1]]) candidates.RemoveAt(candidates.Count - 1);
            if (candidates.Count > 0)
            {
                var edge = candidates[^1];
                used[edge] = true;
                stack.Push((edges[edge].Other(item.At), edge));
                continue;
            }
            stack.Pop();
            if (item.Via >= 0)
            {
                var edge = edges[item.Via];
                route.Add((edge, edge.To == item.At));
            }
        }
        route.Reverse();
        var gap = route.FindIndex(step => step.Edge.Points is null);
        var points = new List<GeoCoordinate>();
        for (var i = 0; i < route.Count; i++)
        {
            var step = route[(gap + i + 1) % route.Count];
            if (step.Edge.Points is not { } line)
            {
                if (points.Count > 1) yield return points.ToArray();
                points.Clear();
                continue;
            }
            for (var j = points.Count == 0 ? 0 : 1; j < line.Length; j++)
                points.Add(step.Forward ? line[j] : line[^(j + 1)]);
        }
        if (points.Count > 1) yield return points.ToArray();
    }
}
