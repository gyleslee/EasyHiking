using System.Globalization;
using System.Text.Json;
using HikingGuide.Core.Maps;
using Microsoft.Data.Sqlite;

namespace HikingGuide.Infrastructure.Maps;

internal static class RasterDownloadArchive
{
    private const string MetadataKey = "easyhiking";
    internal const string ManifestName = "easyhiking.json";
    internal sealed record Manifest(OfflineMapPack Pack, byte TileType, long TileBytes = 0);

    internal static string Extension(byte tileType) => tileType switch
    {
        2 => "png",
        3 => "jpg",
        4 => "webp",
        _ => throw new InvalidDataException("不支持此栅格瓦片格式。")
    };

    internal static async Task WriteMbTilesAsync(string path, OfflineMapPack pack, byte type,
        IAsyncEnumerable<(long Id, OfflineTileAddress Address, byte[] Bytes)> tiles, CancellationToken token)
    {
        await using var db = OpenMbTiles(path, SqliteOpenMode.ReadWriteCreate);
        await db.OpenAsync(token).ConfigureAwait(false);
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE metadata (name TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE tiles (zoom_level INTEGER NOT NULL, tile_column INTEGER NOT NULL,
                tile_row INTEGER NOT NULL, tile_data BLOB NOT NULL,
                PRIMARY KEY (zoom_level, tile_column, tile_row));
            """;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        var vertices = pack.Region.Points;
        var bounds = new[] { vertices.Min(p => p.Longitude), vertices.Min(p => p.Latitude),
            vertices.Max(p => p.Longitude), vertices.Max(p => p.Latitude) };
        var metadata = new Dictionary<string, string>
        {
            ["name"] = pack.Name,
            ["format"] = Extension(type),
            ["bounds"] = string.Join(",", bounds.Select(value => value.ToString("G17", CultureInfo.InvariantCulture))),
            ["minzoom"] = pack.MinZoom.ToString(CultureInfo.InvariantCulture),
            ["maxzoom"] = pack.MaxZoom.ToString(CultureInfo.InvariantCulture),
            ["attribution"] = pack.Attribution,
            [MetadataKey] = JsonSerializer.Serialize(new Manifest(pack, type), AtomicJson.Options)
        };
        command.CommandText = "INSERT INTO metadata VALUES ($name,$value)";
        var name = command.Parameters.Add("$name", SqliteType.Text);
        var value = command.Parameters.Add("$value", SqliteType.Text);
        foreach (var entry in metadata)
        {
            name.Value = entry.Key;
            value.Value = entry.Value;
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        command.Parameters.Clear();
        command.CommandText = "INSERT INTO tiles VALUES ($z,$x,$row,$data)";
        var zoom = command.Parameters.Add("$z", SqliteType.Integer);
        var column = command.Parameters.Add("$x", SqliteType.Integer);
        var row = command.Parameters.Add("$row", SqliteType.Integer);
        var data = command.Parameters.Add("$data", SqliteType.Blob);
        command.Prepare();
        await foreach (var tile in tiles.WithCancellation(token).ConfigureAwait(false))
        {
            zoom.Value = tile.Address.Zoom;
            column.Value = tile.Address.X;
            row.Value = (1 << tile.Address.Zoom) - 1 - tile.Address.Y;
            data.Value = tile.Bytes;
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    internal static async Task WriteXyzAsync(string path, OfflineMapPack pack, byte type,
        IAsyncEnumerable<(long Id, OfflineTileAddress Address, byte[] Bytes)> tiles, CancellationToken token)
    {
        var extension = Extension(type);
        Directory.CreateDirectory(path);
        long tileBytes = 0;
        await foreach (var tile in tiles.WithCancellation(token).ConfigureAwait(false))
        {
            var directory = Path.Combine(path, tile.Address.Zoom.ToString(CultureInfo.InvariantCulture),
                tile.Address.X.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(Path.Combine(directory,
                tile.Address.Y.ToString(CultureInfo.InvariantCulture) + "." + extension), tile.Bytes, token).ConfigureAwait(false);
            tileBytes += tile.Bytes.Length;
        }
        await AtomicJson.WriteAsync(Path.Combine(path, ManifestName), new Manifest(pack, type, tileBytes)).ConfigureAwait(false);
    }

    internal static Manifest? ReadManifest(string path, bool xyz)
    {
        string? json;
        if (xyz)
        {
            var manifestPath = Path.Combine(path, ManifestName);
            if (!File.Exists(manifestPath)) return null;
            json = File.ReadAllText(manifestPath);
        }
        else
        {
            using var db = OpenMbTiles(path, SqliteOpenMode.ReadOnly);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT value FROM metadata WHERE name = $key";
            command.Parameters.AddWithValue("$key", MetadataKey);
            json = command.ExecuteScalar() as string;
        }

        if (json is null) return null;
        var manifest = JsonSerializer.Deserialize<Manifest>(json, AtomicJson.Options);
        if (manifest?.Pack is not { } pack || pack.Id == Guid.Empty || pack.TileCount <= 0 ||
            pack.SourceFingerprint is not { Length: 64 } || !pack.SourceFingerprint.All(Uri.IsHexDigit) ||
            pack.MinZoom < 0 || pack.MaxZoom > 24 || pack.MinZoom > pack.MaxZoom)
            throw new InvalidDataException("离线地图信息无效。");
        _ = Extension(manifest.TileType);
        OfflineMapCoverage.CreateGeometry(pack.Region);
        pack.FilePath = path;
        pack.Format = xyz ? OfflineDownloadFormat.XYZ : OfflineDownloadFormat.MBTiles;
        pack.FileBytes = xyz ? manifest.TileBytes + new FileInfo(Path.Combine(path, ManifestName)).Length : new FileInfo(path).Length;
        return manifest;
    }

    private static SqliteConnection OpenMbTiles(string path, SqliteOpenMode mode) =>
        new(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
}
