using System.IO;
using System.ComponentModel;
using System.Text.Json.Serialization;
using System.Text.Json;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Core.Elevation;
using HikingGuide.Core.Geometry;
using HikingGuide.Core.Models;
using HikingGuide.Core.Services;

namespace HikingGuide.App.LocalTracks;

internal sealed record TrackIndexRow(string Path, long Bytes, long Stamp, TrackIndexStats? Stats, string? Error) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private bool _shownOnMap;
    [JsonIgnore]
    public bool ShownOnMap
    {
        get => _shownOnMap;
        set
        {
            if (value == _shownOnMap) return;
            _shownOnMap = value;
            PropertyChanged?.Invoke(this, new(nameof(ShownOnMap)));
        }
    }


    // WPF indexes selected rows by hash. Visibility and binding subscriptions must not change row identity.
    public bool Equals(TrackIndexRow? other) => other is not null && LocalTrackIndex.Paths.Equals(Path, other.Path);
    public override int GetHashCode() => LocalTrackIndex.Paths.GetHashCode(Path);

    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    public string Format => System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
    public string Folder => System.IO.Path.GetDirectoryName(Path)!;
    public double Size => Bytes / 1_000_000d;
}

internal sealed record TrackIndexStats(double? Distance, DateTimeOffset? Date, double? Ascent, double? Descent,
    double? Average, double? MovingAverage, TimeSpan? Elapsed, TimeSpan? Moving, TimeSpan? Rest,
    double? Maximum, double? Minimum, int Markers, int Points, int Images, GeoCoordinate[] Shape);

internal sealed record TrackFolder(string Path, int Direct, int Recursive, bool Available)
{
    public string Name => System.IO.Path.GetFileName(Path) is { Length: > 0 } name ? name : Path;
    public string DisplayPath => $"{Name} · {Path}";
    public string Title => Available ? $"{Name} ({Direct} / {Recursive})" : $"{Name}（暂不可用）";
}

internal sealed record TrackIndexSnapshot(TrackFolder[] Folders, TrackIndexRow[] Files, string[] Failures,
    int Parsed, int Reused);

internal sealed class LocalTrackIndex(ITrackFileService files, string cachePath)
{
    private const int Version = 2;
    private sealed record Cache(int Version, TrackIndexRow[] Files);
    internal static StringComparer Paths { get; } = StringComparer.OrdinalIgnoreCase;
    internal static string FullPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static bool Contains(string folder, string path) => Paths.Equals(folder, path) ||
        path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    internal static bool IsTrackFile(string path) =>
        Path.GetExtension(path).ToUpperInvariant() is ".GPX" or ".KML" or ".KMZ";

    internal async Task<TrackIndexSnapshot> ScanAsync(string[] roots, IProgress<string> progress, CancellationToken token)
    {
        var cached = ReadCache().ToDictionary(row => row.Path, Paths);
        var rows = new Dictionary<string, TrackIndexRow>(Paths);
        var folders = new Dictionary<string, bool>(Paths);
        var failures = new List<string>();
        var stack = new Stack<string>(roots.Reverse());
        var parsed = 0;
        var reused = 0;
        while (stack.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            if (!folders.TryAdd(folder, true)) continue;
            string[] children;
            string[] tracks;
            try
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("目录是联接或符号链接。");
                children = Directory.GetDirectories(folder);
                tracks = Directory.GetFiles(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                folders[folder] = false;
                failures.Add($"{folder}：{ex.Message}");
                continue;
            }
            foreach (var child in children.Reverse())
            {
                try { if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) stack.Push(child); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { folders.TryAdd(child, false); failures.Add($"{child}：{ex.Message}"); }
            }
            foreach (var path in tracks.Where(IsTrackFile))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(path);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var length = info.Length;
                    var stamp = info.LastWriteTimeUtc.Ticks;
                    if (cached.TryGetValue(path, out var old) && old.Bytes == length && old.Stamp == stamp && old.Error is null)
                    {
                        rows[path] = old;
                        reused++;
                        continue;
                    }
                    var result = await files.ImportAsync(path, cancellationToken: token).ConfigureAwait(false);
                    info.Refresh();
                    if (info.Length != length || info.LastWriteTimeUtc.Ticks != stamp)
                        throw new IOException("扫描期间文件已变化。");
                    rows[path] = new(path, length, stamp, result.IsSuccess ? await DescribeAsync(result, token).ConfigureAwait(false) : null,
                        result.IsSuccess ? null : string.Join("；", result.Errors.Select(error => error.Message)));
                    if (++parsed % 20 == 0) progress.Report($"正在扫描，已解析 {parsed} 个文件。");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    failures.Add($"{path}：{ex.Message}");
                    if (cached.TryGetValue(path, out var old)) rows[path] = old with { Error = ex.Message };
                }
            }
        }
        var unavailable = folders.Where(entry => !entry.Value).Select(entry => entry.Key).ToHashSet(Paths);
        foreach (var row in cached.Values)
        {
            for (var path = row.Folder; path is not null; path = Path.GetDirectoryName(path))
            {
                if (!unavailable.Contains(path)) continue;
                rows.TryAdd(row.Path, row);
                for (var child = row.Folder; !Paths.Equals(child, path); child = Path.GetDirectoryName(child)!)
                    folders.TryAdd(child, false);
                break;
            }
        }
        var direct = rows.Values.GroupBy(row => row.Folder, Paths).ToDictionary(group => group.Key, group => group.Count(), Paths);
        var totals = new Dictionary<string, int>(Paths);
        var resultFolders = new List<TrackFolder>(folders.Count);
        foreach (var pair in folders.OrderByDescending(entry => entry.Key.Length))
        {
            var count = direct.GetValueOrDefault(pair.Key);
            var total = totals.GetValueOrDefault(pair.Key) + count;
            resultFolders.Add(new(pair.Key, count, total, pair.Value));
            if (Path.GetDirectoryName(pair.Key) is { } parent && folders.ContainsKey(parent))
                totals[parent] = totals.GetValueOrDefault(parent) + total;
        }
        var resultRows = rows.Values.ToArray();
        token.ThrowIfCancellationRequested();
        WriteCache(resultRows);
        return new(resultFolders.OrderBy(folder => folder.Path, Paths).ToArray(), resultRows, failures.ToArray(), parsed, reused);
    }

    private TrackIndexRow[] ReadCache()
    {
        try
        {
            using var stream = File.OpenRead(cachePath);
            return JsonSerializer.Deserialize<Cache>(stream) is { Version: Version } cache
                ? cache.Files.DistinctBy(row => row.Path, Paths).ToArray() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private void WriteCache(TrackIndexRow[] rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        var temp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temp)) JsonSerializer.Serialize(stream, new Cache(Version, rows));
            File.Move(temp, cachePath, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal static async Task<TrackIndexStats> DescribeAsync(TrackImportResult file, CancellationToken token)
    {
        var tracks = file.Tracks;
        var segments = tracks.SelectMany(track => track.Segments).ToArray();
        var joined = new Track();
        foreach (var segment in segments) joined.Segments.Add(segment);
        var points = segments.SelectMany(segment => segment.Points).ToArray();
        var timing = RecordedTrackTiming.Calculate(joined);
        var distance = segments.Any(segment => segment.Points.Count >= 2) ? file.TotalDistance / 1000 : (double?)null;
        var heights = points.Select(point => point.SourceElevation).Where(value => value.HasValue && double.IsFinite(value.Value)).ToArray();
        double? ascent = null, descent = null;
        if (distance.HasValue && heights.Length == points.Length)
        {
            var analyzer = new StandardElevationAnalysisV1();
            var profile = new ElevationAnalysisProfile();
            // Analyze each continuous segment independently so smoothing never bridges a gap.
            foreach (var segment in segments.Where(segment => segment.Points.Count >= 2))
            {
                token.ThrowIfCancellationRequested();
                var target = new ElevationTargetDescriptor(Guid.Empty, ElevationTargetType.Track, Guid.Empty,
                    Guid.Empty, "", [segment]);
                var analysis = (await analyzer.AnalyzeAsync(target,
                    new ElevationSourceDescriptor(ElevationSourceType.Gps, null, "轨迹原始高程", ""),
                    profile, cancellationToken: token).ConfigureAwait(false)).Summary;
                if (analysis.AscentMeters.HasValue) ascent = ascent.GetValueOrDefault() + analysis.AscentMeters;
                if (analysis.DescentMeters.HasValue) descent = descent.GetValueOrDefault() + analysis.DescentMeters;
            }
        }
        var completeTime = points.Length >= 2 && timing.TimedPoints == timing.TotalPoints &&
            timing.InvalidIntervals == 0 && timing.Elapsed is { Ticks: > 0 };
        var moving = completeTime && timing.Moving is { Ticks: > 0 } ? timing.Moving : null;
        var movingDistance = segments.Sum(segment => segment.Points.Zip(segment.Points.Skip(1))
            .Where(edge => edge.First.Timestamp is { } a && edge.Second.Timestamp is { } b && a != b &&
                Math.Abs((b - a).TotalSeconds) <= new RecordedTimingProfile().MaximumMovingIntervalSeconds)
            .Sum(edge => GeoDistanceCalculator.Instance.CalculateDistance(edge.First.Coordinate, edge.Second.Coordinate)));
        var images = file.ExternalMediaReferences.DistinctBy(item => (item.OwnerId, item.Url)).Count() +
            file.MediaAttachments.Where(item => item.MediaType == "Image").DistinctBy(item => (item.OwnerId, item.MediaBlobId)).Count() +
            file.LocalImageReferences.Distinct().Count();
        return new(distance, timing.Start, ascent, descent,
            completeTime && distance.HasValue ? timing.ElapsedSpeed(distance.Value * 1000) : null,
            moving.HasValue ? timing.MovingSpeed(movingDistance) : null,
            completeTime ? timing.Elapsed : null, moving, moving.HasValue ? timing.Rest : null,
            heights.Length == 0 ? null : heights.Max(), heights.Length == 0 ? null : heights.Min(),
            file.Waypoints.Count, points.Length, images, TrackShape(segments, distance));
    }

    private static GeoCoordinate[] TrackShape(TrackSegment[] segments, double? km)
    {
        if (km is not > 0) return [];
        var step = Math.Max(10, km.Value * 1000 / 128);
        var sample = new List<GeoCoordinate>();
        foreach (var segment in segments.Where(segment => segment.Points.Count >= 2))
        {
            double chainage = 0, next = step;
            sample.Add(segment.Points[0].Coordinate);
            foreach (var (a, b) in segment.Points.Zip(segment.Points.Skip(1)))
            {
                var edge = GeoDistanceCalculator.Instance.CalculateDistance(a.Coordinate, b.Coordinate);
                if (edge <= 0) continue;
                while (next <= chainage + edge)
                {
                    var fraction = (next - chainage) / edge;
                    var delta = Math.IEEERemainder(b.Longitude - a.Longitude, 360);
                    sample.Add(new(a.Latitude + (b.Latitude - a.Latitude) * fraction,
                        Math.IEEERemainder(a.Longitude + delta * fraction, 360)));
                    next += step;
                }
                chainage += edge;
            }
            sample.Add(segment.Points[^1].Coordinate);
        }
        var stride = Math.Max(1, (sample.Count + 255) / 256);
        return sample.Where((_, index) => index % stride == 0).ToArray();
    }
}
