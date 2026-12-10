using System.Security.Cryptography;
using System.Text.Json;
using HikingGuide.Application.Maps;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public sealed record PbfMapInventory(List<PbfMapSource> Sources, List<VectorMapConfiguration> Configurations);

public sealed class PbfMapCatalog(string catalogPath, GeoDeskTool tool, Func<string, long>? freeSpace = null)
{
    private readonly string _catalog = Path.GetFullPath(catalogPath);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public PbfMapInventory Read() => File.Exists(_catalog)
        ? JsonSerializer.Deserialize<PbfMapInventory>(File.ReadAllText(_catalog), Json)
            ?? throw new InvalidDataException("PBF 地图库清单为空。")
        : new([], []);

    public int AddPbfFiles(IEnumerable<string> paths) => RegisterPbfFiles(paths, false).Count;
    public Guid RegisterNewPbf(string path) => RegisterPbfFiles([path], true).Single();

    private List<Guid> RegisterPbfFiles(IEnumerable<string> paths, bool allowExistingPath)
    {
        using var lease = Lock();
        var inventory = Read();
        var added = new List<Guid>();
        foreach (var value in paths)
        {
            var path = Path.GetFullPath(value);
            if (!path.EndsWith(".osm.pbf", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择 .osm.pbf 文件。");
            if (!allowExistingPath && inventory.Sources.Any(source => SamePath(source.SourcePath, path))) continue;
            var file = new FileInfo(path);
            var size = file.Length;
            if (size == 0) throw new InvalidDataException($"PBF 文件为空：{file.Name}");
            var id = Guid.NewGuid();
            inventory.Sources.Add(new(id, file.Name[..^8], path, size));
            added.Add(id);
        }
        if (added.Count > 0) Write(inventory);
        return added;
    }

    public async Task<PbfMapSource> BuildAsync(Guid id, string outputDirectory, IProgress<GeoDeskProgress>? progress, CancellationToken token,
        bool queueRouteIndex = true)
    {
        using var lease = Lock();
        var inventory = Read();
        var index = IndexOf(inventory, id);
        var source = inventory.Sources[index];
        if (source.DatabasePath is not null) throw new InvalidOperationException("请重新添加 PBF 来构建新版 GOL。");
        var pbf = source.SourcePath ?? throw new InvalidOperationException("外部 GOL 没有关联的 PBF。");
        var directory = Path.GetFullPath(outputDirectory);
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("请选择已存在的 GOL 保存目录。");
        using var input = new FileStream(pbf, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous);
        var needed = checked(input.Length * 6 + 64L * 1024 * 1024);
        var available = freeSpace?.Invoke(directory) ?? new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace;
        if (available < needed) throw new IOException($"磁盘剩余空间不足，建议至少预留 {needed / 1048576d:F0} MB。");

        var version = Guid.NewGuid().ToString("N");
        var work = Path.Combine(directory, ".easyhiking-gol-" + version);
        var staged = Path.Combine(work, "dataset.gol");
        var target = Path.Combine(directory, $"{source.DisplayName}-{version[..12]}.gol");
        var logPath = Path.Combine(directory, $"{source.DisplayName}-{version[..12]}.build.log");
        Directory.CreateDirectory(work);
        var phase = "计算 PBF 指纹";
        try
        {
            progress?.Report(new(phase, Path.GetFileName(pbf)));
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
            phase = "构建 GOL";
            var buildLog = await tool.BuildAsync(staged, pbf, progress, token).ConfigureAwait(false);
            phase = "校验 GOL 和覆盖范围";
            var verified = await tool.InspectAsync(staged, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            phase = "登记新版本";
            await File.WriteAllTextAsync(logPath,
                $"GeoDesk {GeoDeskTool.ToolVersion}; OSM 对象 {verified.Count}; 范围 {verified.Bounds}{Environment.NewLine}" +
                buildLog + verified.Log, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // Publish to a new filename, even if a reader has the previous version open.
            File.Move(staged, target);
            var result = source with
            {
                SourceBytes = input.Length, SourceFingerprint = hash, PreviousDatabasePath = source.DatabasePath,
                DatabasePath = target, DatabaseBytes = new FileInfo(target).Length, DatabaseVersion = "GeoDesk GOL 2.x",
                Coverage = verified.Bounds, BuildTime = DateTimeOffset.UtcNow,
                LastVerifiedTime = DateTimeOffset.UtcNow, BuildLog = logPath, BuildStatus = "已验证"
            };
            inventory.Sources[index] = result;
            Write(inventory);
            if (queueRouteIndex && File.Exists(GeoDeskQueryWorker.DefaultExecutable))
                HikingRouteIndex.ForDataDirectory(Path.GetDirectoryName(_catalog)!).Queue(result);
            return result;
        }
        catch (Exception error)
        {
            var status = error is OperationCanceledException ? "已取消" : "构建失败";
            try
            {
                File.WriteAllText(logPath, $"{phase}：{status}{Environment.NewLine}{error}");
                inventory.Sources[index] = source with { BuildStatus = status, BuildLog = logPath };
                Write(inventory);
            }
            catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
            if (error is OperationCanceledException) throw;
            throw new IOException($"{Path.GetFileName(pbf)} · {phase}：{error.Message}", error);
        }
        finally
        {
            // Only the unique directory created above is disposable, never the chosen output folder.
            if (Path.GetDirectoryName(work) == directory && Path.GetFileName(work) == ".easyhiking-gol-" + version)
                try
                {
                    if ((File.GetAttributes(work) & FileAttributes.ReparsePoint) == 0)
                        Directory.Delete(work, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<int> MountAsync(IEnumerable<string> paths, IProgress<GeoDeskProgress>? progress, CancellationToken token)
    {
        using var lease = Lock();
        var inventory = Read();
        var added = 0;
        foreach (var value in paths)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(value);
            if (!path.EndsWith(".gol", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("请选择 .gol 文件。");
            if (inventory.Sources.Any(source => SamePath(source.DatabasePath, path) || SamePath(source.PreviousDatabasePath, path))) continue;
            var file = new FileInfo(path);
            var size = file.Length;
            var verified = await tool.InspectAsync(path, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            inventory.Sources.Add(new(Guid.NewGuid(), file.Name[..^4], null, 0)
            {
                DatabasePath = path, DatabaseBytes = size, DatabaseVersion = "GeoDesk GOL 2.x", Coverage = verified.Bounds,
                LastVerifiedTime = DateTimeOffset.UtcNow, BuildStatus = "已验证"
            });
            added++;
        }
        if (added > 0)
        {
            Write(inventory);
            HikingRouteIndex.ForDataDirectory(Path.GetDirectoryName(_catalog)!).SourcesChanged();
        }
        return added;
    }

    public void DeleteBuiltPbf(Guid id)
    {
        using var lease = Lock();
        var inventory = Read();
        var index = IndexOf(inventory, id);
        var source = inventory.Sources[index];
        if (!File.Exists(source.DatabasePath) || source.SourcePath is not { } path) return;
        if (inventory.Sources.Any(other => other.Id != id && SamePath(other.SourcePath, path)))
            throw new IOException("PBF 仍被其他挂载引用，已保留。");
        File.Delete(path);
        inventory.Sources[index] = source with { SourcePath = null };
        Write(inventory);
    }
    public Task UnmountAsync(Guid id)
    {
        using (Lock())
        {
            var inventory = Read();
            if (inventory.Configurations.Any(config => config.Members.Any(member => member.SourceId == id)))
                throw new InvalidOperationException("该数据源仍属于地图组合，请先从组合中移除。");
            inventory.Sources.RemoveAt(IndexOf(inventory, id));
            Write(inventory);
        }
        return HikingRouteIndex.ForDataDirectory(Path.GetDirectoryName(_catalog)!).ForgetSourceAsync(id);
    }

    public IReadOnlyList<string> DeleteUnmountedFiles(PbfMapSource source, bool pbf, bool gol, bool cache, string? cacheParent)
    {
        using var lease = Lock();
        var inventory = Read();
        var failures = new List<string>();
        void Attempt(string path, Action action)
        {
            try { action(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { failures.Add($"{path}：{error.Message}"); }
        }

        foreach (var path in new[] { pbf ? source.SourcePath : null, gol ? source.DatabasePath : null,
                     gol ? source.PreviousDatabasePath : null }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Attempt(path, () =>
            {
                if (inventory.Sources.Any(other => SamePath(other.SourcePath, path) ||
                    SamePath(other.DatabasePath, path) || SamePath(other.PreviousDatabasePath, path)))
                    throw new IOException("仍被其他挂载引用，已保留。");
                File.Delete(path);
            });
        }

        if (cache && source.DatabasePath is not null)
        {
            foreach (var directory in new[] { GeoDeskVectorTiles.CacheDirectory(source, cacheParent),
                         GeoDeskVectorTiles.CacheDirectory(source, null) }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                Attempt(directory, () =>
                {
                    if (!Directory.Exists(directory)) return;
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("目录是链接，已保留。");
                    foreach (var tile in Directory.EnumerateFiles(directory, "*.mvt")
                                 .Where(path => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path),
                                     @"^[0-9a-f]{64}-\d+-\d+-\d+\.mvt$")))
                        File.Delete(tile);
                    Directory.Delete(directory);
                });
            }
        }
        return failures;
    }

    public void SaveConfiguration(VectorMapConfiguration config)
    {
        using var lease = Lock();
        var inventory = Read();
        if (string.IsNullOrWhiteSpace(config.Name) || config.Members.Count == 0 ||
            config.Members.Select(member => member.SourceId).Distinct().Count() != config.Members.Count ||
            config.Members.Any(member => !inventory.Sources.Any(source => source.Id == member.SourceId && source.DatabasePath is not null)))
            throw new ArgumentException("组合须有名称，并至少包含一个已登记的 GOL 数据源；成员不能重复。");
        inventory.Configurations.RemoveAll(item => item.Id == config.Id);
        inventory.Configurations.Add(config with { Members = config.Members.OrderBy(member => member.Priority).ToArray() });
        Write(inventory);
    }

    public void RemoveConfiguration(Guid id)
    {
        using var lease = Lock();
        var inventory = Read();
        if (inventory.Configurations.RemoveAll(config => config.Id == id) > 0) Write(inventory);
    }

    private FileStream Lock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_catalog)!);
        try { return new FileStream(_catalog + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        { throw new IOException("另一窗口正在更新 PBF 地图库，请稍后再试。", error); }
    }

    private void Write(PbfMapInventory inventory)
    {
        var temporary = _catalog + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(inventory, Json));
            File.Move(temporary, _catalog, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static int IndexOf(PbfMapInventory inventory, Guid id) =>
        inventory.Sources.FindIndex(source => source.Id == id) is var index && index >= 0
            ? index : throw new InvalidOperationException("数据源已从地图库移除。");

    private static bool SamePath(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
