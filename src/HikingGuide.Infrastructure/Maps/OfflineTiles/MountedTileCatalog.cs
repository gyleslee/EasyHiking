using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Maps;

namespace HikingGuide.Infrastructure.Maps.OfflineTiles;

public sealed record MountedTileSource(Guid Id,string Path,bool Tms,long Bytes,DateTime Modified,string Fingerprint,
    DateTimeOffset Verified,MountedTileInfo Info,bool Enabled=true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DisplayName { get; init; }
    public string Name=>DisplayName ?? Info.Name;
    public string Status=>!Enabled?"已禁用":File.Exists(Path)||Directory.Exists(Path)?"已挂载":"文件缺失";
    public string Transparency=>Info.Alpha switch {true=>"样本含 Alpha",false=>"样本未检出",_=>"—"};
    public string Coverage=>Info.Bounds.Length==4?string.Join(", ",Info.Bounds.Select(v=>FormattableString.Invariant($"{v:F5}"))):"未知";
}
public sealed record MountedTileMember(Guid SourceId,int Priority,double Opacity=1,bool Enabled=true,bool AboveContours=false,string Purpose="基础地图");
public sealed record MountedTileCollection(Guid Id,string Name,MountedTileMember[] Members,string Strategy="优先级覆盖",
    Dictionary<string,string>? Schema=null,Dictionary<string,string>? Fields=null);
public sealed record MountedTileManifest(MountedTileSource[] Sources,MountedTileCollection[] Collections)
{
    public string[] Folders {get;init;}=[];
}

public sealed class MountedTileCatalog(string dataRoot)
{
    public string RegistryPath=>Path.Combine(dataRoot,"offline-mounts.json");
    private static readonly JsonSerializerOptions Json=new(){WriteIndented=true};
    public MountedTileManifest Read()=>File.Exists(RegistryPath)
        ?JsonSerializer.Deserialize<MountedTileManifest>(File.ReadAllText(RegistryPath),Json)??throw new InvalidDataException("离线地图清单无效。")
        :new([],[]);
    public void Save(MountedTileManifest manifest)
    {
        Directory.CreateDirectory(dataRoot);
        var tmp=RegistryPath+$".{Guid.NewGuid():N}.tmp";
        try{File.WriteAllText(tmp,JsonSerializer.Serialize(manifest,Json));File.Move(tmp,RegistryPath,true);}
        finally{File.Delete(tmp);}
    }
    public static async Task<MountedTileSource> VerifyAsync(string path,bool tms=false,Guid? id=null,CancellationToken token=default)
    {
        path=Path.GetFullPath(path);
        var provider=await Task.Run(()=>MountedTileSources.Open(path,tms),token).ConfigureAwait(false);
        var info=await Task.Run(()=>provider.Inspect(token),token).ConfigureAwait(false);
        if(Directory.Exists(path))
        {
            string fingerprint=Hex(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{path,tms,info,Modified=Directory.GetLastWriteTimeUtc(path)})));
            return new(id??Guid.NewGuid(),path,tms,0,Directory.GetLastWriteTimeUtc(path),fingerprint,DateTimeOffset.UtcNow,info);
        }
        await using var source=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,128*1024,true);
        var modified=File.GetLastWriteTimeUtc(path);long size=source.Length;
        string hash=Hex(await SHA256.HashDataAsync(source,token).ConfigureAwait(false));
        if(File.GetLastWriteTimeUtc(path)!=modified||source.Length!=size)throw new IOException("文件验证期间发生变化。");
        return new(id??Guid.NewGuid(),path,false,size,modified,hash,DateTimeOffset.UtcNow,info);
    }
    internal static string Hex(byte[] bytes)=>Convert.ToHexString(bytes).ToLowerInvariant();
}

public sealed class MountedTileService(MountedTileCatalog catalog)
{
    private readonly object sync=new();
    private readonly SemaphoreSlim jobs=new(4,4);
    private Dictionary<Guid,MountedTileCollection> activeCollections=[];
    private Dictionary<Guid,Entry> activeSources=[];
    private readonly Dictionary<(string Revision,OfflineTileAddress Address),Task<OfflineTileData?>> pending=[];
    private readonly Dictionary<(string Revision,OfflineTileAddress Address),LinkedListNode<CacheItem>> memory=[];
    private readonly LinkedList<CacheItem> lru=[];
    private long memoryBytes, generated, memoryHits, coalesced;
    private CancellationTokenSource current=new();
    public object Metrics=>new{Reads=Interlocked.Read(ref generated),MemoryHits=Interlocked.Read(ref memoryHits),
        Coalesced=Interlocked.Read(ref coalesced)};

    public IReadOnlyDictionary<Guid,MountedLayer[]> Configure(IEnumerable<Guid> enabled)
    {
        var ids=enabled.ToHashSet();
        var manifest=ids.Count==0?new MountedTileManifest([],[]):catalog.Read();
        var singles=manifest.Sources.Where(source=>ids.Contains(source.Id))
            .Select(source=>new MountedTileCollection(source.Id,source.Name,[new(source.Id,0)]));
        var collections=manifest.Collections.Where(c=>ids.Contains(c.Id)).Concat(singles).ToDictionary(c=>c.Id);
        var members=collections.Values.SelectMany(c=>c.Members).Where(m=>m.Enabled).Select(m=>m.SourceId).ToHashSet();
        lock(sync)
        {
            var next=new Dictionary<Guid,Entry>();
            foreach(var source in manifest.Sources.Where(s=>s.Enabled&&members.Contains(s.Id)&&(File.Exists(s.Path)||Directory.Exists(s.Path))))
            {
                var revision=MountedTileCatalog.Hex(SHA256.HashData(Encoding.UTF8.GetBytes($"v1/{source.Fingerprint}/{source.Id:N}/{source.Info.Format}/{source.Info.TileType}/{source.Tms}")));
                if(activeSources.TryGetValue(source.Id,out var old)&&old.Revision==revision&&old.Source.Path==source.Path)next[source.Id]=old;
                else next[source.Id]=new(source,revision);
            }
            if(activeSources.Count!=next.Count||next.Any(pair=>activeSources.GetValueOrDefault(pair.Key)!=pair.Value))
            {
                current.Cancel();current.Dispose();current=new();
            }
            activeSources=next;
            activeCollections=collections;
            return activeCollections.ToDictionary(pair=>pair.Key,pair=>
                pair.Value.Members.Where(m=>m.Enabled&&next.ContainsKey(m.SourceId)).OrderBy(m=>m.Priority).Select(m=>
                    new MountedLayer(next[m.SourceId].Source,next[m.SourceId].Revision,m,pair.Value.Strategy,pair.Value.Schema,pair.Value.Fields)).ToArray());
        }
    }

    public Task<OfflineTileData?> ReadAsync(Guid source,string revision,OfflineTileAddress address)
    {
        if(address.Zoom is <0 or >24||address.X<0||address.Y<0||address.X>=(1<<address.Zoom)||address.Y>=(1<<address.Zoom))
            throw new ArgumentException("无效的瓦片坐标。");
        lock(sync)
        {
            if(!activeSources.TryGetValue(source,out var entry)||entry.Revision!=revision)throw new ArgumentException("图源未启用或已更新。");
            if(address.Zoom<entry.Source.Info.MinZoom||address.Zoom>entry.Source.Info.MaxZoom)return Task.FromResult<OfflineTileData?>(null);
            if(entry.Source.Info.Format!="XYZ 目录")
            {
                var file=new FileInfo(entry.Source.Path);
                if(!file.Exists||file.Length!=entry.Source.Bytes||file.LastWriteTimeUtc!=entry.Source.Modified)
                    throw new IOException("离线地图丢失或已变更，请重新验证。");
            }
            var key=(revision,address);
            if(memory.TryGetValue(key,out var cached))
            {
                lru.Remove(cached);lru.AddFirst(cached);Interlocked.Increment(ref memoryHits);
                return Task.FromResult<OfflineTileData?>(cached.Value.Tile);
            }
            if(pending.TryGetValue(key,out var previous)){Interlocked.Increment(ref coalesced);return previous;}
            if(pending.Count>=128)throw new IOException("离线瓦片读取队列已满。");
            var token=current.Token;
            var task=Task.Run(async()=>
            {
                await jobs.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var tile=await entry.Provider.Value.ReadAsync(address,entry.Source.Info.TileType,token).ConfigureAwait(false);
                    Interlocked.Increment(ref generated);
                    if(tile is not null&&entry.Source.Info.Format!="XYZ 目录")lock(sync)
                    {
                        var node=lru.AddFirst(new CacheItem(key,tile));
                        memory[key]=node;memoryBytes+=tile.Bytes.Length;
                        while((memoryBytes>48*1024*1024||memory.Count>384)&&lru.Last is {} tail)
                        {memory.Remove(tail.Value.Key);memoryBytes-=tail.Value.Tile.Bytes.Length;lru.RemoveLast();}
                    }
                    return tile;
                }
                finally{jobs.Release();}
            },token);
            pending[key]=task;
            _=task.ContinueWith(done=>{_ = done.Exception;lock(sync)if(pending.GetValueOrDefault(key)==done)pending.Remove(key);},TaskScheduler.Default);
            return task;
        }
    }
    public void ClearMemory()
    {
        lock(sync){memory.Clear();lru.Clear();memoryBytes=0;}
    }
    private sealed class Entry(MountedTileSource source,string revision)
    {
        public MountedTileSource Source{get;}=source;
        public string Revision{get;}=revision;
        public Lazy<IOfflineTileProvider> Provider{get;}=new(()=>MountedTileSources.Open(source.Path,source.Tms));
    }
    private sealed record CacheItem((string,OfflineTileAddress) Key,OfflineTileData Tile);
}
public sealed record MountedLayer(MountedTileSource Source,string Revision,MountedTileMember Member,string Strategy,
    Dictionary<string,string>? Schema,Dictionary<string,string>? Fields);
