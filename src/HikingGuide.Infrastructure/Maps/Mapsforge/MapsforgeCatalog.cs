using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HikingGuide.Application.Maps;

namespace HikingGuide.Infrastructure.Maps.Mapsforge;

public sealed record MapsforgeHeader(int Version, string Projection, VectorCoverage Coverage,
    int MinZoom, int MaxZoom, int PoiTagCount, int WayTagCount)
{
    public string DictionaryKeys { get; init; } = "";
}

public sealed record MapsforgeFile(Guid Id, string Path, long Length, DateTime LastWriteUtc,
    string Fingerprint, MapsforgeHeader Header, DateTimeOffset VerifiedUtc, bool Enabled = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DisplayName { get; init; }
    public string Name => DisplayName ?? System.IO.Path.GetFileNameWithoutExtension(Path);
    public string Status
    {
        get
        {
            if (!Enabled) return "已禁用";
            var file = new FileInfo(Path);
            if (!file.Exists) return "文件丢失或无法访问";
            return file.Length == Length && file.LastWriteTimeUtc == LastWriteUtc ? "文件头已验证" : "文件有变化，需重新验证";
        }
    }
}

public enum MapsforgeOverlap { PrioritySupplement, PriorityOverride, StackAll, SelectedCategories }
public enum MapsforgePurpose { BaseMap, RegionalSupplement, ThematicOverlay }
public sealed record MapsforgeMember(Guid FileId, string Name, bool Enabled, int Priority,
    MapsforgePurpose Purpose, string[] Categories);
public sealed record MapsforgeCombination(Guid Id, string Name, MapsforgeOverlap Overlap, MapsforgeMember[] Members)
{
    public bool ShowContours { get; init; }
    public string[] CategoryFilter { get; init; } = [];
}
public sealed record MapsforgeManifest(MapsforgeFile[] Files, MapsforgeCombination[] Combinations)
{
    public string[] Folders { get; init; } = [];
}

public sealed class MapsforgeCatalog(string root)
{
    private const int MaximumHeaderBytes = 1_000_000;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string ManifestPath => Path.Combine(root, "mapsforge-catalog.json");

    public MapsforgeManifest Read() => File.Exists(ManifestPath)
        ? JsonSerializer.Deserialize<MapsforgeManifest>(File.ReadAllText(ManifestPath), Json)
            ?? throw new InvalidDataException("MAP 登记清单无效。")
        : new([], []);

    public void Save(MapsforgeManifest manifest)
    {
        Directory.CreateDirectory(root);
        var temporary = Path.Combine(root, $"mapsforge-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, Json));
            File.Move(temporary, ManifestPath, true);
        }
        finally { File.Delete(temporary); }
    }

    public static async Task<MapsforgeFile> VerifyAsync(string path, Guid? id = null, bool enabled = true,
        CancellationToken cancellationToken = default)
    {
        path = Path.GetFullPath(path);
        if (!Path.GetExtension(path).Equals(".map", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 Mapsforge .map 文件。");
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = file.Length;
        var modified = File.GetLastWriteTimeUtc(path);
        var prefix = new byte[24];
        await file.ReadExactlyAsync(prefix, cancellationToken);
        if (!prefix.AsSpan(0, 20).SequenceEqual("mapsforge binary OSM"u8))
            throw new InvalidDataException("文件头与 Mapsforge 格式不符。");
        int size = BinaryPrimitives.ReadInt32BigEndian(prefix.AsSpan(20));
        if (size is < 70 or > MaximumHeaderBytes || size > length - prefix.Length)
            throw new InvalidDataException("Mapsforge 文件头长度无效。");
        var bytes = new byte[size];
        await file.ReadExactlyAsync(bytes, cancellationToken);
        var header = ParseHeader(bytes, length);
        file.Position = 0;
        var fingerprint = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken)).ToLowerInvariant();
        if (file.Length != length || File.GetLastWriteTimeUtc(path) != modified)
            throw new IOException("验证期间 MAP 文件发生变化，请重试。");
        return new(id ?? Guid.NewGuid(), path, length, modified, fingerprint, header, DateTimeOffset.UtcNow, enabled);
    }

    private static MapsforgeHeader ParseHeader(byte[] bytes, long length)
    {
        var reader = new HeaderReader(bytes);
        int version = reader.Int32();
        if (version is < 3 or > 5) throw new NotSupportedException($"不支持 Mapsforge V{version}。");
        if (reader.Int64() != length) throw new InvalidDataException("MAP 文件长度与文件头不符。");
        reader.Int64();
        const double units = 1_000_000;
        double south = reader.Int32() / units, west = reader.Int32() / units;
        double north = reader.Int32() / units, east = reader.Int32() / units;
        if (south < -90 || north > 90 || west < -180 || east > 180 || north < south || east < west)
            throw new InvalidDataException("MAP 文件头的地图范围无效。");
        if (reader.UInt16() == 0) throw new InvalidDataException("MAP 瓦片像素尺寸无效。");
        string projection = reader.Utf8();
        if (projection != "Mercator") throw new NotSupportedException($"不支持 MAP 投影 {projection}。");
        int flags = reader.Byte();
        if ((flags & 0x40) != 0) reader.Skip(8);
        if ((flags & 0x20) != 0) reader.Skip(1);
        if ((flags & 0x10) != 0) reader.Utf8();
        if ((flags & 0x08) != 0) reader.Utf8();
        if ((flags & 0x04) != 0) reader.Utf8();
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        int pointTags = reader.ReadTagTable(keys), wayTags = reader.ReadTagTable(keys), intervals = reader.Byte();
        if (intervals is < 1 or > 31) throw new InvalidDataException("MAP 缩放区间数量无效。");
        int min = 31, max = 0;
        var occupiedZooms = new HashSet<int>();
        var subfiles = new List<(long Start, long End)>();
        for (int i = 0; i < intervals; i++)
        {
            int basis = reader.Byte(), low = reader.Byte(), high = reader.Byte();
            var offset = reader.Int64();
            var count = reader.Int64();
            if (low > high || high > 30 || basis > 30 || count < 5 || offset < 24 + bytes.Length ||
                offset > length || count > length - offset)
                throw new InvalidDataException("MAP 子文件的层级或边界无效。");
            for (int zoom = low; zoom <= high; zoom++)
                if (!occupiedZooms.Add(zoom)) throw new InvalidDataException("MAP 缩放区间重叠。");
            var end = offset + count;
            if (subfiles.Any(item => offset < item.End && end > item.Start))
                throw new InvalidDataException("MAP 子文件在磁盘上重叠。");
            subfiles.Add((offset, end));
            min = Math.Min(min, low);
            max = Math.Max(max, high);
        }
        return new(version, projection, new(west, south, east, north), min, max, pointTags, wayTags)
            { DictionaryKeys = string.Join(" ", keys) };
    }

    private sealed class HeaderReader(byte[] bytes)
    {
        private static readonly Encoding Utf8Encoding = new UTF8Encoding(false, true);
        private int offset;
        private ReadOnlySpan<byte> Read(int count)
        {
            if (count < 0 || count > bytes.Length - offset) throw new InvalidDataException("MAP 文件头不完整。");
            var slice = bytes.AsSpan(offset, count);
            offset += count;
            return slice;
        }

        public byte Byte() => Read(1)[0];
        public void Skip(int count) => Read(count);
        public int Int32() => BinaryPrimitives.ReadInt32BigEndian(Read(4));
        public long Int64() => BinaryPrimitives.ReadInt64BigEndian(Read(8));
        public int UInt16() => BinaryPrimitives.ReadUInt16BigEndian(Read(2));
        public int ReadTagTable(SortedSet<string> keys)
        {
            int count = UInt16();
            for (int i = 0; i < count; i++)
            {
                string tag = Utf8();
                int separator = tag.IndexOf('=');
                if (separator > 0) keys.Add(tag[..separator]);
            }
            return count;
        }

        public string Utf8()
        {
            int size = 0;
            for (int shift = 0; shift <= 21; shift += 7)
            {
                int value = Byte();
                size |= (value & 127) << shift;
                if (value < 128) return Utf8Encoding.GetString(Read(size));
            }
            throw new InvalidDataException("MAP 字符串长度无效。");
        }
    }
}
