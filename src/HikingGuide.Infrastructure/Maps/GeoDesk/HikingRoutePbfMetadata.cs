using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

// The PBF supplements membership, version and time. All coordinates still come
// from the registered GOL. This parser deliberately skips nodes and ways.
internal sealed record HikingRoutePbfMetadata(Dictionary<long, HikingRoutePbfMetadata.Relation> Relations, string? Timestamp)
{
    internal sealed record Relation(int Version, string? Timestamp, Member[] Members);
    internal sealed record Member(string Type, long Id, string Role);
    private static readonly HikingRoutePbfMetadata Empty = new([], null);

    public static async Task<HikingRoutePbfMetadata> ReadAsync(string? path, string? fingerprint, CancellationToken token)
    {
        if (!File.Exists(path) || string.IsNullOrEmpty(fingerprint)) return Empty;
        try
        {
            using var file = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var prefix = new byte[4];
            var relations = new Dictionary<long, Relation>();
            string? timestamp = null;
            int memberCount = 0;
            while (file.Position < file.Length)
            {
                token.ThrowIfCancellationRequested();
                await file.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
                int headerSize = BinaryPrimitives.ReadInt32BigEndian(prefix);
                if (headerSize is <= 0 or > 65_536) return Empty;
                var header = new byte[headerSize];
                await file.ReadExactlyAsync(header, token).ConfigureAwait(false);
                var (kind, size) = Header(header);
                if (size is <= 0 or > 32 * 1024 * 1024) return Empty;
                var blob = new byte[size];
                await file.ReadExactlyAsync(blob, token).ConfigureAwait(false);
                hash.AppendData(prefix);
                hash.AppendData(header);
                hash.AppendData(blob);
                if (kind is not ("OSMHeader" or "OSMData")) continue;
                var data = Inflate(blob);
                if (kind == "OSMHeader") timestamp = HeaderDate(data);
                else ReadBlock(data, relations, ref memberCount, token);
            }
            return Convert.ToHexString(hash.GetHashAndReset()).Equals(fingerprint, StringComparison.OrdinalIgnoreCase)
                ? new(relations, timestamp) : Empty;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OverflowException or
            UnauthorizedAccessException or ArgumentOutOfRangeException)
        { return Empty; }
    }

    public static HikingRouteMember[] Restore(long relation, HikingRouteMember[] gol, IReadOnlyDictionary<long, Relation> raw)
    {
        var visited = new HashSet<long>();
        return RestoreChildren(relation, gol, 0);
        HikingRouteMember[] RestoreChildren(long id, HikingRouteMember[] available, int depth)
        {
            if (depth >= 24 || !visited.Add(id)) return [];
            if (!raw.TryGetValue(id, out var desired)) { visited.Remove(id); return available; }
            var lookup = available.GroupBy(member => (member.Type, member.Id))
                .ToDictionary(group => group.Key, group => new Queue<HikingRouteMember>(group));
            var originals = desired.Members.Select(member =>
            {
                if (!lookup.TryGetValue((member.Type, member.Id), out var copies) || !copies.TryDequeue(out var match))
                    return new HikingRouteMember(member.Type, member.Id, member.Role);
                return match with { Role = member.Role, Children = match.Children is not null
                    ? RestoreChildren(member.Id, match.Children, depth + 1) : null };
            }).ToArray();
            visited.Remove(id);
            return originals;
        }
    }

    private static (string Type, int Size) Header(byte[] bytes)
    {
        var reader = new Proto(bytes);
        string type = "";
        int size = 0;
        while (reader.Next(out int field, out int wire))
        {
            if (field == 1 && wire == 2) type = Encoding.UTF8.GetString(reader.Bytes());
            else if (field == 3 && wire == 0) size = checked((int)reader.Number());
            else reader.Skip(wire);
        }
        return (type, size);
    }

    private static byte[] Inflate(byte[] blob)
    {
        ReadOnlySpan<byte> zlib = default;
        int length = 0;
        var reader = new Proto(blob);
        while (reader.Next(out int field, out int wire))
        {
            if (field == 1 && wire == 2) return reader.Bytes().ToArray();
            if (field == 2 && wire == 0) length = checked((int)reader.Number());
            else if (field == 3 && wire == 2) zlib = reader.Bytes();
            else reader.Skip(wire);
        }
        if (zlib.Length == 0 || length is <= 0 or > 32 * 1024 * 1024) throw new InvalidDataException("不支持的 PBF Blob。");
        var data = new byte[length];
        using var stream = new ZLibStream(new MemoryStream(zlib.ToArray()), CompressionMode.Decompress);
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1) throw new InvalidDataException("PBF 解压长度不一致。");
        return data;
    }

    private static string? HeaderDate(byte[] bytes)
    {
        var reader = new Proto(bytes);
        while (reader.Next(out int field, out int wire))
        {
            if (field == 32 && wire == 0) return DateTimeOffset.FromUnixTimeSeconds((long)reader.Number()).ToString("O");
            reader.Skip(wire);
        }
        return null;
    }

    private static void ReadBlock(byte[] bytes, Dictionary<long, Relation> results, ref int memberCount, CancellationToken token)
    {
        var reader = new Proto(bytes);
        var groups = new List<(int Offset, int Length)>();
        string[] strings = [];
        long dateGranularity = 1000;
        while (reader.Next(out int field, out int wire))
        {
            if (field == 1 && wire == 2)
            {
                var table = new Proto(reader.Bytes());
                var values = new List<string>();
                while (table.Next(out int entry, out int itemWire))
                {
                    if (entry == 1 && itemWire == 2) values.Add(Encoding.UTF8.GetString(table.Bytes()));
                    else table.Skip(itemWire);
                }
                strings = values.ToArray();
            }
            else if (field == 2 && wire == 2)
            {
                var group = reader.Bytes();
                groups.Add((reader.Position - group.Length, group.Length));
            }
            else if (field == 18 && wire == 0) dateGranularity = (long)reader.Number();
            else reader.Skip(wire);
        }
        foreach (var (offset, length) in groups)
        {
            var group = new Proto(bytes.AsSpan(offset, length));
            while (group.Next(out int field, out int wire))
            {
                if (field == 4 && wire == 2)
                {
                    token.ThrowIfCancellationRequested();
                    if (results.Count >= 600_000 || memberCount >= 3_000_000) throw new InvalidDataException("PBF 关系补充信息超过上限。");
                    var (id, relation) = ReadRelation(group.Bytes(), strings, dateGranularity);
                    if (id > 0 && (!results.TryGetValue(id, out var prior) || prior.Version <= relation.Version))
                    {
                        memberCount += relation.Members.Length;
                        results[id] = relation;
                    }
                }
                else group.Skip(wire);
            }
        }
    }

    private static (long Id, Relation Relation) ReadRelation(ReadOnlySpan<byte> bytes, string[] strings, long dateGranularity)
    {
        var reader = new Proto(bytes);
        long id = 0;
        int version = 0;
        string? timestamp = null;
        var roles = new List<ulong>();
        var ids = new List<ulong>();
        var types = new List<ulong>();
        while (reader.Next(out int field, out int wire))
        {
            if (field == 1 && wire == 0) id = checked((long)reader.Number());
            else if (field == 4 && wire == 2)
            {
                var info = new Proto(reader.Bytes());
                while (info.Next(out int fieldInfo, out int infoWire))
                {
                    if (fieldInfo == 1 && infoWire == 0) version = unchecked((int)info.Number());
                    else if (fieldInfo == 2 && infoWire == 0)
                        timestamp = DateTimeOffset.FromUnixTimeMilliseconds(checked((long)info.Number() * dateGranularity)).ToString("O");
                    else info.Skip(infoWire);
                }
            }
            else if (field is 8 or 9 or 10 && wire is 0 or 2)
            {
                var target = field == 8 ? roles : field == 9 ? ids : types;
                if (wire == 0) target.Add(reader.Number());
                else
                {
                    var packed = new Proto(reader.Bytes());
                    while (packed.HasData) target.Add(packed.Number());
                }
            }
            else reader.Skip(wire);
        }
        if (roles.Count != ids.Count || types.Count != ids.Count) throw new InvalidDataException("PBF 关系成员字段不一致。");
        var members = new Member[ids.Count];
        long memberId = 0;
        for (int i = 0; i < members.Length; i++)
        {
            var value = ids[i];
            memberId = checked(memberId + ((long)(value >> 1) ^ -(long)(value & 1)));
            var type = types[i] switch { 0 => "node", 1 => "way", 2 => "relation", _ => "unknown" };
            if (roles[i] >= (ulong)strings.Length) throw new InvalidDataException("PBF 关系角色索引无效。");
            members[i] = new(type, memberId, strings[(int)roles[i]]);
        }
        return (id, new(version, timestamp, members));
    }

    private ref struct Proto
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _position;
        public Proto(ReadOnlySpan<byte> data) => _data = data;
        public readonly int Position => _position;
        public readonly bool HasData => _position < _data.Length;

        public bool Next(out int field, out int wire)
        {
            field = wire = 0;
            if (!HasData) return false;
            ulong tag = Number();
            field = checked((int)(tag >> 3));
            wire = (int)(tag & 7);
            if (field <= 0) throw new InvalidDataException("PBF 字段编号无效。");
            return true;
        }

        public ulong Number()
        {
            ulong value = 0;
            for (int shift = 0; shift < 64 && HasData; shift += 7)
            {
                byte current = _data[_position++];
                if (shift == 63 && current > 1) break;
                value |= (ulong)(current & 0x7f) << shift;
                if (current < 128) return value;
            }
            throw new InvalidDataException("PBF 整数无效。");
        }

        private ReadOnlySpan<byte> Take(int count)
        {
            var result = _data.Slice(_position, count);
            _position += count;
            return result;
        }

        public ReadOnlySpan<byte> Bytes() => Take(checked((int)Number()));

        public void Skip(int wire)
        {
            switch (wire)
            {
                case 0: _ = Number(); break;
                case 1: _ = Take(8); break;
                case 2: _ = Bytes(); break;
                case 5: _ = Take(4); break;
                default: throw new InvalidDataException("PBF 字段类型无效。");
            }
        }
    }
}
