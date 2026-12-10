using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Geometry;
using Microsoft.Data.Sqlite;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public sealed record HikingRouteSummary(long Id, string Name, string Type, string? Reference, string? Network,
    bool Named, bool Incomplete, double Length, Guid SourceId, string? DataDate, string State,
    Dictionary<string, string> Tags, HikingRouteRegionPath[] Regions, string GeometryKey, Guid[] Sources, bool SourceConflict)
{
    public string Label => Name + (Regions.Select(path => path.Country?.Id).OfType<long>().Distinct().Skip(1).Any() ? " · 跨国" :
        Regions.Select(path => path.Province?.Id).OfType<long>().Distinct().Skip(1).Any() ? " · 跨省" :
        Regions.Select(path => path.City?.Id).OfType<long>().Distinct().Skip(1).Any() ? " · 跨市" : "");
}

public sealed record HikingRouteBuildStatus(Guid SourceId, string Status, int Count = 0, bool Running = false,
    long ElapsedMilliseconds = 0, long WorkingSetBytes = 0);

public sealed class HikingRouteIndex
{
    public const string MissingIndexStatus = "尚未建立索引";
    public const string SourceChangedStatus = "GOL 已更换，索引待更新";
    public const string RegionRulesChangedStatus = "地区归类规则已更新，索引待更新";
    private const string RegionRulesVersion = "routes-5";
    private static readonly ConcurrentDictionary<string, HikingRouteIndex> Instances = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim BuildGate = new(1);
    private readonly ConcurrentDictionary<Guid, BuildRequest> _requests = new();
    private readonly ConcurrentDictionary<Guid, byte> _removed = new();
    private readonly ConcurrentDictionary<Guid, HikingRouteBuildStatus> _statuses = new();
    private readonly string _database;
    private readonly string _worker;
    private readonly object _schemaLock = new();
    private bool _schemaReady;

    public static HikingRouteIndex ForDataDirectory(string path) =>
        Instances.GetOrAdd(Path.GetFullPath(path), root =>
            new(Path.Combine(root, "osm-hiking-routes.sqlite"), GeoDeskQueryWorker.DefaultExecutable));

    public HikingRouteIndex(string database, string worker)
    {
        _database = Path.GetFullPath(database);
        _worker = worker;
    }

    public event EventHandler? Changed;

    public HikingRouteBuildStatus Status(PbfMapSource source)
    {
        if (_statuses.TryGetValue(source.Id, out var status)) return status;
        if (!File.Exists(source.DatabasePath)) return new(source.Id, "GOL 文件不可用");
        if (!File.Exists(_database)) return new(source.Id, MissingIndexStatus);
        using var connection = Open();
        using var command = Command(connection, null, "SELECT stamp, count, elapsed, memory, fingerprint FROM source WHERE id = $id", ("$id", source.Id.ToString()));
        using var row = command.ExecuteReader();
        if (!row.Read()) return new(source.Id, MissingIndexStatus);
        int count = row.GetInt32(1);
        var file = new FileInfo(source.DatabasePath!);
        string storedStamp = row.GetString(0);
        string? stale;
        try
        {
            string fileStamp = FileStamp(file);
            stale = (storedStamp == fileStamp || storedStamp.StartsWith(fileStamp + ":", StringComparison.Ordinal)) &&
                     row.GetString(4) == FileFingerprint(file)
                ? storedStamp == Stamp(file) ? null : RegionRulesChangedStatus
                : SourceChangedStatus;
        }
        catch (IOException) { return new(source.Id, "暂时无法核对 GOL 文件"); }
        catch (UnauthorizedAccessException) { return new(source.Id, "暂时无法核对 GOL 文件"); }
        return new(source.Id, stale ?? (count == 0 ? "未发现徒步路线" : $"已索引 {count:N0} 条"),
            count, false, row.GetInt64(2), row.GetInt64(3));
    }

    private sealed class BuildRequest
    {
        internal CancellationTokenSource Cancellation { get; } = new();
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Queue(PbfMapSource source)
    {
        if (!File.Exists(source.DatabasePath) || _removed.ContainsKey(source.Id)) return;
        var request = new BuildRequest();
        if (!_requests.TryAdd(source.Id, request)) { request.Cancellation.Dispose(); return; }
        if (_removed.ContainsKey(source.Id)) Cancel(source.Id);
        Set(new(source.Id, "等待提取徒步路线", Running: true));
        _ = Task.Run(async () =>
        {
            try { await BuildAsync(source, request.Cancellation.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { Set(new(source.Id, "已取消，保留原索引")); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or ArgumentException or
                InvalidOperationException or JsonException or System.ComponentModel.Win32Exception or NetTopologySuite.Geometries.TopologyException)
            { Set(new(source.Id, "路线索引失败：" + error.Message)); }
            finally
            {
                _requests.TryRemove(source.Id, out _);
                request.Cancellation.Dispose();
                request.Completion.TrySetResult();
                SourcesChanged();
            }
        });
    }

    public void Cancel(Guid id)
    {
        if (_requests.TryGetValue(id, out var request))
            try { request.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void SourcesChanged() => Changed?.Invoke(this, EventArgs.Empty);

    internal async Task ForgetSourceAsync(Guid id)
    {
        _removed.TryAdd(id, 0);
        if (_requests.TryGetValue(id, out var request))
        {
            Cancel(id);
            await request.Completion.Task.ConfigureAwait(false);
        }

        _statuses.TryRemove(id, out _);
        SourcesChanged();
        await BuildGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!File.Exists(_database)) return;
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            Execute(connection, transaction, "DELETE FROM route_source WHERE source = $source", ("$source", id.ToString()));
            Execute(connection, transaction, "DELETE FROM source WHERE id = $source", ("$source", id.ToString()));
            RemoveUnreferenced(connection, transaction);
            transaction.Commit();
        }
        finally { BuildGate.Release(); }
    }

    private void Set(HikingRouteBuildStatus status)
    {
        _statuses[status.SourceId] = status;
        SourcesChanged();
    }

    public async Task<HikingRouteBuildStatus> BuildAsync(PbfMapSource source, CancellationToken token = default)
    {
        await BuildGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var stopwatch = Stopwatch.StartNew();
            using var process = Process.GetCurrentProcess();
            var file = new FileInfo(source.DatabasePath ?? throw new IOException("GOL 尚未构建。"));
            string stamp = Stamp(file);
            var fingerprint = FileFingerprint(file);
            // The worker and FileShare.Read keep the registered file stable; the
            // commit rechecks its identity before replacing this source's rows.
            await using var worker = new GeoDeskQueryWorker(_worker);
            var extent = source.Coverage ?? new VectorCoverage(-180, -85.051128, 180, 85.051128);
            Set(new(source.Id, "正在读取行政边界", Running: true));
            var boundaries = new List<HikingRouteBoundary>();
            void AcceptBoundary(JsonElement feature)
            {
                var boundary = HikingRouteRegions.Read(feature);
                if (boundary is not null) boundaries.Add(boundary);
            }
            await Scan(worker, source, extent, "a[boundary=administrative][admin_level=2,3,4,5]", false, AcceptBoundary, token,
                scanned => Set(new(source.Id, $"正在读取行政边界 · 已查询 {scanned:N0} 个分区", Running: true)))
                .ConfigureAwait(false);
            Set(new(source.Id, "正在整理行政边界", Running: true));
            HikingRouteRegions.AddBoundaryFallbacks(boundaries, extent);
            var lowerLevelRegions = boundaries.Where(region => region.Area is not null && region.Level is 2 or 4 &&
                    (region.Level == 2 || region.CountryCode is not null) &&
                    HikingRouteRegions.CityLevel(region.CountryCode) > 5).GroupBy(region => region.CountryCode).ToArray();
            var alreadyRead = new HashSet<long>(boundaries.Select(boundary => boundary.Region.Id));
            foreach (var region in lowerLevelRegions)
            {
                var env = new NetTopologySuite.Geometries.Envelope();
                foreach (var boundary in region) env.ExpandToInclude(boundary.Area!.EnvelopeInternal);
                var area = new VectorCoverage(Math.Max(extent.West, env.MinX), Math.Max(extent.South, env.MinY),
                    Math.Min(extent.East, env.MaxX), Math.Min(extent.North, env.MaxY));
                if (area.West >= area.East || area.South >= area.North) continue;
                Set(new(source.Id, $"正在补充市级边界 · {region.Key ?? "未标明国家代码"}", Running: true));
                await Scan(worker, source, area, $"a[boundary=administrative][admin_level={HikingRouteRegions.CityLevel(region.Key)}]",
                    false, feature =>
                    {
                        if (HikingRouteRegions.Read(feature) is { } boundary && alreadyRead.Add(boundary.Region.Id)) boundaries.Add(boundary);
                    }, token).ConfigureAwait(false);
            }
            var classifier = new HikingRouteRegions(boundaries);
            if (source.SourcePath is not null)
                Set(new(source.Id, "正在核对原始 PBF 成员", Running: true));
            var raw = await HikingRoutePbfMetadata.ReadAsync(source.SourcePath, source.SourceFingerprint, token).ConfigureAwait(false);
            Set(new(source.Id, "正在提取徒步路线及成员", Running: true));
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            Execute(connection, transaction, "DELETE FROM route_source WHERE source = $source", ("$source", source.Id.ToString()));
            int count = 0;
            var walkingTypes = new Dictionary<long, string>();
            await Scan(worker, source, extent, "r[type=route,superroute][route=hiking,foot]", true, feature =>
            {
                long id = feature.GetProperty("id").GetInt64();
                string type = feature.GetProperty("properties").GetProperty("route").GetString()!;
                walkingTypes[id] = type;
                AcceptRoute(feature, type, infer: false);
            }, token).ConfigureAwait(false);
            await Scan(worker, source, extent, "r[type=superroute][!route]", true, feature =>
                AcceptRoute(feature, null, infer: true), token).ConfigureAwait(false);

            void AcceptRoute(JsonElement feature, string? type, bool infer)
            {
                long id = feature.GetProperty("id").GetInt64();
                var tags = HikingRouteGeometryBuilder.ReadTags(feature.GetProperty("properties"));
                var members = HikingRouteGeometryBuilder.ReadMembers(feature.GetProperty("members"));
                var original = raw.Relations.GetValueOrDefault(id);
                if (original is not null) members = HikingRoutePbfMetadata.Restore(id, members, raw.Relations);
                if (infer)
                {
                    (type, members) = HikingRouteGeometryBuilder.InferWalkingMembers(members, walkingTypes);
                    if (type is null) return;
                }
                var geometry = HikingRouteGeometryBuilder.BuildForIndex(members, feature.GetProperty("incomplete").GetBoolean());
                if (infer && geometry.Parts.Length == 0) return;
                var regions = classifier.Identify(geometry);
                string? named = HikingRouteRegions.ChooseName(tags);
                var reference = tags.GetValueOrDefault("ref");
                string name = named ?? reference ?? $"未命名徒步路线 R{id}";
                var state = geometry.State + (original is null ? " · GOL 成员，原始顺序及缺失情况未经 PBF 核对" : " · PBF 成员顺序已核对");
                var length = geometry.Parts.Sum(part => part.Length);
                var coordinates = geometry.Parts.SelectMany(part => part.Segments).SelectMany(segment => segment).ToArray();
                VectorCoverage? bounds = coordinates.Length == 0 ? null : new(coordinates.Min(point => point.Longitude),
                    coordinates.Min(point => point.Latitude), coordinates.Max(point => point.Longitude), coordinates.Max(point => point.Latitude));
                var packed = JsonSerializer.SerializeToUtf8Bytes(new StoredGeometry(members, geometry));
                string digest = Convert.ToHexString(SHA256.HashData(packed));
                Execute(connection, transaction, "INSERT OR IGNORE INTO geometry(id, data) VALUES($id, $data)",
                    ("$id", digest), ("$data", Compress(packed)));
                Execute(connection, transaction, "INSERT OR IGNORE INTO route(id) VALUES($id)", ("$id", id));
                var summary = new HikingRouteSummary(id, name, type!, reference,
                    tags.GetValueOrDefault("network"), named is not null, geometry.MissingMembers, length,
                    source.Id, original?.Timestamp ?? raw.Timestamp, state, tags, regions, digest, [], false);
                Execute(connection, transaction, """
                    INSERT INTO route_source(source, route, geometry, complete, confirmed, length, version, data_date, bounds, summary)
                    VALUES($source, $route, $g, $complete, $confirmed, $length, $version, $date, $bounds, $summary)
                    """, ("$source", source.Id.ToString()), ("$route", id), ("$g", digest),
                    ("$complete", geometry.MissingMembers ? 0 : 1), ("$confirmed", original is not null ? 1 : 0),
                    ("$length", length), ("$version", original?.Version ?? 0), ("$date", summary.DataDate),
                    ("$bounds", bounds is null ? null : JsonSerializer.Serialize(bounds)), ("$summary", JsonSerializer.Serialize(summary)));
                count++;
                if (count % 25 == 0) Set(new(source.Id, $"正在建立路线目录 · {count:N0} 条", count, true));
            }
            token.ThrowIfCancellationRequested();
            file.Refresh();
            if (Stamp(file) != stamp || FileFingerprint(file) != fingerprint)
                throw new IOException("索引期间 GOL 文件已变化，请重试。");
            process.Refresh();
            var memory = process.WorkingSet64;
            Execute(connection, transaction, """
                INSERT INTO source(id,stamp,fingerprint,count,elapsed,memory) VALUES($id,$stamp,$fingerprint,$count,$elapsed,$memory)
                ON CONFLICT(id) DO UPDATE SET stamp=excluded.stamp,fingerprint=excluded.fingerprint,count=excluded.count,
                    elapsed=excluded.elapsed,memory=excluded.memory
                """, ("$id", source.Id.ToString()), ("$stamp", stamp), ("$fingerprint", fingerprint), ("$count", count),
                ("$elapsed", stopwatch.ElapsedMilliseconds), ("$memory", memory));
            RemoveUnreferenced(connection, transaction);
            transaction.Commit();
            var finished = new HikingRouteBuildStatus(source.Id, count == 0 ? "未发现徒步路线" : $"已索引 {count:N0} 条",
                count, false, stopwatch.ElapsedMilliseconds, memory);
            _statuses.TryRemove(source.Id, out _);
            SourcesChanged();
            return finished;
        }
        finally { BuildGate.Release(); }
    }

    public HikingRouteSummary[] Read(IReadOnlyList<PbfMapSource> available, CancellationToken token = default)
    {
        if (!File.Exists(_database)) return [];
        var priorities = available.Where(source => File.Exists(source.DatabasePath))
            .Select((source, index) => (source.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index);
        if (priorities.Count == 0) return [];
        using var connection = Open();
        using var command = Command(connection, null,
            "SELECT source, route, geometry, summary FROM route_source ORDER BY complete DESC, version DESC, data_date DESC, confirmed DESC, length DESC");
        using var reader = command.ExecuteReader();
        var rows = new Dictionary<long, List<HikingRouteSummary>>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParse(reader.GetString(0), out var source) || !priorities.ContainsKey(source)) continue;
            var row = JsonSerializer.Deserialize<HikingRouteSummary>(reader.GetString(3))!;
            if (!rows.TryGetValue(row.Id, out var options)) rows.Add(row.Id, options = []);
            options.Add(row);
        }
        var mountedCountries = FindMountedCountries(rows.Values.SelectMany(options => options));
        return rows.Values.Select(options =>
        {
            // Do not splice branches from different versions or independent data extracts.
            var best = options[0];
            best = options.Where(option => option.GeometryKey == best.GeometryKey && option.DataDate == best.DataDate)
                .OrderBy(option => priorities[option.SourceId]).First();
            var regions = options.Where(option => option.GeometryKey == best.GeometryKey).SelectMany(option => option.Regions)
                .Where(region => region.Country is { } country && mountedCountries.Contains(country.Id))
                .GroupBy(region => region.Key).Select(group => group.OrderByDescending(region => region.Meters).First()).ToArray();
            return best with { Sources = options.Select(option => option.SourceId).ToArray(),
                Regions = regions, SourceConflict = options.Any(option => option.GeometryKey != best.GeometryKey) };
        }).Where(route => route.Regions.Length > 0).ToArray();
    }

    internal static HashSet<long> FindMountedCountries(IEnumerable<HikingRouteSummary> routes)
    {
        var mounted = new HashSet<long>();
        foreach (var source in routes.GroupBy(route => route.SourceId))
        {
            // Count routes rather than distance so a very long border relation
            // cannot make its country appear to be a separate mounted extract.
            var countries = source.Select(route => route.Regions.Where(path => path.Country is not null)
                .GroupBy(path => path.Country!.Id).OrderByDescending(group => group.Sum(path => path.Meters))
                .Select(group => (long?)group.Key).FirstOrDefault()).OfType<long>().ToArray();
            foreach (var country in countries.GroupBy(id => id))
                if (country.Count() * 20 >= countries.Length)
                    mounted.Add(country.Key);
        }
        return mounted;
    }

    public HikingRouteGeometry LoadGeometry(HikingRouteSummary route)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT data FROM geometry WHERE id = $id", ("$id", route.GeometryKey));
        if (command.ExecuteScalar() is not byte[] compressed) throw new IOException("路线索引已更新，请重新选择路线。");
        using var stream = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        var stored = JsonSerializer.Deserialize<StoredGeometry>(stream)
            ?? throw new IOException("路线索引中缺少几何数据。");
        // Stored members allow existing indexes to use the new stitching rules
        // without rebuilding administrative classification or source distances.
        return stored.Members is { Length: > 0 }
            ? HikingRouteGeometryBuilder.Build(stored.Members, stored.Geometry.MissingMembers,
                preserveRoundtrip: string.Equals(route.Tags.GetValueOrDefault("roundtrip"), "yes", StringComparison.OrdinalIgnoreCase))
            : stored.Geometry;
    }

    private sealed record StoredGeometry(HikingRouteMember[] Members, HikingRouteGeometry Geometry);

    private static async Task Scan(GeoDeskQueryWorker worker, PbfMapSource source, VectorCoverage coverage,
        string query, bool routeMembers, Action<JsonElement> consume, CancellationToken token,
        Action<int>? report = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var boxes = new Queue<(VectorCoverage Bounds, int Depth)>();
        boxes.Enqueue((coverage, 0));
        int calls = 0;
        while (boxes.TryDequeue(out var item))
        {
            token.ThrowIfCancellationRequested();
            var bounds = item.Bounds;
            // Large extracts can time out before a worker reaches its response limit.
            // Keep each scan local and use the same spatial subdivision for slow cells.
            if (bounds.East - bounds.West <= 24 && bounds.North - bounds.South <= 24)
            {
                if (++calls > 4096) throw new IOException("单个 GOL 的索引查询达到资源上限。");
                if ((calls & 7) == 0) report?.Invoke(calls);
                try
                {
                    var result = await worker.QueryAsync(source, bounds, query, 96, token, routeMembers,
                        allowSpatialRetry: true).ConfigureAwait(false);
                    foreach (var feature in result.Features)
                        if (seen.Add(feature.GetProperty("id").ToString())) consume(feature);
                    if (!result.Limited) continue;
                }
                catch (GeoDeskQueryTimeoutException) when (item.Depth < 16) { }
            }
            if (item.Depth >= 16) throw new IOException("单区数据或边界对象超过查询上限。");
            if (bounds.East - bounds.West > bounds.North - bounds.South)
            {
                double middle = (bounds.West + bounds.East) / 2;
                boxes.Enqueue((bounds with { East = middle }, item.Depth + 1));
                boxes.Enqueue((bounds with { West = middle }, item.Depth + 1));
            }
            else
            {
                double middle = (bounds.South + bounds.North) / 2;
                boxes.Enqueue((bounds with { North = middle }, item.Depth + 1));
                boxes.Enqueue((bounds with { South = middle }, item.Depth + 1));
            }
        }
    }

    private static string FileStamp(FileInfo file) => $"{file.Length}:{file.LastWriteTimeUtc.Ticks}";
    private static string Stamp(FileInfo file) => $"{FileStamp(file)}:{RegionRulesVersion}";

    private static string FileFingerprint(FileInfo file)
    {
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (long offset in new[] { 0L, Math.Max(0, stream.Length / 2 - 32768), Math.Max(0, stream.Length - 65536) }.Distinct())
        {
            var block = new byte[Math.Min(65536, stream.Length - offset)];
            stream.Position = offset;
            stream.ReadExactly(block);
            hash.AppendData(block);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var stream = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) stream.Write(data);
        return output.ToArray();
    }

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_database)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _database, DefaultTimeout = 5 }.ToString());
        try
        {
            connection.Open();
            lock (_schemaLock)
            if (!_schemaReady)
            {
                Execute(connection, null, """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS source(id TEXT PRIMARY KEY, stamp TEXT, fingerprint TEXT, count INTEGER, elapsed INTEGER, memory INTEGER);
                CREATE TABLE IF NOT EXISTS route(id INTEGER PRIMARY KEY);
                CREATE TABLE IF NOT EXISTS geometry(id TEXT PRIMARY KEY, data BLOB NOT NULL);
                CREATE TABLE IF NOT EXISTS route_source(source TEXT, route INTEGER, geometry TEXT, complete INTEGER, confirmed INTEGER,
                    length REAL, version INTEGER, data_date TEXT, bounds TEXT, summary TEXT, PRIMARY KEY(source,route));
                CREATE INDEX IF NOT EXISTS route_per_id ON route_source(route);
                CREATE INDEX IF NOT EXISTS route_per_geometry ON route_source(geometry);
                """);
                _schemaReady = true;
            }
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Key, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Key, parameter.Value ?? DBNull.Value);
        return command;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Key, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static void RemoveUnreferenced(SqliteConnection connection, SqliteTransaction transaction)
    {
        Execute(connection, transaction, "DELETE FROM route WHERE NOT EXISTS (SELECT 1 FROM route_source WHERE route = id)");
        Execute(connection, transaction, "DELETE FROM geometry WHERE NOT EXISTS (SELECT 1 FROM route_source WHERE geometry = id)");
    }
}
