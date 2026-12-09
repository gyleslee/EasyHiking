using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using HikingGuide.Application.Maps;

namespace HikingGuide.Infrastructure.Maps.OfflineTiles;

public sealed record VectorTileLayer(string Name, string[] Fields, int GeometryMask)
{
    public Dictionary<string,string> FieldTypes { get; init; }=new(StringComparer.Ordinal);
}
public sealed record MountedTileInfo(string Name, string Format, byte TileType, int MinZoom, int MaxZoom, int TileSize,
    double[] Bounds, bool? Alpha, VectorTileLayer[] Layers, string[] Diagnostics)
{
    public bool IsVector => TileType == 1;
    public double[] Center {get;init;}=[];
    public string Attribution {get;init;}="";
    public string EncodingName => TileType switch { 1 => "MVT", 2 => "PNG", 3 => "JPEG", 4 => "WebP", _ => "未知" };
    public string ZoomText => $"Z{MinZoom}–Z{MaxZoom}";
}

internal static class MountedTileFormats
{
    public const int MaxPayload = 16 * 1024 * 1024;
    public static string Mime(byte type) => type switch
    {
        1 => "application/vnd.mapbox-vector-tile", 2 => "image/png", 3 => "image/jpeg", 4 => "image/webp",
        _ => throw new InvalidDataException("无法识别瓦片编码。")
    };
    public static OfflineTileData Decode(byte[] data, byte declared, bool sniffCompression)
    {
        if (data.Length == 0 || data.Length > MaxPayload) throw new InvalidDataException("瓦片长度超出限制。");
        if (sniffCompression && data.AsSpan().StartsWith(new byte[] { 31,139 }))
            data = PmTilesArchive.Inflate(data, MaxPayload, 2);
        var image = InspectImage(data);
        byte type = image.Type;
        if (type == 0)
        {
            if (declared != 1) throw new InvalidDataException("瓦片没有受支持的栅格签名。");
            _ = InspectVector(data, collectFields: false);
            type = 1;
        }
        return new(data, type, Mime(type));
    }

    public static (byte Type, int Size, bool? Alpha) InspectImage(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 33 && bytes[..8].SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}))
        {
            int width=BinaryPrimitives.ReadInt32BigEndian(bytes[16..]), height=BinaryPrimitives.ReadInt32BigEndian(bytes[20..]);
            CheckDimensions(width,height);
            bool alpha=bytes[25] is 4 or 6;
            for (int offset=8; offset+12<=bytes.Length;)
            {
                uint length=BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
                if (length>bytes.Length-offset-12) throw new InvalidDataException("PNG 块长度无效。");
                var tag=bytes.Slice(offset+4,4);
                if (tag.SequenceEqual("tRNS"u8)) alpha=true;
                if (tag.SequenceEqual("IDAT"u8)) break;
                offset += (int)length+12;
            }
            return (2,width,alpha);
        }
        if (bytes.Length>=4 && bytes[0]==255 && bytes[1]==216)
        {
            for(int offset=2;offset+4<=bytes.Length;)
            {
                if(bytes[offset++]!=255) break;
                while(offset<bytes.Length&&bytes[offset]==255) offset++;
                if(offset+3>bytes.Length) break;
                byte marker=bytes[offset++];
                int size=BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
                if(size<2||size>bytes.Length-offset) break;
                if(marker is >=0xC0 and <=0xCF and not 0xC4 and not 0xC8 and not 0xCC && size>=7)
                {
                    int height=BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset+3)..]), width=BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset+5)..]);
                    CheckDimensions(width,height); return (3,width,false);
                }
                offset+=size;
            }
            throw new InvalidDataException("JPEG 瓦片缺少尺寸信息。");
        }
        if(bytes.Length>=30&&bytes[..4].SequenceEqual("RIFF"u8)&&bytes.Slice(8,4).SequenceEqual("WEBP"u8))
        {
            var tag=bytes.Slice(12,4);
            if(tag.SequenceEqual("VP8X"u8))
            {
                int w=1+bytes[24]+(bytes[25]<<8)+(bytes[26]<<16), h=1+bytes[27]+(bytes[28]<<8)+(bytes[29]<<16);
                CheckDimensions(w,h);return(4,w,(bytes[20]&16)!=0);
            }
            if(tag.SequenceEqual("VP8L"u8))
            {
                uint flags=BinaryPrimitives.ReadUInt32LittleEndian(bytes[21..]);
                int w=(int)(flags&0x3fff)+1, h=(int)((flags>>14)&0x3fff)+1;
                CheckDimensions(w,h);return(4,w,(flags&(1u<<28))!=0);
            }
            if(tag.SequenceEqual("VP8 "u8))
            {
                int w=BinaryPrimitives.ReadUInt16LittleEndian(bytes[26..])&0x3fff, h=BinaryPrimitives.ReadUInt16LittleEndian(bytes[28..])&0x3fff;
                CheckDimensions(w,h);return(4,w,false);
            }
            throw new InvalidDataException("WebP 瓦片缺少尺寸信息。");
        }
        return (0,0,null);
    }

    private static void CheckDimensions(int width,int height)
    {
        if(width is <1 or >4096||height is <1 or >4096||width!=height)
            throw new InvalidDataException("瓦片尺寸不受支持，应为 1–4096 像素的正方形。");
    }

    public static VectorTileLayer[] InspectVector(ReadOnlySpan<byte> bytes, bool collectFields=true)
    {
        if(bytes.IsEmpty) return [];
        var layers=new List<VectorTileLayer>();
        var top=new ProtoFields(bytes);
        while(top.Next(out int field,out _,out var value))
        {
            if(field!=3||value.IsEmpty)continue;
            var layer=new ProtoFields(value);
            string? name=null;int geometry=0;
            var keys=new HashSet<string>(StringComparer.Ordinal);
            while(layer.Next(out int key,out _,out var data))
            {
                if(key==1&&data.Length is >0 and <=512)name=Encoding.UTF8.GetString(data);
                if(collectFields&&key==3&&keys.Count<512&&data.Length is >0 and <=512)keys.Add(Encoding.UTF8.GetString(data));
                if(collectFields&&key==2&&geometry!=14)
                {
                    var feature=new ProtoFields(data);
                    while(feature.Next(out int f,out ulong kind,out _))if(f==3&&kind is >=1 and <=3){geometry|=1<<(int)kind;break;}
                }
            }
            if(string.IsNullOrWhiteSpace(name))throw new InvalidDataException("MVT 图层缺少名称。");
            if (layers.Count==256)throw new InvalidDataException("MVT 图层数量过大。");
            layers.Add(new(name,keys.ToArray(),geometry));
        }
        if(layers.Count==0)throw new InvalidDataException("没有读取到有效的 MVT 图层。");
        return layers.ToArray();
    }

    internal static VectorTileLayer[] MergeLayers(IEnumerable<VectorTileLayer> sampled,JsonElement metadata)
    {
        var layers=sampled.ToList();
        if(metadata.ValueKind==JsonValueKind.Object&&metadata.TryGetProperty("vector_layers",out var entries)&&entries.ValueKind==JsonValueKind.Array)
        foreach(var entry in entries.EnumerateArray().Take(256))
        {
            if(entry.ValueKind!=JsonValueKind.Object||!entry.TryGetProperty("id",out var id)||id.ValueKind!=JsonValueKind.String)continue;
            var fields=entry.TryGetProperty("fields",out var keys)&&keys.ValueKind==JsonValueKind.Object
                ?keys.EnumerateObject().Take(512).Where(key=>key.Value.ValueKind==JsonValueKind.String)
                    .GroupBy(key=>key.Name,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.First().Value.GetString()!,StringComparer.Ordinal)
                :new Dictionary<string,string>(StringComparer.Ordinal);
            layers.Add(new(id.GetString()!,fields.Keys.ToArray(),0){FieldTypes=fields});
        }
        return layers.GroupBy(l=>l.Name,StringComparer.Ordinal).Select(g=>new VectorTileLayer(g.Key,
            g.SelectMany(l=>l.Fields).Distinct(StringComparer.Ordinal).Take(512).ToArray(),g.Aggregate(0,(mask,l)=>mask|l.GeometryMask))
            {FieldTypes=g.SelectMany(l=>l.FieldTypes).GroupBy(field=>field.Key,StringComparer.Ordinal)
                .ToDictionary(field=>field.Key,field=>field.First().Value,StringComparer.Ordinal)}).Take(256).ToArray();
    }

    private ref struct ProtoFields(ReadOnlySpan<byte> remaining)
    {
        private ReadOnlySpan<byte> bytes=remaining;
        private ulong Read()
        {
            ulong value=0;
            for(int shift=0;shift<=63;shift+=7)
            {
                if(bytes.IsEmpty)break;
                byte next=bytes[0];bytes=bytes[1..];
                if(shift==63&&next>1)break;
                value|=(ulong)(next&127)<<shift;
                if(next<128)return value;
            }
            throw new InvalidDataException("MVT 数值不完整或溢出。");
        }
        public bool Next(out int field,out ulong number,out ReadOnlySpan<byte> data)
        {
            field=0;number=0;data=default;
            if(bytes.IsEmpty)return false;
            ulong tag=Read();
            field=checked((int)(tag>>3));
            ulong length=0;
            switch(tag&7)
            {
                case 0: number=Read();break;
                case 1: length=8;break;
                case 2: length=Read();break;
                case 5: length=4;break;
                default: throw new InvalidDataException("MVT 字段编码无效。");
            }
            if(field==0||length>(ulong)bytes.Length)throw new InvalidDataException("MVT 字段超出瓦片边界。");
            data=bytes[..(int)length];bytes=bytes[(int)length..];
            return true;
        }
    }
}
