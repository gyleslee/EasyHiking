using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HikingGuide.Application.Maps;
using HikingGuide.Infrastructure.Maps.Themes;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public sealed class GeoDeskVectorTiles(
    PbfMapCatalog catalog, GeoDeskQueryWorker worker, string dataRoot, Action<string>? warning = null) : IAsyncDisposable
{
    private const int SchemaVersion = 1;
    private const int RuleVersion = 17;
    private const long MemoryBudget = 64L * 1024 * 1024;
    private readonly object _sync = new();
    private readonly OfflineTilePriorityQueue _jobs = new(2);
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationTokenSource _selection = new();
    private readonly Dictionary<Guid, Snapshot> _allowed = [];
    private readonly Dictionary<string, TileJob> _pending = [];
    private readonly LinkedList<(string Key, byte[] Bytes)> _lru = [];
    private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Bytes)>> _memory = [];
    private long _memoryBytes;
    private int _diskMegabytes = 1024;
    private string? _diskParent;
    public async Task ReleaseSourceAsync(Guid sourceId)
    {
        Task<byte[]>[] pending;
        lock (_sync)
            pending = _pending.Values.Where(job => job.Sources.Any(source => source.Id == sourceId))
                .Select(job => job.Task).ToArray();
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ArgumentException or UnauthorizedAccessException) { }
        await worker.ReleaseIdleAsync().ConfigureAwait(false);
    }
    private long _generated, _memoryHits, _diskHits, _coalesced, _limited, _queryMs, _encodeMs, _obsolete;
    private string? _lastPartialWarning;
    public string? TakePartialWarning() => Interlocked.Exchange(ref _lastPartialWarning, null);
    public void SetRenderFocus(double longitude, double latitude) => _jobs.SetFocus(longitude, latitude);

    public object Metrics => new { Generated = _generated, MemoryHits = _memoryHits, DiskHits = _diskHits,
        Coalesced = _coalesced, Limited = _limited, ObsoleteQueuedTiles = _obsolete,
        QueryMilliseconds = _queryMs, EncodeMilliseconds = _encodeMs,
        ProcessStarts = worker.Starts, ProcessId = worker.ProcessId };

    public void SetViewport(double west, double south, double east, double north)
    {
        if (!double.IsFinite(west) || !double.IsFinite(south) || !double.IsFinite(east) ||
            !double.IsFinite(north) || south > north || east < west || east - west >= 360) return;
        var center = (west + east) / 2;
        lock (_sync)
        {
            foreach (var job in _pending.Values)
            {
                if (Volatile.Read(ref job.Started) || job.Obsolete.IsCancellationRequested) continue;
                var box = job.Bounds;
                var width = box.East - box.West;
                var height = box.North - box.South;
                var wrap = Math.Round((center - (box.West + box.East) / 2) / 360) * 360;
                if (box.East + wrap + width >= west && box.West + wrap - width <= east &&
                    box.North + height >= south && box.South - height <= north) continue;
                job.Obsolete.Cancel();
                Interlocked.Increment(ref _obsolete);
            }
        }
    }

    public IReadOnlyDictionary<Guid, string> Configure(IEnumerable<Guid> configurationIds, int diskMegabytes, string? diskParent)
    {
        var ids = configurationIds.ToHashSet();
        var inventory = ids.Count == 0 ? new PbfMapInventory([], []) : catalog.Read();
        Dictionary<Guid, Snapshot> next = new();
        var singles = inventory.Sources.Where(file => ids.Contains(file.Id) && File.Exists(file.DatabasePath))
            .Select(file => new VectorMapConfiguration(file.Id, file.DisplayName, [new(file.Id, 0)]));
        foreach (var config in inventory.Configurations.Where(config => ids.Contains(config.Id)).Concat(singles))
        {
            var sources = config.Members.Where(m => m.Enabled).OrderBy(m => m.Priority)
                .Join(inventory.Sources, m => m.SourceId, s => s.Id, (m, s) => (m, s))
                .Where(entry => entry.s.DatabasePath is not null).ToArray();
            var members = sources.Select(entry =>
            {
                var file = new FileInfo(entry.s.DatabasePath!);
                return new { entry.m, entry.s, file.Exists, Length = file.Exists ? file.Length : 0, file.LastWriteTimeUtc };
            }).ToArray();
            string revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { SchemaVersion, RuleVersion, config.Id, config.OverlapPolicy,
                    members = members.Select(item => new { item.m, item.s.Id, item.s.DatabasePath,
                        item.s.DatabaseVersion, item.s.Coverage, item.Exists, item.Length, item.LastWriteTimeUtc }) }))).ToLowerInvariant();
            next[config.Id] = new(revision, members.Select(m => m.s).ToArray());
        }
        lock (_sync)
        {
            _diskMegabytes = Math.Clamp(diskMegabytes, 0, 16384);
            _diskParent = diskParent;
            if (_allowed.Count != next.Count || next.Any(kv => !_allowed.TryGetValue(kv.Key, out var old) || old.Revision != kv.Value.Revision))
            {
                _selection.Cancel();
                _selection.Dispose();
                _selection = new();
                _allowed.Clear();
                foreach (var entry in next) _allowed.Add(entry.Key, entry.Value);
                if (_allowed.Count == 0) _ = Task.Run(worker.ReleaseIdleAsync);
            }
            return _allowed.ToDictionary(p => p.Key, p => p.Value.Revision);
        }
    }

    public async Task<byte[]> GetAsync(Guid config, string revision, GeoDeskTile tile, CancellationToken cancellationToken = default)
    {
        if (!tile.IsValid) throw new ArgumentException("无效的矢量瓦片坐标。");
        Task<byte[]> task;
        string key = $"{revision}-{tile.Z}-{tile.X}-{tile.Y}";
        lock (_sync)
        {
            if (!_allowed.TryGetValue(config, out var snapshot) || snapshot.Revision != revision)
                throw new ArgumentException("地图组合未启用或已更新。");
            if (_memory.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                Interlocked.Increment(ref _memoryHits);
                return node.Value.Bytes;
            }
            if (_pending.TryGetValue(key, out var existing) && !existing.Obsolete.IsCancellationRequested)
            {
                task = existing.Task;
                Interlocked.Increment(ref _coalesced);
            }
            else
            {
                if (_pending.Count >= 96) throw new IOException("矢量瓦片请求过多，稍后重试。");
                var current = _selection.Token;
                var root = snapshot.Sources is [var source]
                    ? CacheDirectory(source, _diskParent)
                    : Path.Combine(Path.GetFullPath(string.IsNullOrWhiteSpace(_diskParent) ? dataRoot : _diskParent), "GeoDeskMvtCache-v1");
                var budget = _diskMegabytes;
                var job = new TileJob(tile.Bounds, snapshot.Sources);
                task = Task.Run(() => GenerateAsync(snapshot, key, root, budget, tile, current, job));
                job.Task = task;
                _pending[key] = job;
                _ = task.ContinueWith(completed =>
                {
                    _ = completed.Exception;
                    lock (_sync)
                    {
                        if (_pending.GetValueOrDefault(key) == job) _pending.Remove(key);
                        job.Obsolete.Dispose();
                    }
                }, TaskScheduler.Default);
            }
        }
        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]> GenerateAsync(Snapshot snapshot, string key, string root, int diskMegabytes,
        GeoDeskTile tile, CancellationToken selection, TileJob job)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, selection);
        var token = lifetime.Token;
        using var queue = CancellationTokenSource.CreateLinkedTokenSource(token, job.Obsolete.Token);
        await _jobs.WaitAsync(tile, queue.Token).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref job.Started, true);
            queue.Token.ThrowIfCancellationRequested();
            string file = Path.Combine(root, key + ".mvt");
            if (diskMegabytes > 0)
            {
                try
                {
                    if (IsOwnedDirectory(root) && File.Exists(file) &&
                        new FileInfo(file) is { Length: <= 16 * 1024 * 1024, Attributes: var attributes } &&
                        (attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        var cached = await File.ReadAllBytesAsync(file, token).ConfigureAwait(false);
                        try { File.SetLastAccessTimeUtc(file, DateTime.UtcNow); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                        Interlocked.Increment(ref _diskHits);
                        Remember(key, cached);
                        return cached;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { warning?.Invoke("GOL 瓦片缓存暂不可读，正在重新生成。"); }
            }

            var queryTime = Stopwatch.StartNew();
            var bounds = tile.Bounds;
            var inputs = new List<GeoDeskMvtInput>();
            var failures = new List<IOException>();
            var usedSources = 0;
            var coverageComplete = true;
            foreach (var source in snapshot.Sources)
            {
                if (source.Coverage is { } coverage &&
                    (coverage.East < bounds.West || coverage.West > bounds.East ||
                     coverage.North < bounds.South || coverage.South > bounds.North)) continue;
                var sourceInputs = new List<GeoDeskMvtInput>();
                try
                {
                    foreach (var (query, limit) in Queries(tile.Z))
                    {
                        token.ThrowIfCancellationRequested();
                        var result = await ReadTileQueryAsync(source, bounds, query, limit, token).ConfigureAwait(false);
                        sourceInputs.AddRange(result.Features.Select(feature => new GeoDeskMvtInput(source.Id, feature)));
                        if (result.Limited)
                        {
                            coverageComplete = false;
                            if (Interlocked.Increment(ref _limited) is 1 or 10 or 100)
                                warning?.Invoke($"矢量查询达到单瓦片要素预算。Z{tile.Z}，规则 {query}。");
                        }
                    }
                    inputs.AddRange(GeoDeskRouteFeatures.Expand(sourceInputs, token));
                    usedSources++;
                }
                catch (IOException error)
                {
                    failures.Add(error);
                }
            }
            if (failures.Count > 0 && usedSources == 0) throw failures[0];
            if (failures.Count > 0)
                Interlocked.Exchange(ref _lastPartialWarning, "部分 GOL 暂不可用，已显示可读取的数据源。" + failures[0].Message);
            else if (!coverageComplete)
                Interlocked.Exchange(ref _lastPartialWarning, $"Z{tile.Z} 的 GOL 瓦片仍有地物超出读取预算，已显示可读取的部分。");
            Interlocked.Add(ref _queryMs, queryTime.ElapsedMilliseconds);
            var encodeTime = Stopwatch.StartNew();
            var resultTile = GeoDeskMvtCodec.Encode(tile, inputs, token);
            Interlocked.Add(ref _encodeMs, encodeTime.ElapsedMilliseconds);
            Interlocked.Increment(ref _generated);
            if (resultTile.Invalid > 0) warning?.Invoke($"矢量瓦片有 {resultTile.Invalid} 个几何无法裁切。");
            token.ThrowIfCancellationRequested();
            if (failures.Count > 0 || !coverageComplete)
                return resultTile.Bytes; // Partial coverage must never persist as a valid cache entry.
            Remember(key, resultTile.Bytes);
            if (diskMegabytes > 0 && resultTile.Bytes.Length <= 16 * 1024 * 1024)
            {
                try
                {
                    Directory.CreateDirectory(root);
                    if (IsOwnedDirectory(root))
                    {
                        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            await File.WriteAllBytesAsync(temp, resultTile.Bytes, token).ConfigureAwait(false);
                            File.Move(temp, file, overwrite: true);
                        }
                        finally { if (File.Exists(temp)) File.Delete(temp); }
                        if (_generated % 24 == 1) Trim(root, diskMegabytes * 1024L * 1024);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { warning?.Invoke("GOL 瓦片磁盘缓存暂不可写。"); }
            }
            return resultTile.Bytes;
        }
        finally { _jobs.Release(); }
    }

    private async Task<GeoDeskQueryResult> ReadTileQueryAsync(
        PbfMapSource source, VectorCoverage bounds, string query, int limit, CancellationToken token)
    {
        var overview = await worker.QueryAsync(source, bounds, query, limit, token).ConfigureAwait(false);
        if (!overview.Limited) return overview;

        // Split the entire buffered extent so that recovery also covers tile seams.
        // The encoder retains the original tile's projection and style zoom.
        var features = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        const int recoveredFeatureLimit = 160_000;
        void Add(GeoDeskQueryResult result)
        {
            foreach (var feature in result.Features)
            {
                if (features.Count == recoveredFeatureLimit) break;
                features.TryAdd(feature.GetProperty("id").GetString()!, feature);
            }
        }

        Add(overview);
        bool limited = false;
        // The native worker also caps response bytes, independent of the feature
        // count, so allow dense regions to subdivide again when either cap hits.
        var childLimit = Math.Clamp(limit * 2, 2000, 40_000);
        async Task ReadChildrenAsync(VectorCoverage parent, int depth)
        {
            var lon = (parent.West + parent.East) / 2;
            var lat = (parent.South + parent.North) / 2;
            VectorCoverage[] children =
            [
                new(parent.West, parent.South, lon, lat),
                new(lon, parent.South, parent.East, lat),
                new(parent.West, lat, lon, parent.North),
                new(lon, lat, parent.East, parent.North)
            ];
            foreach (var child in children)
            {
                if (features.Count == recoveredFeatureLimit)
                {
                    limited = true;
                    return;
                }
                if (source.Coverage is { } coverage &&
                    (coverage.East < child.West || coverage.West > child.East ||
                     coverage.North < child.South || coverage.South > child.North)) continue;
                var result = await worker.QueryAsync(source, child, query, childLimit, token).ConfigureAwait(false);
                Add(result);
                if (!result.Limited) continue;
                if (depth == 1) limited = true;
                else await ReadChildrenAsync(child, depth - 1).ConfigureAwait(false);
            }
        }

        await ReadChildrenAsync(bounds, depth: 3).ConfigureAwait(false);
        return new GeoDeskQueryResult(features.Values.ToArray(), limited || features.Count == recoveredFeatureLimit);
    }

    private void Remember(string key, byte[] bytes)
    {
        lock (_sync)
        {
            if (_memory.ContainsKey(key) || bytes.LongLength > MemoryBudget) return;
            _memory.Add(key, _lru.AddFirst((key, bytes)));
            _memoryBytes += bytes.LongLength;
            while (_memoryBytes > MemoryBudget || _memory.Count > 512)
            {
                var item = _lru.Last!.Value;
                _lru.RemoveLast();
                _memory.Remove(item.Key);
                _memoryBytes -= item.Bytes.LongLength;
            }
        }
    }

    private static bool IsOwnedDirectory(string root) => Directory.Exists(root) &&
        (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0;

    private static void Trim(string root, long budget)
    {
        var files = new DirectoryInfo(root).EnumerateFiles("*.mvt")
            .Where(file => file.Name.Length > 64 && file.Name[64] == '-' &&
                file.Name.Take(64).All(Uri.IsHexDigit) && (file.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderBy(file => file.LastAccessTimeUtc).ToArray();
        long size = files.Sum(file => file.Length);
        foreach (var file in files)
        {
            if (size <= budget) break;
            long length = file.Length;
            file.Delete();
            size -= length;
        }
    }

    private static IEnumerable<(string Query, int Limit)> Queries(int z)
    {
        // Z14 is overzoomed by the client. Include later-appearing data in that
        // tile and let the common style gate it at the real camera zoom.
        var queryZoom = z >= 14 ? 22 : z;
        var roads = LocusMapDisplayProfile.Query("w", false, queryZoom,
            key => key is "highway" or "railway" or "tracknet");
        if (roads.Length > 0) yield return (roads, 14000);
        var waterLines = LocusMapDisplayProfile.Query("w", false, queryZoom, key => key == "waterway");
        if (waterLines.Length > 0) yield return (waterLines, 4500);
        var areas = LocusMapDisplayProfile.Query("a", false, queryZoom,
            key => key is "natural" or "landuse" or "landcover" or "leisure" or "water" or "waterway");
        if (areas.Length > 0) yield return (areas, 10000);
        var places = LocusMapDisplayProfile.Query("n", true, queryZoom, key => key == "place");
        if (places.Length > 0) yield return (places, 5500);
        var poi = LocusMapDisplayProfile.Query("n", true, queryZoom,
            key => key is not ("place" or "boundary" or "admin_level"));
        if (poi.Length > 0) yield return (poi, 5500);
        var buildings = LocusMapDisplayProfile.Query("a", false, queryZoom, key => key is "building" or "building:part");
        if (buildings.Length > 0) yield return (buildings, 13000);
        var symbolAreas = LocusMapDisplayProfile.Query("a", false, queryZoom, LocusMapDisplayProfile.IsSymbolWayKey);
        if (symbolAreas.Length > 0) yield return (symbolAreas, 5500);
        var symbolWays = LocusMapDisplayProfile.Query("w", false, queryZoom,
            key => key == "natural" || LocusMapDisplayProfile.IsSymbolWayKey(key));
        if (symbolWays.Length > 0) yield return (symbolWays, 5500);
        if (queryZoom >= 12)
        {
            yield return (queryZoom >= 14 ? "w[natural=arete,earth_bank]" : "w[natural=arete]", 1500);
            yield return ("w[contour_ext],w[contour]", 5500);
        }
        if (z >= 10)
            yield return ("r[route=hiking,foot,walking],w[route=hiking,foot,walking],w[route_hiking=yes]", 5000);
        if (z >= 11)
        {
            yield return ("r[route=bicycle,mtb,ferry,horse,piste,ski]", 1800);
            yield return ("a[boundary=protected_area,national_park],r[boundary=protected_area,national_park]", 800);
            // Some mixed member relations are indexed as relations, even when
            // their returned geometry contains a drawable polygon.
            var areaRelations = LocusMapDisplayProfile.Query("r", false, queryZoom,
                key => key is "natural" or "landuse" or "landcover" or "leisure" or "water" or
                    "waterway" or "building" or "building:part" || LocusMapDisplayProfile.IsSymbolWayKey(key),
                "[type=multipolygon]");
            if (areaRelations.Length > 0) yield return (areaRelations, 1200);
        }
        if (z >= LocusMapDisplayProfile.ProvinceMinimumZoom)
        {
            foreach (var (minimumZoom, levels) in new[]
            {
                (LocusMapDisplayProfile.ProvinceMinimumZoom, "1,2,3,4"),
                (LocusMapDisplayProfile.CityMinimumZoom, "5"),
                (LocusMapDisplayProfile.CountyMinimumZoom, "6,7"),
                (LocusMapDisplayProfile.TownMinimumZoom, "8,9"),
                (LocusMapDisplayProfile.VillageMinimumZoom, "10")
            })
            {
                if (queryZoom < minimumZoom) continue;
                var filter = $"[boundary=administrative][admin_level={levels}]";
                yield return ($"a{filter},r{filter}", 1600);
                yield return ($"w{filter}", 5000);
            }
        }
    }
    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        Task<byte[]>[] jobs;
        lock (_sync) { _selection.Cancel(); jobs = _pending.Values.Select(job => job.Task).ToArray(); }
        try { await Task.WhenAll(jobs).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ArgumentException) { }
        await worker.DisposeAsync().ConfigureAwait(false);
        _selection.Dispose();
        _shutdown.Dispose();
    }

    public static string CacheDirectory(PbfMapSource source, string? parent)
    {
        var folder = string.IsNullOrWhiteSpace(parent)
            ? Path.GetDirectoryName(Path.GetFullPath(source.DatabasePath!))!
            : Path.GetFullPath(parent);
        return Path.Combine(folder, "GeoDeskMvtCache-v1-" + source.Id.ToString("N"));
    }

    private sealed record Snapshot(string Revision, PbfMapSource[] Sources);
    private sealed class TileJob(VectorCoverage bounds, PbfMapSource[] sources)
    {
        public VectorCoverage Bounds { get; } = bounds;
        public PbfMapSource[] Sources { get; } = sources;
        public CancellationTokenSource Obsolete { get; } = new();
        public Task<byte[]> Task { get; set; } = null!;
        public bool Started;
    }
}
