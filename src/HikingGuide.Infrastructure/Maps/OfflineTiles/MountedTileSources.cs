using System.Globalization;
using System.Text.Json;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Maps;
using Microsoft.Data.Sqlite;

namespace HikingGuide.Infrastructure.Maps.OfflineTiles;

internal interface IOfflineTileProvider
{
    MountedTileInfo Inspect(CancellationToken cancellationToken);
    Task<OfflineTileData?> ReadAsync(OfflineTileAddress address, byte type, CancellationToken cancellationToken);
}

internal static class MountedTileSources
{
    public static IOfflineTileProvider Open(string path,bool tms) => Directory.Exists(path) ? new XyzProvider(path,tms) :
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".pmtiles" => new PmProvider(path),
            ".mbtiles" => new MbProvider(path),
            _ => throw new NotSupportedException("请选择 PMTiles、MBTiles 或 XYZ 瓦片目录。")
        };
    private static void ValidateBounds(double[] bounds)
    {
        if(bounds.Length!=0&&(bounds.Length!=4||bounds.Any(v=>!double.IsFinite(v))||
            bounds[0]<-180||bounds[0]>bounds[2]||bounds[2]>180||
            bounds[1]<-90||bounds[1]>bounds[3]||bounds[3]>90))
            throw new InvalidDataException("地图边界元数据无效。");
    }

    private static MountedTileInfo InspectSamples(string name,string format,byte declared,int min,int max,double[] bounds,
        JsonElement metadata,IEnumerable<byte[]> samples,List<string> notes,bool decompress,CancellationToken token)
    {
        ValidateBounds(bounds);
        if(min<0||max<min||max>24)throw new InvalidDataException("地图缩放范围无效。");
        var layers=new List<VectorTileLayer>();var types=new HashSet<byte>();var sizes=new HashSet<int>();
        bool alpha=false;
        foreach(var bytes in samples.Take(12))
        {
            token.ThrowIfCancellationRequested();
            if(bytes.Length==0)continue;
            var tile=MountedTileFormats.Decode(bytes,declared,decompress);
            types.Add(tile.TileType);
            if(tile.TileType==1)layers.AddRange(MountedTileFormats.InspectVector(tile.Bytes));
            else
            {
                var img=MountedTileFormats.InspectImage(tile.Bytes);
                sizes.Add(img.Size);alpha|=img.Alpha==true;
            }
        }
        if(types.Count==0)throw new InvalidDataException("未发现可读的真实瓦片。");
        if(types.Contains(1)&&types.Count>1)throw new InvalidDataException("同一个来源混有矢量和栅格瓦片。");
        byte type=types.Contains(declared)?declared:types.First();
        if(type!=declared||types.Count>1)notes.Add($"声明的瓦片编码 {declared} 与样本编码 {string.Join("、",types)} 不一致，按实际签名提供。");
        if(sizes.Count>1)notes.Add("样本栅格瓦片尺寸不一致。");
        if(type!=1)notes.Add("透明度基于读取的样本瓦片。");
        if(type==1)notes.Add("图层和字段来自元数据及样本，字段含义需核对后再绑定主题。");
        if(bounds.Length==0)notes.Add("没有可用的覆盖范围元数据。");
        var attribution=metadata.ValueKind==JsonValueKind.Object&&metadata.TryGetProperty("attribution",out var ownership)&&
            ownership.ValueKind==JsonValueKind.String?ownership.GetString()??"":"";
        return new(name,format,type,min,max,sizes.FirstOrDefault(256),bounds,type==1?null:alpha,
            MountedTileFormats.MergeLayers(layers,metadata),notes.ToArray()){Attribution=attribution};
    }

    private sealed class PmProvider(string path) : IOfflineTileProvider
    {
        private readonly PmTilesArchive archive=new(path,external:true);
        public MountedTileInfo Inspect(CancellationToken token) => InspectSamples(archive.Pack.Name,"PMTiles v3",archive.TileType,
            archive.Pack.MinZoom,archive.Pack.MaxZoom,archive.Bounds,archive.Metadata,archive.ReadSamples(),
            [$"目录压缩编码 {archive.DirectoryCompression}，瓦片压缩编码 {archive.PayloadCompression}"],false,token)
            with{Center=archive.Center};
        public async Task<OfflineTileData?> ReadAsync(OfflineTileAddress a,byte type,CancellationToken token)
        {
            var data=await archive.ReadTileAsync(a,token).ConfigureAwait(false);
            return data is null||data.Length==0?null:MountedTileFormats.Decode(data,type,false);
        }
    }

    private sealed class MbProvider(string path) : IOfflineTileProvider
    {
        private const string SelectBlob="CASE WHEN length(tile_data)<=16777216 THEN tile_data ELSE NULL END";
        private SqliteConnection Open()
        {
            var connection=new SqliteConnection(new SqliteConnectionStringBuilder
            {DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=1}.ConnectionString);
            try
            {
                connection.Open();
                using var setup=connection.CreateCommand();
                setup.CommandText="PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;";
                setup.ExecuteNonQuery();
                return connection;
            }
            catch{connection.Dispose();throw;}
        }
        public MountedTileInfo Inspect(CancellationToken token)
        {
            using var db=Open();
            var values=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var notes=new List<string>();
            using(var query=db.CreateCommand())
            {
                query.CommandText="SELECT name,value FROM metadata WHERE length(name)<=128 AND length(value)<=1048576 LIMIT 256";
                using var rows=query.ExecuteReader();
                while(rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if(!rows.IsDBNull(0)&&!rows.IsDBNull(1)&&!values.TryAdd(rows.GetString(0),rows.GetString(1)))
                        notes.Add("重复的元数据键 "+rows.GetString(0)+"，使用首项。");
                }
            }
            using var sample=db.CreateCommand();
            sample.CommandText=$"SELECT zoom_level,{SelectBlob} FROM tiles LIMIT 12";
            using var samples=sample.ExecuteReader();
            var payloads=new List<byte[]>();int observed=0;
            while(samples.Read())
            {
                token.ThrowIfCancellationRequested();
                if(payloads.Count==0)observed=samples.GetInt32(0);
                if(!samples.IsDBNull(1))payloads.Add((byte[])samples.GetValue(1));
            }
            var format=values.GetValueOrDefault("format")?.ToLowerInvariant();
            byte declared=format switch {"pbf" or "mvt"=>1,"png"=>2,"jpg" or "jpeg"=>3,"webp"=>4,_=>0};
            if(declared==0)
            {
                declared=payloads.Count==0?(byte)0:MountedTileFormats.InspectImage(payloads[0]).Type;
                if(declared==0&&payloads.Count>0&&payloads[0].AsSpan().StartsWith(new byte[]{31,139}))declared=1;
                notes.Add("缺少可识别的 format 元数据，使用样本识别。");
            }
            int Zoom(string key)
            {
                if(int.TryParse(values.GetValueOrDefault(key),NumberStyles.None,CultureInfo.InvariantCulture,out var v))return v;
                notes.Add("缺少 "+key+"，通过瓦片索引读取。");
                using var cmd=db.CreateCommand();cmd.CommandText=key=="minzoom"
                    ?"SELECT zoom_level FROM tiles ORDER BY zoom_level ASC LIMIT 1"
                    :"SELECT zoom_level FROM tiles ORDER BY zoom_level DESC LIMIT 1";
                return cmd.ExecuteScalar() is long number?checked((int)number):observed;
            }
            var bounds=ParseBounds(values.GetValueOrDefault("bounds"));
            using var json=JsonDocument.Parse(values.GetValueOrDefault("json","{}"));
            var center=values.GetValueOrDefault("center","").Split(',');
            return InspectSamples(values.GetValueOrDefault("name",Path.GetFileNameWithoutExtension(path)),"MBTiles",declared,
                Zoom("minzoom"),Zoom("maxzoom"),bounds,json.RootElement,payloads,notes,true,token) with
            {
                Center=center.Length is 2 or 3&&center.All(v=>double.TryParse(v,NumberStyles.Float,CultureInfo.InvariantCulture,out _))
                    ?center.Select(v=>double.Parse(v,CultureInfo.InvariantCulture)).ToArray():[],
                Attribution=values.GetValueOrDefault("attribution","")
            };
        }

        public Task<OfflineTileData?> ReadAsync(OfflineTileAddress a,byte type,CancellationToken token) => Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            using var db=Open();using var cmd=db.CreateCommand();
            cmd.CommandText=$"SELECT {SelectBlob} FROM tiles WHERE zoom_level=$z AND tile_column=$x AND tile_row=$y LIMIT 1";
            cmd.Parameters.AddWithValue("$z",a.Zoom);
            cmd.Parameters.AddWithValue("$x",a.X);
            cmd.Parameters.AddWithValue("$y",(1<<a.Zoom)-1-a.Y);
            var data=cmd.ExecuteScalar();
            token.ThrowIfCancellationRequested();
            if(data is DBNull)throw new InvalidDataException("MBTiles 瓦片超过读取预算。");
            return data is byte[] payload&&payload.Length>0?MountedTileFormats.Decode(payload,type,true):null;
        },token);
    }

    private sealed class XyzProvider(string path,bool tms) : IOfflineTileProvider
    {
        private static readonly string[] Extensions=[".png",".jpg",".jpeg",".webp",".pbf",".mvt"];
        private static bool Local(string path) => (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0;
        private static int? Coordinate(string path,int max) => int.TryParse(Path.GetFileName(path),NumberStyles.None,CultureInfo.InvariantCulture,out var n)&&
            n>=0&&n<=max&&Path.GetFileName(path)==n.ToString(CultureInfo.InvariantCulture)?n:null;
        private static byte Type(string filename) => Path.GetExtension(filename).ToLowerInvariant() switch
        {".png"=>2,".jpg" or ".jpeg"=>3,".webp"=>4,_=>1};
        public MountedTileInfo Inspect(CancellationToken token)
        {
            if(!Local(path))throw new InvalidDataException("XYZ 根目录不能是链接。");
            var zooms=Directory.EnumerateDirectories(path).Take(4096).Where(d=>Local(d)&&Coordinate(d,24)!=null)
                .Select(d=>(Path:d,Zoom:Coordinate(d,24)!.Value)).OrderBy(d=>d.Zoom).ToArray();
            if(zooms.Length==0)throw new InvalidDataException("未找到 Z/X/Y 瓦片目录。");
            var candidates=new List<string>();
            foreach(var z in zooms)
            {
                token.ThrowIfCancellationRequested();
                var sample=Directory.EnumerateDirectories(z.Path).Take(256).Where(d=>Local(d)&&Coordinate(d,(1<<z.Zoom)-1)!=null)
                    .SelectMany(d=>Directory.EnumerateFiles(d).Take(128))
                    .FirstOrDefault(file=>Local(file)&&Extensions.Contains(Path.GetExtension(file),StringComparer.OrdinalIgnoreCase)
                        &&int.TryParse(Path.GetFileNameWithoutExtension(file),out var row)&&row>=0&&row<(1<<z.Zoom));
                if(sample is not null)candidates.Add(sample);
            }
            if(candidates.Count==0)throw new InvalidDataException("目录中未找到符合坐标规则的瓦片。");
            string? json=null;
            foreach(string name in new[]{"tilejson.json","metadata.json"})
            {
                string file=Path.Combine(path,name);
                if(File.Exists(file)&&Local(file)&&new FileInfo(file).Length<=1024*1024){json=File.ReadAllText(file);break;}
            }
            using var metadata=JsonDocument.Parse(json??"{}");
            var notes=new List<string>{tms?"坐标按显式配置的 TMS 目录读取。":"坐标按 XYZ 目录读取。"};
            if(File.Exists(Path.Combine(path,"style.json")))notes.Add("检测到外部 style.json。样式资源未挂载，使用内置安全样式。");
            var b=metadata.RootElement.TryGetProperty("bounds",out var bounds)&&bounds.ValueKind==JsonValueKind.Array
                ?bounds.EnumerateArray().Select(i=>i.GetDouble()).ToArray():[];
            return InspectSamples(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)),"XYZ 目录",Type(candidates[0]),
                zooms[0].Zoom,zooms[^1].Zoom,b,metadata.RootElement,candidates.Take(12).Select(ReadBounded),notes,true,token);
        }

        public async Task<OfflineTileData?> ReadAsync(OfflineTileAddress a,byte type,CancellationToken token)
        {
            if(!Directory.Exists(path)||!Local(path))return null;
            string zoom=Path.Combine(path,a.Zoom.ToString(CultureInfo.InvariantCulture));
            if(!Directory.Exists(zoom)||!Local(zoom))return null;
            string column=Path.Combine(zoom,a.X.ToString(CultureInfo.InvariantCulture));
            if(!Directory.Exists(column)||!Local(column))return null;
            string key=(tms?(1<<a.Zoom)-1-a.Y:a.Y).ToString(CultureInfo.InvariantCulture);
            foreach(string ext in Extensions)
            {
                var file=Path.Combine(column,key+ext);
                if(!File.Exists(file)||!Local(file))continue;
                await using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,65536,true);
                if(stream.Length is <1 or >MountedTileFormats.MaxPayload)throw new InvalidDataException("XYZ 瓦片超过读取预算。");
                var data=new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(data,token).ConfigureAwait(false);
                return MountedTileFormats.Decode(data,type,true);
            }
            return null;
        }
        private static byte[] ReadBounded(string file)
        {
            using var stream=File.OpenRead(file);
            if(stream.Length is <1 or >MountedTileFormats.MaxPayload)throw new InvalidDataException("XYZ 瓦片大小无效。");
            var buffer=new byte[(int)stream.Length];stream.ReadExactly(buffer);return buffer;
        }
    }
    private static double[] ParseBounds(string? value)
    {
        if(value is null)return [];
        var tokens=value.Split(',');
        return tokens.Length==4&&tokens.All(token=>double.TryParse(token,NumberStyles.Float,CultureInfo.InvariantCulture,out _))
            ?tokens.Select(token=>double.Parse(token,CultureInfo.InvariantCulture)).ToArray():[];
    }
}
