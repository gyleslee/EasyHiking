using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Maps.Themes;

namespace HikingGuide.Infrastructure.Maps.Mapsforge;

public sealed class MapsforgeVectorTiles : IAsyncDisposable
{
    private const int MaxCacheEntries = 192;
    private const int MaxTileBytes = 16 * 1024 * 1024;
    private const long MemoryBudget = 48L * 1024 * 1024;
    private readonly MapsforgeCatalog catalog;
    private readonly MapsforgeQueryWorker worker;
    private readonly string disk;
    private readonly object sync = new();
    private readonly OfflineTilePriorityQueue queue = new(2);
    private CancellationTokenSource selection = new();
    private Dictionary<Guid, Snapshot> active = [];
    private readonly Dictionary<string, PendingTile> requests = [];
    private readonly Dictionary<string, byte[]> memory = [];
    private readonly LinkedList<string> lru = [];
    private readonly Dictionary<(Guid FileId, string Fingerprint, int X, int Y), MapsforgeFeature[]> routeOverview = [];
    private readonly Channel<DiskWrite> diskQueue = Channel.CreateBounded<DiskWrite>(new BoundedChannelOptions(8)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true
    });
    private readonly Task diskWriter;
    private long memoryBytes;
    private int diskMb = 512;
    private long diskWrites;
    private long generated, memoryHits, diskHits, combinedRequests, obsoleteTiles, queryTicks, encodeTicks;
    public object Metrics => new
    {
        Generated = Interlocked.Read(ref generated), MemoryHits = Interlocked.Read(ref memoryHits),
        DiskHits = Interlocked.Read(ref diskHits), Coalesced = Interlocked.Read(ref combinedRequests),
        ObsoleteQueuedTiles = Interlocked.Read(ref obsoleteTiles),
        QueryMilliseconds = TimeSpan.FromTicks(Interlocked.Read(ref queryTicks)).TotalMilliseconds,
        EncodeMilliseconds = TimeSpan.FromTicks(Interlocked.Read(ref encodeTicks)).TotalMilliseconds,
        Worker = worker.Metrics
    };

    public void SetRenderFocus(double longitude, double latitude) => queue.SetFocus(longitude, latitude);

    public void SetViewport(double west, double south, double east, double north)
    {
        if (!double.IsFinite(west) || !double.IsFinite(south) || !double.IsFinite(east) ||
            !double.IsFinite(north) || south > north || east < west || east - west >= 360) return;
        lock (sync)
        {
            foreach (var (key, request) in requests)
            {
                if (request.Obsolete.IsCancellationRequested || Volatile.Read(ref request.Started)) continue;
                var bounds = request.Tile.Bounds;
                double width = bounds.East - bounds.West, height = bounds.North - bounds.South;
                double wrap = 360 * Math.Round((west + east - bounds.West - bounds.East) / 720);
                if (bounds.East + width + wrap >= west && bounds.West - width + wrap <= east &&
                    bounds.North + height >= south && bounds.South - height <= north) continue;
                request.Obsolete.Cancel();
                Interlocked.Increment(ref obsoleteTiles);
            }
        }
    }

    public MapsforgeVectorTiles(MapsforgeCatalog catalog, string dataRoot, string javaPath, string workerDirectory)
    {
        this.catalog = catalog;
        disk = Path.Combine(dataRoot, "MapsforgeMvtCache-v1");
        worker = new(javaPath, workerDirectory);
        diskWriter = Task.Run(WriteDiskQueueAsync);
    }

    public Task ReleaseWorkerAsync() => worker.ReleaseIdleAsync(() => true);

    public IReadOnlyDictionary<Guid, string> Configure(IEnumerable<Guid> identifiers, int capacityMb = 512)
    {
        var ids = identifiers.ToHashSet();
        var inventory = ids.Count == 0 ? new MapsforgeManifest([], []) : catalog.Read();
        var singles = inventory.Files.Where(file => ids.Contains(file.Id) && file.Enabled && IsCurrent(file))
            .Select(file => new MapsforgeCombination(file.Id, file.Name, MapsforgeOverlap.PrioritySupplement,
                [new(file.Id, "", true, 0, MapsforgePurpose.BaseMap, [])]) { ShowContours = true });
        var next = inventory.Combinations.Where(item => ids.Contains(item.Id)).Concat(singles).ToDictionary(item => item.Id, item =>
        {
            var members = item.Members.OrderByDescending(member => member.Priority)
                .Join(inventory.Files, member => member.FileId, file => file.Id, (member, file) => new Entry(member, file)).ToArray();
            var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Version = 17, item.Id, item.Overlap, item.ShowContours, item.CategoryFilter,
                Files = members.Select(entry => new { entry.Member, entry.File.Enabled, entry.File.Fingerprint })
            }))).ToLowerInvariant();
            return new Snapshot(item, members, revision);
        });
        lock (sync)
        {
            if (active.Count != next.Count || next.Any(pair => active.GetValueOrDefault(pair.Key)?.Revision != pair.Value.Revision))
            {
                routeOverview.Clear();
                selection.Cancel();
                selection.Dispose();
                selection = new();
                if (next.Count == 0) _ = Task.Run(() => worker.ReleaseIdleAsync(() =>
                {
                    lock (sync) return active.Count == 0;
                }));
            }
            active = next;
            diskMb = Math.Clamp(capacityMb, 0, 16_384);
            return active.ToDictionary(pair => pair.Key, pair => pair.Value.Revision);
        }
    }

    public Task<byte[]> GetAsync(Guid id, string revision, GeoDeskTile tile)
    {
        if (!tile.IsMapsforgeValid) throw new ArgumentException("MAP 瓦片坐标无效。");
        lock (sync)
        {
            if (active.GetValueOrDefault(id) is not { } snapshot || snapshot.Revision != revision)
                throw new ArgumentException("MAP 地图组合已停用或更新。");
            var bounds = tile.Bounds;
            var files = snapshot.Members.Where(entry => entry.Member.Enabled && entry.File.Enabled &&
                Overlaps(bounds, entry.File.Header.Coverage)).ToArray();
            if (files.Any(entry => !IsCurrent(entry.File)))
                throw new IOException("MAP 文件已移动、丢失或变化，请重新验证挂载文件。");
            var key = $"{revision}-{tile.Z}-{tile.X}-{tile.Y}";
            if (memory.TryGetValue(key, out var bytes))
            {
                Interlocked.Increment(ref memoryHits);
                lru.Remove(key);
                lru.AddFirst(key);
                return Task.FromResult(bytes);
            }
            if (requests.TryGetValue(key, out var pending) && !pending.Obsolete.IsCancellationRequested)
            {
                Interlocked.Increment(ref combinedRequests);
                return pending.Task;
            }
            if (requests.Count >= 80) throw new IOException("MAP 瓦片请求过多，请稍后重试。");
            var token = selection.Token;
            int limit = diskMb;
            var request = new PendingTile(tile);
            var task = Task.Run(() => GenerateAsync(snapshot, files, request, key, limit, token));
            request.Task = task;
            requests[key] = request;
            _ = task.ContinueWith(result =>
            {
                _ = result.Exception;
                lock (sync)
                {
                    if (requests.GetValueOrDefault(key) == request) requests.Remove(key);
                    request.Obsolete.Dispose();
                }
            }, TaskScheduler.Default);
            return task;
        }
    }

    private async Task<byte[]> GenerateAsync(Snapshot snapshot, Entry[] entries, PendingTile request, string key, int limit, CancellationToken token)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token, request.Obsolete.Token);
        await queue.WaitAsync(request.Tile, waiting.Token).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref request.Started, true);
            waiting.Token.ThrowIfCancellationRequested();
            var tile = request.Tile;
            var destination = Path.Combine(disk, key + ".tile");
            if (limit > 0 && ReadCached(destination) is { } cached)
            {
                Interlocked.Increment(ref diskHits);
                Remember(key, cached);
                return cached;
            }
            var inputs = new List<GeoDeskMvtInput>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long vertices = 0;
            bool detailCoverageComplete = true;
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var all = await worker.QueryAsync(entry.File, tile.Z, tile.X, tile.Y, token).ConfigureAwait(false);
                var features = all.Select(feature => (Feature: feature, Layer: (string?)null));
                if (tile.Z > 12 && !all.Any(feature => !feature.IsPoint && MapsforgeTileFeatures.IsHikingRoute(feature.Tags)))
                {
                    var overview = await ReadRouteOverviewAsync(entry.File, tile, token).ConfigureAwait(false);
                    features = features.Concat(overview.Select(feature => (Feature: feature, Layer: (string?)"routes")));
                }
                var detailZoom = tile.Z switch
                {
                    LocusMapDisplayProfile.ProvinceMinimumZoom or LocusMapDisplayProfile.CityMinimumZoom => 6,
                    LocusMapDisplayProfile.CountyMinimumZoom or LocusMapDisplayProfile.TownMinimumZoom => 8,
                    LocusMapDisplayProfile.PathMinimumZoom => 13,
                    _ => tile.Z
                };
                if (detailZoom > tile.Z)
                {
                    // Read only classes the default theme shows before older MAP files store them.
                    var scale = 1 << (detailZoom - tile.Z);
                    for (int dy = 0; dy < scale; dy++)
                    for (int dx = 0; dx < scale; dx++)
                    {
                        var detailTile = new GeoDeskTile(detailZoom, tile.X * scale + dx, tile.Y * scale + dy);
                        if (!Overlaps(detailTile.Bounds, entry.File.Header.Coverage)) continue;
                        try
                        {
                            var detail = await worker.QueryAsync(entry.File, detailTile.Z, detailTile.X, detailTile.Y, token)
                                .ConfigureAwait(false);
                            features = features.Concat(detail.Select(feature => (Feature: feature,
                                    Layer: EarlierDetailLayer(feature, tile.Z)))
                                .Where(item => item.Layer is not null));
                        }
                        catch (IOException)
                        {
                            detailCoverageComplete = false;
                        }
                    }
                }
                foreach (var (feature, layer) in features)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var value in MapsforgeTileFeatures.ToInputs(feature, entry.Member, snapshot.Combination, entry.File.Id, tile))
                    {
                        if (layer is not null && value.MapsforgeLayer != layer) continue;
                        vertices += value.PreparedGeometry?.NumPoints ?? 0;
                        if (inputs.Count >= 200_000 || vertices > 4_000_000)
                            throw new IOException("组合瓦片超出要素预算，请放大地图或临时停用成员。");
                        inputs.Add(value);
                    }
                }
            }
            if (entries.Any(entry => !IsCurrent(entry.File))) throw new IOException("生成瓦片期间 MAP 文件发生变化。");
            Interlocked.Add(ref queryTicks, clock.Elapsed.Ticks);
            clock.Restart();
            var result = GeoDeskMvtCodec.Encode(tile, inputs, token, mapsforge: true);
            Interlocked.Add(ref encodeTicks, clock.Elapsed.Ticks);
            Interlocked.Increment(ref generated);
            if (result.Bytes.Length > MaxTileBytes) throw new IOException("地图瓦片超过输出上限，请放大地图。");
            if (result.Invalid == 0 && detailCoverageComplete)
            {
                Remember(key, result.Bytes);
                if (limit > 0) diskQueue.Writer.TryWrite(new(destination, result.Bytes, limit));
            }
            return result.Bytes;
        }
        finally { queue.Release(); }
    }

    private static string? EarlierDetailLayer(MapsforgeFeature feature, int zoom)
    {
        if (zoom == LocusMapDisplayProfile.PathMinimumZoom)
            return !feature.IsPoint && feature.Tags.GetValueOrDefault("highway") == "path" &&
                !MapsforgeTileFeatures.IsHikingRoute(feature.Tags) ? "roads" : null;
        if (feature.IsPoint)
            return zoom == LocusMapDisplayProfile.CityMinimumZoom && MapsforgeTileFeatures.IsPrefecturePoint(feature)
                ? "city_admin_labels" : null;
        if (feature.Tags.GetValueOrDefault("boundary") != "administrative") return null;
        return feature.Tags.GetValueOrDefault("admin_level") switch
        {
            "4" when zoom < 6 => "boundaries",
            "5" when zoom == LocusMapDisplayProfile.CityMinimumZoom => "boundaries",
            "6" or "7" when zoom >= LocusMapDisplayProfile.CountyMinimumZoom => "boundaries",
            "8" or "9" when zoom == LocusMapDisplayProfile.TownMinimumZoom => "boundaries",
            _ => null
        };
    }

    private async Task WriteDiskQueueAsync()
    {
        await foreach (var pending in diskQueue.Reader.ReadAllAsync().ConfigureAwait(false))
            await WriteCachedAsync(pending).ConfigureAwait(false);
    }

    private static bool Overlaps(Application.Maps.VectorCoverage a, Application.Maps.VectorCoverage b) =>
        a.West <= b.East && a.East >= b.West && a.South <= b.North && a.North >= b.South;

    private static bool IsCurrent(MapsforgeFile entry)
    {
        var file = new FileInfo(entry.Path);
        return file.Exists && file.Length == entry.Length && file.LastWriteTimeUtc == entry.LastWriteUtc;
    }

    private void Remember(string key, byte[] value)
    {
        lock (sync)
        {
            if (memory.TryAdd(key, value))
            {
                lru.AddFirst(key);
                memoryBytes += value.Length;
            }
            while ((memory.Count > MaxCacheEntries || memoryBytes > MemoryBudget) && lru.Last is { } oldest)
            {
                memoryBytes -= memory[oldest.Value].Length;
                memory.Remove(oldest.Value);
                lru.RemoveLast();
            }
        }
    }

    private byte[]? ReadCached(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length is < 32 or > (MaxTileBytes + 32)) return null;
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 32 || !bytes.AsSpan(0, 32).SequenceEqual(SHA256.HashData(bytes.AsSpan(32)))) return null;
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return bytes[32..];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task WriteCachedAsync(DiskWrite request)
    {
        var (path, value, limit) = request;
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(disk);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(SHA256.HashData(value)).ConfigureAwait(false);
                await stream.WriteAsync(value).ConfigureAwait(false);
            }
            File.Move(temporary, path, true);
            long total = 0;
            if ((Interlocked.Increment(ref diskWrites) & 31) != 1) return;
            foreach (var file in new DirectoryInfo(disk).EnumerateFiles("*.tile").OrderByDescending(file => file.LastWriteTimeUtc))
            {
                total += file.Length;
                if (total > limit * 1024L * 1024L) file.Delete();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<MapsforgeFeature[]> ReadRouteOverviewAsync(MapsforgeFile file, GeoDeskTile tile, CancellationToken token)
    {
        const int overviewZoom = 12;
        var shift = tile.Z - overviewZoom;
        var key = (file.Id, file.Fingerprint, X: tile.X >> shift, Y: tile.Y >> shift);
        lock (sync)
            if (routeOverview.TryGetValue(key, out var cached)) return cached;

        // MAP subfiles can omit the route tag at a higher zoom. In that case the
        // overview contributes only hiking geometry, which is clipped to the target tile.
        var overview = await worker.QueryAsync(file, overviewZoom, key.X, key.Y, token).ConfigureAwait(false);
        var routes = overview.Where(feature => !feature.IsPoint && MapsforgeTileFeatures.IsHikingRoute(feature.Tags)).ToArray();
        if (routes.Sum(feature => feature.Parts.Sum(part => (long)part.Length)) <= 60_000)
        {
            lock (sync)
            {
                if (routeOverview.Count >= 32) routeOverview.Remove(routeOverview.Keys.First());
                routeOverview[key] = routes;
            }
        }
        return routes;
    }
    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        lock (sync)
        {
            selection.Cancel();
            active.Clear();
            pending = requests.Values.Select(request => request.Task).ToArray();
        }
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch (Exception) when (pending.All(task => task.IsCompleted)) { }
        diskQueue.Writer.TryComplete();
        await diskWriter.ConfigureAwait(false);
        await worker.DisposeAsync().ConfigureAwait(false);
        selection.Dispose();
    }

    private sealed record Entry(MapsforgeMember Member, MapsforgeFile File);
    private sealed record DiskWrite(string Path, byte[] Value, int Limit);
    private sealed record Snapshot(MapsforgeCombination Combination, Entry[] Members, string Revision);
    private sealed class PendingTile(GeoDeskTile tile)
    {
        public GeoDeskTile Tile { get; } = tile;
        public CancellationTokenSource Obsolete { get; } = new();
        public Task<byte[]> Task { get; set; } = null!;
        public bool Started;
    }
}
